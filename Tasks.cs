// Ponto de situação: lê ~/.claude/ponto-situacao/*.json (mantidos pelos chats do
// Claude Code) e cruza com o git de cada projeto (alterações por commitar e
// commits por enviar), incluindo todos os worktrees.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ClaudeUsageWidget
{
    class TaskState
    {
        public string Key, Label;
        public Color Color;
        public int Order;
        public TaskState(string k, string l, string hex, int o) { Key = k; Label = l; Color = Theme.ColorFromHex(hex); Order = o; }

        public static readonly TaskState[] All = new TaskState[]
        {
            new TaskState("bloqueado",     "Bloqueado",     "#D03B3B", 0),
            new TaskState("aprovacao",     "Aprovação",     "#FAB219", 1),
            new TaskState("falta_push",    "Falta push",    "#EC835A", 2),
            new TaskState("por_testar",    "Por testar",    "#A57BF0", 3),
            new TaskState("em_construcao", "Em construção", "#4C8DF6", 4),
            new TaskState("por_construir", "Por construir", "#7E93A8", 5),
            new TaskState("feito",         "Feito",         "#2FAE5A", 6),
        };

        public static TaskState Get(string key)
        {
            foreach (TaskState s in All) if (s.Key == key) return s;
            return All[5]; // desconhecido → por construir
        }
    }

    class TaskItem
    {
        public string Id, Title, State, With, Ramo, Pasta, Nota;
        public int? Pr;          // número do PR (campo "pr", ou "#123" no início do título)
        public string Repo;      // "dono/repo" (campo "repo"; senão o remote do projeto)
        public PrInfo PrInfo;    // o que o GitHub diz desse PR

        public DateTime? LastTouch { get { return Updated ?? FileUpdated; } }

        // Quem revê escreveu no PR depois da última atualização da tarefa
        public bool ReviewNews
        {
            get
            {
                if (Done || PrInfo == null || !PrInfo.LastReviewAt.HasValue) return false;
                DateTime? u = LastTouch;
                return !u.HasValue || PrInfo.LastReviewAt.Value > u.Value;
            }
        }

        // PR já fundido mas a tarefa ainda não diz isso
        public bool MergedNews
        {
            get
            {
                return PrInfo != null && PrInfo.State == "MERGED" &&
                    (State == "aprovacao" || State == "em_construcao" || State == "por_testar");
            }
        }
        public DateTime? PrazoInicio, PrazoFim, Updated;
        public string Project, ProjectFolder;
        public DateTime? FileUpdated; // "atualizado" do ficheiro, se a tarefa não tiver o seu
        public WorktreeIssue Git;

        public const int StaleAfterDays = 7;
        public const int HideDoneAfterDays = 30;

        // Dias desde a última atualização (só tarefas abertas)
        public int? StaleDays
        {
            get
            {
                if (Done) return null;
                DateTime? u = Updated ?? FileUpdated;
                if (!u.HasValue) return null;
                return (int)(DateTime.Now.Date - u.Value.Date).TotalDays;
            }
        }
        public bool Stale { get { int? s = StaleDays; return s.HasValue && s.Value > StaleAfterDays; } }

        // Feitas há mais de um mês deixam de aparecer
        public bool Expired
        {
            get { return Done && Updated.HasValue && (DateTime.Now.Date - Updated.Value.Date).TotalDays > HideDoneAfterDays; }
        }

        // Pasta a abrir: worktree da tarefa, a pasta indicada, ou a do projeto
        public string OpenPath
        {
            get
            {
                if (Git != null && Directory.Exists(Git.Path)) return Git.Path;
                if (!string.IsNullOrEmpty(Pasta) && Directory.Exists(StatusStore.NormPath(Pasta))) return StatusStore.NormPath(Pasta);
                if (!string.IsNullOrEmpty(ProjectFolder) && Directory.Exists(StatusStore.NormPath(ProjectFolder))) return StatusStore.NormPath(ProjectFolder);
                return null;
            }
        } // worktree da tarefa, se tiver trabalho por enviar

        public bool Done { get { return State == "feito"; } }
        public TaskState StateInfo { get { return TaskState.Get(State); } }

        // Prazo relevante: para começar (se ainda não começou) ou para concluir
        public DateTime? Due
        {
            get
            {
                if (Done) return null;
                if (State == "por_construir" && PrazoInicio.HasValue)
                {
                    if (PrazoFim.HasValue && PrazoFim.Value < PrazoInicio.Value) return PrazoFim;
                    return PrazoInicio;
                }
                return PrazoFim;
            }
        }

        public bool DueIsStart
        {
            get { return !Done && State == "por_construir" && PrazoInicio.HasValue && Due == PrazoInicio; }
        }

        public int? DaysLeft
        {
            get
            {
                DateTime? d = Due;
                if (!d.HasValue) return null;
                return (int)(d.Value.Date - DateTime.Now.Date).TotalDays;
            }
        }

        public bool Overdue { get { int? d = DaysLeft; return d.HasValue && d.Value < 0; } }
        public bool Urgent { get { int? d = DaysLeft; return d.HasValue && d.Value <= 1; } }
    }

    class WorktreeIssue
    {
        public string Path, Name, Branch;
        public int Dirty;      // ficheiros alterados por commitar
        public int Ahead;      // commits que não estão em nenhum ramo remoto
        public string Describe()
        {
            List<string> p = new List<string>();
            if (Dirty > 0) p.Add(Dirty + (Dirty == 1 ? " alteração" : " alterações"));
            if (Ahead > 0) p.Add(Ahead + " por enviar");
            return string.Join(" · ", p.ToArray());
        }
    }

    class ProjectStatus
    {
        public string Name, Folder, FilePath, Error;
        public DateTime? Updated;
        public List<TaskItem> Tasks = new List<TaskItem>();
        public List<WorktreeIssue> Git; // null = ainda não verificado / sem git

        public int OpenCount { get { int n = 0; foreach (TaskItem t in Tasks) if (!t.Done) n++; return n; } }
        public int OverdueCount { get { int n = 0; foreach (TaskItem t in Tasks) if (t.Overdue) n++; return n; } }
    }

    static class StatusStore
    {
        public static string Dir
        {
            get
            {
                // CLAUDE_PONTO_DIR: só para testes (aponta para outra pasta)
                string over = Environment.GetEnvironmentVariable("CLAUDE_PONTO_DIR");
                if (!string.IsNullOrEmpty(over)) return over;
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".claude", "ponto-situacao");
            }
        }

        public static List<ProjectStatus> Load()
        {
            List<ProjectStatus> list = new List<ProjectStatus>();
            if (!Directory.Exists(Dir)) return list;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;

            string[] files;
            try { files = Directory.GetFiles(Dir, "*.json"); } catch { return list; }
            foreach (string f in files)
            {
                ProjectStatus p = new ProjectStatus();
                p.FilePath = f;
                p.Name = Path.GetFileNameWithoutExtension(f);
                try
                {
                    string json = ReadShared(f);
                    Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
                    p.Name = Str(root, "projeto") ?? p.Name;
                    p.Folder = Str(root, "pasta");
                    p.Updated = Date(Str(root, "atualizado"));
                    object tasksObj;
                    if (root.TryGetValue("tarefas", out tasksObj) && tasksObj is IEnumerable)
                    {
                        foreach (object o in (IEnumerable)tasksObj)
                        {
                            Dictionary<string, object> d = o as Dictionary<string, object>;
                            if (d == null) continue;
                            TaskItem t = new TaskItem();
                            t.Project = p.Name;
                            t.Id = Str(d, "id");
                            t.Title = Str(d, "titulo") ?? "(sem título)";
                            t.State = (Str(d, "estado") ?? "por_construir").Trim().ToLowerInvariant();
                            t.With = Str(d, "com_quem");
                            t.PrazoInicio = Date(Str(d, "prazo_inicio"));
                            t.PrazoFim = Date(Str(d, "prazo_fim"));
                            t.Ramo = Str(d, "ramo");
                            t.Pasta = Str(d, "pasta");
                            t.Nota = Str(d, "nota");
                            t.Updated = Date(Str(d, "atualizado"));
                            t.ProjectFolder = p.Folder;
                            t.FileUpdated = p.Updated;
                            t.Repo = Str(d, "repo");
                            int prn;
                            string prs = Str(d, "pr");
                            if (prs != null && int.TryParse(prs.TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out prn)) t.Pr = prn;
                            else if (t.State != "por_construir" && t.State != "bloqueado")
                            {
                                // Só se deduz do título em tarefas que estão no próprio PR
                                // (uma "por construir" com "#34" costuma ser um seguimento)
                                Match pm = TitlePrRx.Match(t.Title);
                                if (pm.Success) t.Pr = int.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture);
                            }
                            if (!t.Expired) p.Tasks.Add(t);
                        }
                    }
                }
                catch (Exception ex)
                {
                    p.Error = "Ficheiro inválido: " + ex.Message;
                    Logger.Log("Ponto de situação: " + Path.GetFileName(f) + ": " + ex.Message);
                }
                list.Add(p);
            }

            // Filtro das pastas raiz escolhidas no menu (vazio = todas)
            List<string> folders = new List<string>();
            foreach (ProjectStatus p in list) if (!string.IsNullOrEmpty(p.Folder)) folders.Add(p.Folder);
            AllFolders = folders;
            string[] roots = Settings.Roots.ToArray();
            int hidden = 0;
            if (roots.Length > 0)
            {
                List<ProjectStatus> kept = new List<ProjectStatus>();
                foreach (ProjectStatus p in list)
                {
                    bool inside = false;
                    foreach (string r in roots) if (IsUnder(p.Folder, r)) inside = true;
                    if (inside) kept.Add(p); else hidden++;
                }
                list = kept;
            }
            HiddenCount = hidden;
            return list;
        }

        public static volatile int HiddenCount;
        public static List<string> AllFolders = new List<string>();

        public static bool IsUnder(string path, string root)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
            string p = NormPath(path) + "\\", r = NormPath(root) + "\\";
            return p.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        static string ReadShared(string f)
        {
            // Os chats podem estar a escrever: tenta algumas vezes
            for (int i = 0; ; i++)
            {
                try
                {
                    using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true))
                        return sr.ReadToEnd();
                }
                catch (IOException)
                {
                    if (i >= 4) throw;
                    System.Threading.Thread.Sleep(150);
                }
            }
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object o;
            if (d == null || !d.TryGetValue(k, out o) || o == null) return null;
            string s = Convert.ToString(o, CultureInfo.InvariantCulture).Trim();
            return s.Length == 0 ? null : s;
        }

        static DateTime? Date(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            DateTime d;
            string[] fmts = { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm", "o" };
            if (DateTime.TryParseExact(s, fmts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out d)) return d;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out d)) return d;
            return null;
        }

        // Liga cada tarefa ao worktree correspondente (por pasta ou por ramo)
        // "#117 ...", "GS #34: ...", "FH #119 ..." — só um PR no início do título
        static readonly Regex TitlePrRx = new Regex(@"^\s*(?:[A-Z]{2,4}\s+)?#(\d+)(?![\d\u2013\-])\b");

        public static string PrKey(TaskItem t, Dictionary<string, string> repoByFolder)
        {
            if (!t.Pr.HasValue) return null;
            string repo = t.Repo;
            if (repo == null && t.ProjectFolder != null) repoByFolder.TryGetValue(NormPath(t.ProjectFolder), out repo);
            return repo == null ? null : repo + "#" + t.Pr.Value;
        }

        public static void LinkPrs(List<ProjectStatus> projects, Dictionary<string, string> repoByFolder, Dictionary<string, PrInfo> prs)
        {
            foreach (ProjectStatus p in projects)
                foreach (TaskItem t in p.Tasks)
                {
                    t.PrInfo = null;
                    string k = PrKey(t, repoByFolder);
                    PrInfo info;
                    if (k != null && prs.TryGetValue(k, out info)) t.PrInfo = info;
                }
        }

        public static void LinkGit(List<ProjectStatus> projects)
        {
            foreach (ProjectStatus p in projects)
            {
                if (p.Git == null) continue;
                foreach (TaskItem t in p.Tasks)
                {
                    t.Git = null;
                    foreach (WorktreeIssue w in p.Git)
                    {
                        bool byPath = t.Pasta != null && SamePath(t.Pasta, w.Path);
                        bool byBranch = t.Ramo != null && w.Branch != null &&
                            string.Equals(t.Ramo, w.Branch, StringComparison.OrdinalIgnoreCase);
                        if (byPath || byBranch) { t.Git = w; break; }
                    }
                }
            }
        }

        public static bool SamePath(string a, string b)
        {
            return string.Equals(NormPath(a), NormPath(b), StringComparison.OrdinalIgnoreCase);
        }

        public static string NormPath(string p)
        {
            if (p == null) return "";
            return p.Replace('/', '\\').TrimEnd('\\');
        }
    }

    static class GitScanner
    {
        static string gitExe;

        static string GitExe
        {
            get
            {
                if (gitExe != null) return gitExe;
                string[] candidates = {
                    @"C:\Program Files\Git\cmd\git.exe",
                    @"C:\Program Files\Git\bin\git.exe",
                    @"C:\Program Files (x86)\Git\cmd\git.exe" };
                foreach (string c in candidates) if (File.Exists(c)) { gitExe = c; return c; }
                gitExe = "git";
                return gitExe;
            }
        }

        public static string Run(string dir, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(GitExe, "-C \"" + dir + "\" " + args);
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    p.ErrorDataReceived += delegate { };
                    p.BeginErrorReadLine();
                    string outp = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return null; }
                    return p.ExitCode == 0 ? outp : null;
                }
            }
            catch { return null; }
        }

        // Devolve só os worktrees com trabalho por commitar/enviar (lista vazia = tudo limpo)
        public static List<WorktreeIssue> Scan(string repoFolder)
        {
            if (string.IsNullOrEmpty(repoFolder) || !Directory.Exists(repoFolder)) return null;
            string wl = Run(repoFolder, "worktree list --porcelain");
            if (wl == null) return null; // não é um repositório git

            List<WorktreeIssue> issues = new List<WorktreeIssue>();
            string path = null, branch = null;
            bool prunable = false;
            List<string[]> wts = new List<string[]>();
            foreach (string raw in (wl + "\n").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("worktree ")) { path = line.Substring(9); branch = null; prunable = false; }
                else if (line.StartsWith("branch ")) branch = line.Substring(7).Replace("refs/heads/", "");
                else if (line.StartsWith("prunable")) prunable = true;
                else if (line.Length == 0 && path != null)
                {
                    if (!prunable) wts.Add(new string[] { path, branch });
                    path = null;
                }
            }

            foreach (string[] wt in wts)
            {
                string wPath = wt[0].Replace('/', '\\');
                if (!Directory.Exists(wPath)) continue;
                string st = Run(wPath, "status --porcelain=v1 --untracked-files=no");
                if (st == null) continue;
                WorktreeIssue w = new WorktreeIssue();
                w.Path = wPath;
                w.Name = Path.GetFileName(wPath.TrimEnd('\\'));
                w.Branch = wt[1];
                string[] lines = st.Replace("\r", "").Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string l in lines) if (!l.StartsWith("## ")) w.Dirty++;
                // Commits que não estão em nenhum ramo remoto = trabalho por enviar
                string cnt = Run(wPath, "rev-list --count HEAD --not --remotes");
                int c;
                if (cnt != null && int.TryParse(cnt.Trim(), out c)) w.Ahead = c;
                if (w.Dirty > 0 || w.Ahead > 0) issues.Add(w);
            }
            issues.Sort(delegate (WorktreeIssue a, WorktreeIssue b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return issues;
        }
    }

    // Formatação partilhada (pt-PT)
    static class Fmt
    {
        public static readonly CultureInfo PT = new CultureInfo("pt-PT");

        public static string Tokens(long n)
        {
            if (n < 1000) return n.ToString(PT);
            if (n < 1000000) return (n / 1000.0).ToString(n < 10000 ? "0.0" : "0", PT) + " k";
            if (n < 1000000000) return (n / 1000000.0).ToString(n < 10000000 ? "0.0" : "0", PT) + " M";
            return (n / 1000000000.0).ToString("0.0", PT) + " mM";
        }

        public static string Ago(DateTime t)
        {
            TimeSpan d = DateTime.Now - t;
            if (d.TotalMinutes < 1) return "agora";
            if (d.TotalMinutes < 60) return "há " + (int)d.TotalMinutes + " min";
            if (d.TotalHours < 24 && t.Date == DateTime.Now.Date) return "há " + (int)d.TotalHours + " h";
            if (t.Date == DateTime.Now.Date.AddDays(-1)) return "ontem " + t.ToString("HH:mm");
            return t.ToString("ddd d/MM", PT);
        }

        public static string Model(string m)
        {
            if (string.IsNullOrEmpty(m)) return "";
            string s = m.StartsWith("claude-") ? m.Substring(7) : m;
            string[] parts = s.Split('-');
            List<string> keep = new List<string>();
            foreach (string p in parts) if (!(p.Length == 8 && Regex.IsMatch(p, @"^\d+$"))) keep.Add(p);
            if (keep.Count == 0) return m;
            string name = char.ToUpperInvariant(keep[0][0]) + keep[0].Substring(1);
            keep.RemoveAt(0);
            return keep.Count > 0 ? name + " " + string.Join(".", keep.ToArray()) : name;
        }

        // "Manuel pediu mudanças · 22/12 15:51" / "PR fundido"
        public static string ReviewText(TaskItem t)
        {
            if (t.MergedNews) return "PR #" + t.Pr + " fundido";
            if (t.PrInfo == null || !t.PrInfo.LastReviewAt.HasValue) return "";
            DateTime at = t.PrInfo.LastReviewAt.Value;
            string when = at.Date == DateTime.Now.Date ? at.ToString("HH:mm") : at.ToString("d/MM HH:mm");
            return t.PrInfo.Reviewer + " " + t.PrInfo.Kind + " · " + when;
        }

        // Texto do prazo e cor (para o crachá na lista de tarefas)
        public static string DueText(TaskItem t, out Color color)
        {
            color = Theme.InkMuted;
            int? d = t.DaysLeft;
            if (!d.HasValue) return null;
            string prefix = t.DueIsStart ? "começar " : "";
            if (d.Value < 0) { color = Theme.Critical; return (t.DueIsStart ? "começo " : "") + "atrasada " + (-d.Value) + " d"; }
            if (d.Value == 0) { color = Theme.Critical; return prefix + "hoje"; }
            if (d.Value == 1) { color = Theme.Serious; return prefix + "amanhã"; }
            if (d.Value <= 3) { color = Theme.Warning; return prefix + "em " + d.Value + " dias"; }
            return prefix + t.Due.Value.ToString("d MMM", PT).Replace(".", "");
        }
    }
}
