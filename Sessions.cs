// Tokens por sessão: lê as transcrições do Claude Code (~/.claude/projects/*/*.jsonl)
// de forma incremental (só os bytes novos de cada ficheiro em cada passagem).

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace ClaudeUsageWidget
{
    class SessionInfo
    {
        public string Id;
        public string Title;
        public string Project;
        public string Model;
        public DateTime LastActivity;
        public long Input, Output, CacheWrite, CacheRead;
        public long AgentTokens;   // parte do total que veio de subagentes
        public long Context;       // tamanho do contexto no último pedido
        public long Total { get { return Input + Output + CacheWrite + CacheRead; } }
        // Número principal: o que a sessão realmente processou de novo (a cache lida é o
        // mesmo contexto relido a cada mensagem e fica à parte)
        public long Main { get { return Input + Output + CacheWrite; } }
        public bool Active { get { return (DateTime.Now - LastActivity).TotalMinutes < 10; } }
    }

    class TokenSummary
    {
        public long Today;          // entrada + saída + cache escrita
        public long TodayCacheRead;
        public long WeekCacheRead;
        public int SessionsToday;
        public long[] Days = new long[7]; // [0] = há 6 dias ... [6] = hoje
        public long Week;
    }

    static class SessionScanner
    {
        const int DaysBack = 7;

        class Msg { public long In, Out, CW, CR; public DateTime Day; }

        class FileState
        {
            public long Offset;
            public DateTime LastWrite;
            public string SessionId;
            public bool IsAgent;
            public string Title;
            public string Cwd;
            public string Model;
            public DateTime Last;
            public long Context;
            public Dictionary<string, Msg> Msgs = new Dictionary<string, Msg>();
        }

        static readonly Dictionary<string, FileState> Cache = new Dictionary<string, FileState>(StringComparer.OrdinalIgnoreCase);
        static readonly object Gate = new object();
        static readonly JavaScriptSerializer Ser = CreateSer();

        static JavaScriptSerializer CreateSer()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            return s;
        }

        public static string Root
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".claude", "projects");
            }
        }

        public static List<SessionInfo> Scan(out TokenSummary summary)
        {
            lock (Gate)
            {
                DateTime cutoff = DateTime.Now.Date.AddDays(-(DaysBack - 1));
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (Directory.Exists(Root))
                {
                    foreach (string projDir in SafeDirs(Root))
                    {
                        foreach (string f in SafeFiles(projDir, "*.jsonl"))
                            Visit(f, false, cutoff, seen);
                        foreach (string sessDir in SafeDirs(projDir))
                        {
                            string sub = Path.Combine(sessDir, "subagents");
                            if (!Directory.Exists(sub)) continue;
                            foreach (string f in SafeFiles(sub, "*.jsonl"))
                                Visit(f, true, cutoff, seen);
                        }
                    }
                }

                // Esquece ficheiros que desapareceram ou ficaram antigos
                List<string> gone = new List<string>();
                foreach (string k in Cache.Keys) if (!seen.Contains(k)) gone.Add(k);
                foreach (string k in gone) Cache.Remove(k);

                return Aggregate(out summary);
            }
        }

        static IEnumerable<string> SafeDirs(string d)
        {
            try { return Directory.GetDirectories(d); } catch { return new string[0]; }
        }

        static IEnumerable<string> SafeFiles(string d, string pattern)
        {
            try { return Directory.GetFiles(d, pattern); } catch { return new string[0]; }
        }

        static void Visit(string path, bool isAgent, DateTime cutoff, HashSet<string> seen)
        {
            FileInfo fi;
            try { fi = new FileInfo(path); } catch { return; }
            if (!fi.Exists || fi.LastWriteTime < cutoff) return;
            seen.Add(path);

            FileState st;
            if (!Cache.TryGetValue(path, out st))
            {
                st = new FileState();
                st.IsAgent = isAgent;
                st.SessionId = isAgent
                    ? Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)))
                    : Path.GetFileNameWithoutExtension(path);
                Cache[path] = st;
            }
            if (fi.Length < st.Offset) { st.Offset = 0; st.Msgs.Clear(); } // ficheiro reescrito
            if (fi.Length == st.Offset) return;

            try { ReadNew(path, st); }
            catch (Exception ex) { Logger.Log("Sessões: erro a ler " + Path.GetFileName(path) + ": " + ex.Message); }
            st.LastWrite = fi.LastWriteTime;
        }

        static void ReadNew(string path, FileState st)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(st.Offset, SeekOrigin.Begin);
                byte[] buf = new byte[1 << 20];
                MemoryStream cur = new MemoryStream();
                long pos = st.Offset;
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    int start = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (buf[i] != (byte)'\n') continue;
                        cur.Write(buf, start, i - start);
                        long len = cur.Length;
                        if (len > 0) HandleLine(Encoding.UTF8.GetString(cur.GetBuffer(), 0, (int)len), st);
                        pos += len + 1;
                        cur.SetLength(0);
                        start = i + 1;
                    }
                    cur.Write(buf, start, n - start);
                }
                // Linha final incompleta (ainda a ser escrita) fica para a próxima passagem
                st.Offset = pos;
            }
        }

        static void HandleLine(string line, FileState st)
        {
            if (st.Cwd == null)
            {
                string cwd = JsonStr(line, "\"cwd\":\"", 0);
                if (cwd != null) st.Cwd = cwd.Replace("\\\\", "\\");
            }

            if (line.IndexOf("\"type\":\"ai-title\"", StringComparison.Ordinal) >= 0)
            {
                string t = JsonStr(line, "\"aiTitle\":\"", 0);
                if (!string.IsNullOrEmpty(t)) st.Title = Unescape(t);
                return;
            }

            if (line.IndexOf("\"type\":\"assistant\"", StringComparison.Ordinal) < 0) return;
            int u = line.LastIndexOf("\"usage\":{", StringComparison.Ordinal);
            if (u < 0) return;
            int m = line.IndexOf("\"message\":{", StringComparison.Ordinal);
            if (m < 0) return;
            string id = JsonStr(line, "\"id\":\"", m);
            if (id == null) return;

            string usageJson = Balanced(line, u + 8);
            if (usageJson == null) return;
            Dictionary<string, object> usage;
            try { usage = Ser.Deserialize<Dictionary<string, object>>(usageJson); }
            catch { return; }
            if (usage == null) return;

            Msg msg = new Msg();
            msg.In = Num(usage, "input_tokens");
            msg.Out = Num(usage, "output_tokens");
            msg.CW = Num(usage, "cache_creation_input_tokens");
            msg.CR = Num(usage, "cache_read_input_tokens");

            DateTime ts = DateTime.Now;
            string tsS = JsonStr(line, "\"timestamp\":\"", line.LastIndexOf("\"timestamp\":\"", StringComparison.Ordinal));
            DateTime parsed;
            if (tsS != null && DateTime.TryParse(tsS, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out parsed))
                ts = parsed.ToLocalTime();
            msg.Day = ts.Date;

            st.Msgs[id] = msg; // a última versão do mesmo pedido substitui a anterior
            if (ts >= st.Last)
            {
                st.Last = ts;
                st.Context = msg.In + msg.CW + msg.CR;
                string model = JsonStr(line, "\"model\":\"", m);
                if (model != null && model.StartsWith("claude", StringComparison.Ordinal)) st.Model = model;
            }
        }

        static List<SessionInfo> Aggregate(out TokenSummary summary)
        {
            summary = new TokenSummary();
            DateTime today = DateTime.Now.Date;
            Dictionary<string, SessionInfo> byId = new Dictionary<string, SessionInfo>();
            HashSet<string> activeToday = new HashSet<string>();

            foreach (FileState st in Cache.Values)
            {
                SessionInfo s;
                if (!byId.TryGetValue(st.SessionId, out s))
                {
                    s = new SessionInfo();
                    s.Id = st.SessionId;
                    byId[st.SessionId] = s;
                }
                if (!st.IsAgent)
                {
                    if (st.Title != null) s.Title = st.Title;
                    if (st.Cwd != null) s.Project = ProjectName(st.Cwd);
                    if (st.Model != null) s.Model = st.Model;
                    s.Context = st.Context;
                }
                if (st.Last > s.LastActivity) s.LastActivity = st.Last;

                foreach (Msg msg in st.Msgs.Values)
                {
                    long tot = msg.In + msg.Out + msg.CW;
                    s.Input += msg.In; s.Output += msg.Out; s.CacheWrite += msg.CW; s.CacheRead += msg.CR;
                    if (st.IsAgent) s.AgentTokens += tot;
                    int idx = 6 - (int)(today - msg.Day).TotalDays;
                    if (idx >= 0 && idx <= 6) { summary.Days[idx] += tot; summary.Week += tot; summary.WeekCacheRead += msg.CR; }
                    if (msg.Day == today)
                    {
                        summary.Today += tot;
                        summary.TodayCacheRead += msg.CR;
                        activeToday.Add(st.SessionId);
                    }
                }
            }

            List<SessionInfo> list = new List<SessionInfo>();
            foreach (SessionInfo s in byId.Values)
            {
                if (s.Total == 0) continue;
                if (string.IsNullOrEmpty(s.Title)) s.Title = "Sessão " + s.Id.Substring(0, Math.Min(8, s.Id.Length));
                if (string.IsNullOrEmpty(s.Project)) s.Project = "—";
                list.Add(s);
            }
            list.Sort(delegate (SessionInfo a, SessionInfo b) { return b.LastActivity.CompareTo(a.LastActivity); });
            summary.SessionsToday = activeToday.Count;
            return list;
        }

        static string ProjectName(string cwd)
        {
            string c = cwd.TrimEnd('\\', '/');
            int i = Math.Max(c.LastIndexOf('\\'), c.LastIndexOf('/'));
            return i >= 0 ? c.Substring(i + 1) : c;
        }

        // ---- leitura ligeira de JSON sem desserializar a linha inteira

        static string JsonStr(string s, string key, int from)
        {
            if (from < 0) return null;
            int i = s.IndexOf(key, from, StringComparison.Ordinal);
            if (i < 0) return null;
            i += key.Length;
            StringBuilder sb = new StringBuilder();
            for (int j = i; j < s.Length; j++)
            {
                char c = s[j];
                if (c == '\\' && j + 1 < s.Length) { sb.Append(c).Append(s[j + 1]); j++; continue; }
                if (c == '"') return sb.ToString();
                sb.Append(c);
                if (sb.Length > 2000) return null;
            }
            return null;
        }

        static string Unescape(string jsonEscaped)
        {
            try { return Ser.Deserialize<string>("\"" + jsonEscaped + "\""); }
            catch { return jsonEscaped; }
        }

        static string Balanced(string s, int openIdx)
        {
            if (openIdx >= s.Length || s[openIdx] != '{') return null;
            int depth = 0;
            bool inStr = false;
            for (int j = openIdx; j < s.Length; j++)
            {
                char c = s[j];
                if (inStr)
                {
                    if (c == '\\') j++;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{') depth++;
                else if (c == '}') { depth--; if (depth == 0) return s.Substring(openIdx, j - openIdx + 1); }
            }
            return null;
        }

        static long Num(Dictionary<string, object> d, string k)
        {
            object o;
            if (!d.TryGetValue(k, out o) || o == null) return 0;
            try { return Convert.ToInt64(o); } catch { return 0; }
        }
    }
}
