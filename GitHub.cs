// Respostas nos PRs: para as tarefas com PR associado, vê no GitHub (via gh) se quem
// revê escreveu depois da última atualização da tarefa. Quem revê e como se
// reconhece uma revisão está em ~/.claude/ponto-situacao/revisores.cfg; sem esse
// ficheiro a funcionalidade fica desligada.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ClaudeUsageWidget
{
    class PrInfo
    {
        public string Repo;
        public int Number;
        public string State;        // OPEN / MERGED / CLOSED
        public DateTime? MergedAt;
        public DateTime? LastReviewAt; // última intervenção de quem revê
        public string Reviewer;     // nome amigável (ex.: Manuel)
        public string Kind;         // "pediu mudanças", "aprovou", "pode fundir-se", "decidiu", "respondeu"
    }

    class Reviewer
    {
        public string Login, Name;
        public List<string> Markers = new List<string>(); // vazio = qualquer comentário conta
    }

    static class GhScanner
    {
        static string ghExe;

        static string GhExe
        {
            get
            {
                if (ghExe != null) return ghExe;
                string[] c = {
                    @"C:\Program Files\GitHub CLI\gh.exe",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\GitHub CLI\gh.exe") };
                foreach (string p in c) if (File.Exists(p)) { ghExe = p; return p; }
                ghExe = "gh";
                return ghExe;
            }
        }

        public static string ConfigPath { get { return Path.Combine(StatusStore.Dir, "revisores.cfg"); } }

        // Formato: login=Nome   ou   login=Nome|marcador1;marcador2 (texto que identifica a revisão)
        public static List<Reviewer> LoadReviewers()
        {
            List<Reviewer> list = new List<Reviewer>();
            try
            {
                if (!File.Exists(ConfigPath)) return list;
                foreach (string raw in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    Reviewer r = new Reviewer();
                    r.Login = line.Substring(0, eq).Trim();
                    string rest = line.Substring(eq + 1);
                    int bar = rest.IndexOf('|');
                    r.Name = (bar >= 0 ? rest.Substring(0, bar) : rest).Trim();
                    if (bar >= 0)
                        foreach (string m in rest.Substring(bar + 1).Split(';'))
                            if (m.Trim().Length > 0) r.Markers.Add(m.Trim());
                    list.Add(r);
                }
            }
            catch (Exception ex) { Logger.Log("revisores.cfg: " + ex.Message); }
            return list;
        }

        static readonly Regex RemoteRx = new Regex(@"github\.com[:/]([^/\s]+/[^/\s]+?)(\.git)?\s*$");

        public static string RepoOf(string folder)
        {
            string url = GitScanner.Run(folder, "remote get-url origin");
            if (url == null) return null;
            Match m = RemoteRx.Match(url.Trim());
            return m.Success ? m.Groups[1].Value : null;
        }

        static string RunGh(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(GhExe, args);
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
                    if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return null; }
                    return p.ExitCode == 0 ? outp : null;
                }
            }
            catch { return null; }
        }

        // keys: "dono/repo#123"
        public static Dictionary<string, PrInfo> Fetch(IEnumerable<string> keys, List<Reviewer> reviewers)
        {
            Dictionary<string, PrInfo> result = new Dictionary<string, PrInfo>(StringComparer.OrdinalIgnoreCase);
            if (reviewers.Count == 0) return result;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;

            foreach (string key in keys)
            {
                int h = key.LastIndexOf('#');
                string repo = key.Substring(0, h);
                int number = int.Parse(key.Substring(h + 1), CultureInfo.InvariantCulture);
                string json = RunGh("pr view " + number + " --repo " + repo + " --json state,mergedAt,comments,reviews");
                if (json == null) continue;
                Dictionary<string, object> root;
                try { root = ser.Deserialize<Dictionary<string, object>>(json); } catch { continue; }

                PrInfo info = new PrInfo();
                info.Repo = repo;
                info.Number = number;
                info.State = Str(root, "state");
                info.MergedAt = Time(Str(root, "mergedAt"));

                foreach (object o in Items(root, "comments"))
                {
                    Dictionary<string, object> c = o as Dictionary<string, object>;
                    if (c == null) continue;
                    string login = Login(c);
                    string body = Str(c, "body") ?? "";
                    Reviewer r = Match(reviewers, login, body);
                    if (r == null) continue;
                    Consider(info, r, Time(Str(c, "createdAt")), KindFromBody(body));
                }
                foreach (object o in Items(root, "reviews"))
                {
                    Dictionary<string, object> rv = o as Dictionary<string, object>;
                    if (rv == null) continue;
                    string login = Login(rv);
                    string body = Str(rv, "body") ?? "";
                    string state = Str(rv, "state") ?? "";
                    // Revisão formal: aprovação ou pedido de mudanças contam sempre
                    Reviewer r = FindLogin(reviewers, login);
                    if (r == null) continue;
                    if (state != "APPROVED" && state != "CHANGES_REQUESTED" && Match(reviewers, login, body) == null) continue;
                    string kind = state == "APPROVED" ? "aprovou" : state == "CHANGES_REQUESTED" ? "pediu mudanças" : KindFromBody(body);
                    Consider(info, r, Time(Str(rv, "submittedAt")), kind);
                }
                result[key] = info;
            }
            return result;
        }

        static void Consider(PrInfo info, Reviewer r, DateTime? at, string kind)
        {
            if (!at.HasValue) return;
            if (info.LastReviewAt.HasValue && info.LastReviewAt.Value >= at.Value) return;
            info.LastReviewAt = at;
            info.Reviewer = r.Name;
            info.Kind = kind;
        }

        static Reviewer FindLogin(List<Reviewer> reviewers, string login)
        {
            foreach (Reviewer r in reviewers)
                if (string.Equals(r.Login, login, StringComparison.OrdinalIgnoreCase)) return r;
            return null;
        }

        static Reviewer Match(List<Reviewer> reviewers, string login, string body)
        {
            Reviewer r = FindLogin(reviewers, login);
            if (r == null) return null;
            if (r.Markers.Count == 0) return r;
            foreach (string m in r.Markers)
                if (body.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) return r;
            return null;
        }

        static string KindFromBody(string body)
        {
            string b = body.ToLowerInvariant();
            if (b.Contains("pede mudanças") || b.Contains("pede mudancas")) return "pediu mudanças";
            if (b.Contains("pode fundir")) return "pode fundir-se";
            if (b.Contains("decisão") || b.Contains("decisao")) return "decidiu";
            return "respondeu";
        }

        static string Login(Dictionary<string, object> d)
        {
            object a;
            if (!d.TryGetValue("author", out a)) return "";
            Dictionary<string, object> ad = a as Dictionary<string, object>;
            return ad != null ? (Str(ad, "login") ?? "") : "";
        }

        static IEnumerable Items(Dictionary<string, object> d, string k)
        {
            object o;
            if (d.TryGetValue(k, out o) && o is IEnumerable && !(o is string)) return (IEnumerable)o;
            return new object[0];
        }

        static string Str(Dictionary<string, object> d, string k)
        {
            object o;
            if (d == null || !d.TryGetValue(k, out o) || o == null) return null;
            return Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        static DateTime? Time(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return null;
            DateTime d;
            if (DateTime.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d))
                return d.ToLocalTime();
            return null;
        }
    }
}
