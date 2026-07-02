// Claude Usage Widget — ícone na área de notificação com o consumo do Claude.
// Lê o token OAuth do Claude Code (~/.claude/.credentials.json) e consulta o
// endpoint de utilização (o mesmo que alimenta o /usage do Claude Code).
// Compilado com o csc.exe do .NET Framework 4.8 embutido no Windows (C# 5).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("Claude Usage Widget")]
[assembly: AssemblyProduct("Claude Usage Widget")]
[assembly: AssemblyVersion(ClaudeUsageWidget.AppInfo.Version)]
[assembly: AssemblyFileVersion(ClaudeUsageWidget.AppInfo.Version)]

namespace ClaudeUsageWidget
{
    static class AppInfo
    {
        public const string Version = "1.2.0";

        // "dono/repo" público no GitHub onde as releases são publicadas.
        // Vazio = verificação de atualizações desligada.
        public const string UpdateRepo = "avenidasinvertidas/claude-usage-widget";
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool preview = args != null && Array.IndexOf(args, "--preview") >= 0;
            bool updated = args != null && Array.IndexOf(args, "--updated") >= 0;

            // Instância única. Após uma atualização, a instância nova espera
            // alguns segundos que a antiga saia e liberte o mutex.
            Mutex mutex = new Mutex(false, "ClaudeUsageWidget_SingleInstance");
            bool owned = false;
            try { owned = mutex.WaitOne(updated ? 15000 : 0, false); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) return;
            GC.KeepAlive(mutex);

            ServicePointManager.SecurityProtocol = ServicePointManager.SecurityProtocol | SecurityProtocolType.Tls12;
            Settings.Load();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayContext(preview, updated));
        }
    }

    // ------------------------------------------------------- atualizações --

    class UpdateInfo
    {
        public Version Version;
        public string TagName;
        public string AssetUrl;
    }

    static class Updater
    {
        public static bool Available
        {
            get { return AppInfo.UpdateRepo.Length > 0; }
        }

        // Consulta a release mais recente; devolve null se já estamos atuais.
        public static UpdateInfo Check()
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(
                "https://api.github.com/repos/" + AppInfo.UpdateRepo + "/releases/latest");
            req.Method = "GET";
            req.UserAgent = "ClaudeUsageWidget/" + AppInfo.Version;
            req.Accept = "application/vnd.github+json";
            req.Timeout = 20000;

            string json;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                json = sr.ReadToEnd();

            JavaScriptSerializer ser = new JavaScriptSerializer();
            Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
            if (root == null) return null;

            object tagObj;
            root.TryGetValue("tag_name", out tagObj);
            string tag = tagObj as string;
            if (string.IsNullOrEmpty(tag)) return null;

            Version latest;
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out latest)) return null;
            if (latest <= new Version(AppInfo.Version)) return null;

            object assetsObj;
            root.TryGetValue("assets", out assetsObj);
            System.Collections.IEnumerable assets = assetsObj as System.Collections.IEnumerable;
            if (assets == null) return null;

            foreach (object a in assets)
            {
                Dictionary<string, object> ad = a as Dictionary<string, object>;
                if (ad == null) continue;
                object nameObj, urlObj;
                ad.TryGetValue("name", out nameObj);
                ad.TryGetValue("browser_download_url", out urlObj);
                if ((nameObj as string) == "ClaudeUsage.exe" && urlObj is string)
                {
                    UpdateInfo info = new UpdateInfo();
                    info.Version = latest;
                    info.TagName = tag;
                    info.AssetUrl = (string)urlObj;
                    return info;
                }
            }
            return null;
        }

        // Descarrega e troca o exe: atual → .old, novo → nome atual.
        // O Windows permite renomear um exe em execução (apagar é que não).
        public static bool Apply(UpdateInfo info)
        {
            string exe = Application.ExecutablePath;
            string tmp = exe + ".new";
            string old = exe + ".old";

            using (WebClient wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "ClaudeUsageWidget/" + AppInfo.Version;
                wc.DownloadFile(info.AssetUrl, tmp);
            }

            // Validação mínima: é um PE ("MZ") com tamanho plausível
            FileInfo fi = new FileInfo(tmp);
            bool valid = fi.Exists && fi.Length > 20 * 1024 && fi.Length < 10 * 1024 * 1024;
            if (valid)
            {
                using (FileStream fs = File.OpenRead(tmp))
                {
                    valid = fs.ReadByte() == 'M' && fs.ReadByte() == 'Z';
                }
            }
            if (!valid)
            {
                try { File.Delete(tmp); } catch { }
                Logger.Log("Atualização rejeitada: download inválido");
                return false;
            }

            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try
            {
                File.Move(tmp, exe);
            }
            catch
            {
                File.Move(old, exe); // repõe o original
                throw;
            }
            return true;
        }

        // Limpa o resto da atualização anterior (chamado no arranque)
        public static void CleanupOld()
        {
            try
            {
                string old = Application.ExecutablePath + ".old";
                if (File.Exists(old)) File.Delete(old);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- tema --

    static class Theme
    {
        // Superfícies (contraste validado: todos os estados >= 3:1 no cartão)
        public static readonly Color PanelBg = ColorFromHex("#1E1D1B");
        public static readonly Color Card = ColorFromHex("#292826");
        public static readonly Color CardBorder = Color.FromArgb(26, 255, 255, 255);

        // Tinta (texto nunca usa a cor de estado — a barra é que a transporta)
        public static readonly Color InkPrimary = ColorFromHex("#FFFFFF");
        public static readonly Color InkSecondary = ColorFromHex("#C3C2B7");
        public static readonly Color InkMuted = ColorFromHex("#898781");

        // Marca Claude (só chrome: ponto do cabeçalho, link, ícone do exe)
        public static readonly Color Accent = ColorFromHex("#D97757");

        // Paleta de estado (fixa, validada para superfície escura)
        public static readonly Color Good = ColorFromHex("#0CA30C");
        public static readonly Color Warning = ColorFromHex("#FAB219");
        public static readonly Color Serious = ColorFromHex("#EC835A");
        public static readonly Color Critical = ColorFromHex("#D03B3B");
        public static readonly Color Neutral = ColorFromHex("#898781");

        public static Color ForUtilization(double pct)
        {
            if (pct >= 90) return Critical;
            if (pct >= 75) return Serious;
            if (pct >= 50) return Warning;
            return Good;
        }

        // Tinta legível sobre um preenchimento, escolhida pela luminância
        public static Color InkOn(Color fill)
        {
            double lum = 0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B;
            return lum > 150 ? PanelBg : Color.White;
        }

        public static Color ColorFromHex(string hex)
        {
            return ColorTranslator.FromHtml(hex);
        }

        public static Color Mix(Color c, Color to, double f)
        {
            return Color.FromArgb(c.A,
                (int)Math.Round(c.R + (to.R - c.R) * f),
                (int)Math.Round(c.G + (to.G - c.G) * f),
                (int)Math.Round(c.B + (to.B - c.B) * f));
        }

        public static Color Lighten(Color c, double f) { return Mix(c, Color.White, f); }
        public static Color Darken(Color c, double f) { return Mix(c, Color.Black, f); }

        public static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            GraphicsPath p = new GraphicsPath();
            float d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Medidor tipo "pill": o preenchimento carrega o estado; o trilho é um
        // passo esbatido da mesma cor (nunca um cinzento genérico).
        public static void DrawMeter(Graphics g, RectangleF r, double frac, Color fill, bool hasData)
        {
            Color trackBase = hasData ? fill : InkMuted;
            using (GraphicsPath track = RoundedRect(r, r.Height / 2f))
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(56, trackBase)))
                g.FillPath(tb, track);
            if (hasData && frac > 0)
            {
                float w = (float)(r.Width * Math.Min(1.0, frac));
                if (w < r.Height) w = r.Height;
                using (GraphicsPath fp = RoundedRect(new RectangleF(r.X, r.Y, w, r.Height), r.Height / 2f))
                using (SolidBrush fb = new SolidBrush(fill))
                    g.FillPath(fb, fp);
            }
        }
    }

    // ------------------------------------------------------------- dados --

    class UsageWindow
    {
        public double? Utilization;
        public DateTime? ResetsAt; // hora local
    }

    class UsageData
    {
        public UsageWindow FiveHour;
        public UsageWindow SevenDay;
        public UsageWindow SevenDayOpus;
        public UsageWindow SevenDaySonnet;
        public bool ExtraEnabled;
        public double? ExtraUsed;
        public double? ExtraLimit;
        public DateTime FetchedAt;
    }

    class ApiResult
    {
        public UsageData Data;      // null em caso de erro
        public int StatusCode;      // 0 se não houve resposta HTTP
        public string Error;        // mensagem curta para UI/log
    }

    static class Api
    {
        // O endpoint exige um User-Agent no formato claude-code/<versão>;
        // sem ele aplica rate-limiting agressivo (429 persistentes).
        const string UserAgent = "claude-code/2.0.14";
        const string Url = "https://api.anthropic.com/api/oauth/usage";

        public static string SubscriptionType; // "max" / "pro" / null

        public static string CredentialsPath
        {
            get
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(Path.Combine(home, ".claude"), ".credentials.json");
            }
        }

        static string ReadAccessToken()
        {
            string env = Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN");
            if (!string.IsNullOrEmpty(env)) return env;

            if (!File.Exists(CredentialsPath)) return null;
            try
            {
                string json = File.ReadAllText(CredentialsPath, Encoding.UTF8);
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
                Dictionary<string, object> oauth = GetVal(root, "claudeAiOauth") as Dictionary<string, object>;
                if (oauth == null) return null;
                SubscriptionType = GetVal(oauth, "subscriptionType") as string;
                return GetVal(oauth, "accessToken") as string;
            }
            catch (Exception ex)
            {
                Logger.Log("Erro a ler credenciais: " + ex.Message);
                return null;
            }
        }

        public static ApiResult Fetch()
        {
            ApiResult r = new ApiResult();
            string token = ReadAccessToken();
            if (string.IsNullOrEmpty(token))
            {
                r.Error = "Sem credenciais do Claude Code";
                return r;
            }

            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(Url);
                req.Method = "GET";
                req.Headers["Authorization"] = "Bearer " + token;
                req.Headers["anthropic-beta"] = "oauth-2025-04-20";
                req.UserAgent = UserAgent;
                req.Accept = "application/json";
                req.Timeout = 20000;

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string json = sr.ReadToEnd();
                    r.StatusCode = (int)resp.StatusCode;
                    r.Data = ParseUsage(json);
                    if (r.Data == null) r.Error = "Resposta inesperada da API";
                }
            }
            catch (WebException wex)
            {
                HttpWebResponse resp = wex.Response as HttpWebResponse;
                if (resp != null)
                {
                    r.StatusCode = (int)resp.StatusCode;
                    r.Error = "HTTP " + r.StatusCode;
                }
                else
                {
                    r.Error = "Sem ligação";
                }
                Logger.Log("Fetch falhou: " + r.Error + " (" + wex.Message + ")");
            }
            catch (Exception ex)
            {
                r.Error = "Erro: " + ex.Message;
                Logger.Log("Fetch falhou: " + ex.Message);
            }
            return r;
        }

        static UsageData ParseUsage(string json)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
                if (root == null) return null;

                UsageData d = new UsageData();
                d.FiveHour = ParseWindow(GetVal(root, "five_hour"));
                d.SevenDay = ParseWindow(GetVal(root, "seven_day"));
                d.SevenDayOpus = ParseWindow(GetVal(root, "seven_day_opus"));
                d.SevenDaySonnet = ParseWindow(GetVal(root, "seven_day_sonnet"));

                Dictionary<string, object> extra = GetVal(root, "extra_usage") as Dictionary<string, object>;
                if (extra != null)
                {
                    object en = GetVal(extra, "is_enabled");
                    d.ExtraEnabled = (en is bool) && (bool)en;
                    d.ExtraUsed = ToDouble(GetVal(extra, "used_credits"));
                    d.ExtraLimit = ToDouble(GetVal(extra, "monthly_limit"));
                }
                d.FetchedAt = DateTime.Now;

                // Se nenhum campo conhecido veio preenchido, trata como esquema desconhecido.
                if (d.FiveHour == null && d.SevenDay == null) return null;
                return d;
            }
            catch (Exception ex)
            {
                Logger.Log("Erro a interpretar JSON: " + ex.Message);
                return null;
            }
        }

        static UsageWindow ParseWindow(object o)
        {
            Dictionary<string, object> d = o as Dictionary<string, object>;
            if (d == null) return null;
            UsageWindow w = new UsageWindow();
            w.Utilization = ToDouble(GetVal(d, "utilization"));
            w.ResetsAt = ToLocalTime(GetVal(d, "resets_at") as string);
            return w;
        }

        static object GetVal(Dictionary<string, object> d, string key)
        {
            if (d == null) return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        static double? ToDouble(object o)
        {
            if (o == null) return null;
            try { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        static DateTime? ToLocalTime(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return null;
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.None, out dto))
                return dto.ToLocalTime().DateTime;
            return null;
        }
    }

    static class Logger
    {
        static readonly object Gate = new object();

        public static string Dir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ClaudeUsageWidget");
            }
        }

        public static void Log(string msg)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Dir);
                    string file = Path.Combine(Dir, "log.txt");
                    FileInfo fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > 200 * 1024) fi.Delete();
                    File.AppendAllText(file,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    static class Settings
    {
        public static string IconStyle = "number"; // "number" | "ring"

        static string PathFile
        {
            get { return Path.Combine(Logger.Dir, "settings.txt"); }
        }

        public static void Load()
        {
            try
            {
                if (!File.Exists(PathFile)) return;
                string s = File.ReadAllText(PathFile).Trim();
                if (s == "ring" || s == "number") IconStyle = s;
            }
            catch { }
        }

        public static void Save()
        {
            try
            {
                Directory.CreateDirectory(Logger.Dir);
                File.WriteAllText(PathFile, IconStyle);
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- tray --

    class TrayContext : ApplicationContext
    {
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        const int PollIntervalMs = 180 * 1000; // limite seguro do endpoint: ~3 min

        readonly NotifyIcon trayIcon;
        readonly System.Windows.Forms.Timer timer;
        readonly Form invokeTarget; // form oculto, só para marshaling para a thread de UI
        readonly ToolStripMenuItem styleNumber;
        readonly ToolStripMenuItem styleRing;
        DetailForm detail;

        UsageData last;
        bool stale;          // 401: token expirado, dados antigos
        string statusNote;   // mensagem curta de estado (erro, rate-limit, ...)
        int backoff;         // nível de backoff para 429
        bool notifiedHigh;   // já avisou que passou dos 90%?
        bool previewPending; // --preview: abre o detalhe após o 1.º fetch
        volatile bool fetching;
        volatile bool updating;
        bool firstUpdateCheckDone;
        System.Windows.Forms.Timer updateTimer;
        IntPtr currentIconHandle = IntPtr.Zero;

        public TrayContext(bool preview, bool justUpdated)
        {
            previewPending = preview;
            Updater.CleanupOld();

            invokeTarget = new Form();
            IntPtr forceHandle = invokeTarget.Handle; // força a criação do handle
            GC.KeepAlive(forceHandle);

            styleNumber = new ToolStripMenuItem("Quadrado com número");
            styleRing = new ToolStripMenuItem("Anel de progresso");
            styleNumber.Click += delegate { SetIconStyle("number"); };
            styleRing.Click += delegate { SetIconStyle("ring"); };
            ToolStripMenuItem styleMenu = new ToolStripMenuItem("Estilo do ícone");
            styleMenu.DropDownItems.Add(styleNumber);
            styleMenu.DropDownItems.Add(styleRing);
            UpdateStyleChecks();

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Ver detalhe", null, delegate { ToggleDetail(); });
            menu.Items.Add("Atualizar agora", null, delegate { RefreshNow(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(styleMenu);
            ToolStripMenuItem startupItem = new ToolStripMenuItem("Iniciar com o Windows");
            startupItem.CheckOnClick = true;
            startupItem.Checked = Startup.IsEnabled();
            startupItem.CheckedChanged += delegate { Startup.SetEnabled(startupItem.Checked); };
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Procurar atualizações  (v" + AppInfo.Version + ")", null,
                delegate { CheckForUpdates(true); });
            menu.Items.Add("Sair", null, delegate { ExitApp(); });

            trayIcon = new NotifyIcon();
            trayIcon.ContextMenuStrip = menu;
            trayIcon.Visible = true;
            trayIcon.MouseUp += OnTrayMouseUp;
            SetIcon("?", 0, Theme.Neutral);
            SetTooltip("Claude Usage — a obter dados...");

            timer = new System.Windows.Forms.Timer();
            timer.Interval = PollIntervalMs;
            timer.Tick += delegate { StartFetch(); };
            timer.Start();

            // Atualizações: primeira verificação 30 s após arrancar, depois a cada 24 h
            if (Updater.Available)
            {
                updateTimer = new System.Windows.Forms.Timer();
                updateTimer.Interval = 30 * 1000;
                updateTimer.Tick += delegate
                {
                    if (!firstUpdateCheckDone)
                    {
                        firstUpdateCheckDone = true;
                        updateTimer.Interval = 24 * 60 * 60 * 1000;
                    }
                    CheckForUpdates(false);
                };
                updateTimer.Start();
            }

            ShowFirstRunTip();
            StartFetch();

            if (justUpdated)
                trayIcon.ShowBalloonTip(6000, "Claude Usage Widget",
                    "Atualizado para a versão " + AppInfo.Version + ".", ToolTipIcon.Info);
        }

        void CheckForUpdates(bool manual)
        {
            if (!Updater.Available)
            {
                if (manual)
                    trayIcon.ShowBalloonTip(5000, "Claude Usage Widget",
                        "As atualizações automáticas não estão configuradas nesta versão.", ToolTipIcon.Info);
                return;
            }
            if (updating) return;
            updating = true;

            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateInfo info = null;
                bool checkFailed = false;
                try { info = Updater.Check(); }
                catch (Exception ex) { checkFailed = true; Logger.Log("Verificação de atualização falhou: " + ex.Message); }

                bool applied = false;
                if (info != null)
                {
                    try { applied = Updater.Apply(info); }
                    catch (Exception ex) { Logger.Log("Atualização falhou: " + ex.Message); }
                }

                try
                {
                    invokeTarget.BeginInvoke((MethodInvoker)delegate
                    {
                        updating = false;
                        if (applied)
                        {
                            Process.Start(Application.ExecutablePath, "--updated");
                            ExitApp();
                        }
                        else if (manual && info != null)
                        {
                            trayIcon.ShowBalloonTip(6000, "Claude Usage Widget",
                                "A atualização para " + info.TagName + " falhou — vê o log.", ToolTipIcon.Warning);
                        }
                        else if (manual && checkFailed)
                        {
                            trayIcon.ShowBalloonTip(6000, "Claude Usage Widget",
                                "Não foi possível verificar atualizações.", ToolTipIcon.Warning);
                        }
                        else if (manual)
                        {
                            trayIcon.ShowBalloonTip(5000, "Claude Usage Widget",
                                "Já estás na versão mais recente (v" + AppInfo.Version + ").", ToolTipIcon.Info);
                        }
                    });
                }
                catch { updating = false; }
            });
        }

        void RefreshNow()
        {
            backoff = 0;
            timer.Interval = PollIntervalMs;
            StartFetch();
        }

        void SetIconStyle(string style)
        {
            Settings.IconStyle = style;
            Settings.Save();
            UpdateStyleChecks();
            RefreshUi();
        }

        void UpdateStyleChecks()
        {
            styleNumber.Checked = Settings.IconStyle == "number";
            styleRing.Checked = Settings.IconStyle == "ring";
        }

        void OnTrayMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) ToggleDetail();
        }

        void ToggleDetail()
        {
            if (detail == null) detail = new DetailForm(RefreshNow);
            if (detail.Visible) { detail.Hide(); return; }
            detail.SetData(last, stale, statusNote);
            detail.ShowNearTray();
        }

        void StartFetch()
        {
            if (fetching) return;
            fetching = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                ApiResult r = Api.Fetch();
                try
                {
                    invokeTarget.BeginInvoke((MethodInvoker)delegate { ApplyResult(r); });
                }
                catch { fetching = false; }
            });
        }

        void ApplyResult(ApiResult r)
        {
            fetching = false;

            if (r.Data != null)
            {
                last = r.Data;
                stale = false;
                statusNote = null;
                backoff = 0;
            }
            else if (r.StatusCode == 401 || r.StatusCode == 403)
            {
                stale = true;
                statusNote = "Sessão expirada — abre o Claude Code para renovar";
            }
            else if (r.StatusCode == 429)
            {
                if (backoff < 3) backoff++;
                statusNote = "Muitos pedidos — a aguardar";
            }
            else
            {
                statusNote = r.Error;
            }

            // Backoff: 3 → 6 → 12 → 15 min (máx.)
            int interval = PollIntervalMs;
            for (int i = 0; i < backoff; i++) interval = interval * 2;
            if (interval > 15 * 60 * 1000) interval = 15 * 60 * 1000;
            timer.Interval = interval;

            RefreshUi();

            if (previewPending && last != null)
            {
                previewPending = false;
                ToggleDetail();
            }
        }

        void RefreshUi()
        {
            if (last == null)
            {
                SetIcon("?", 0, Theme.Neutral);
                SetTooltip("Claude Usage\n" + (statusNote ?? "Sem dados"));
                return;
            }

            double five = last.FiveHour != null && last.FiveHour.Utilization.HasValue ? last.FiveHour.Utilization.Value : 0;
            double seven = last.SevenDay != null && last.SevenDay.Utilization.HasValue ? last.SevenDay.Utilization.Value : 0;
            double headline = Math.Max(five, seven);

            string text;
            if (headline >= 99.5) text = "!";
            else text = ((int)Math.Round(headline)).ToString(CultureInfo.InvariantCulture);

            Color bg = stale ? Theme.Neutral : Theme.ForUtilization(headline);
            SetIcon(text, headline, bg);

            string tip;
            if (stale)
            {
                tip = "Claude " + Pct(five) + " (dados " + last.FetchedAt.ToString("HH:mm") + ")\nAbre o Claude Code p/ atualizar";
            }
            else
            {
                UsageWindow binding = seven > five ? last.SevenDay : last.FiveHour;
                string bindName = seven > five ? "7d" : "5h";
                tip = "Claude  5h " + Pct(five) + " · 7d " + Pct(seven);
                if (binding != null && binding.ResetsAt.HasValue)
                    tip += "\n" + bindName + " reinicia " + FmtReset(binding.ResetsAt);
            }
            SetTooltip(tip);

            // Aviso único ao passar dos 90% (com histerese para voltar a armar)
            if (!stale)
            {
                if (headline >= 90 && !notifiedHigh)
                {
                    notifiedHigh = true;
                    string which = seven > five ? "limite semanal" : "sessão de 5h";
                    trayIcon.ShowBalloonTip(8000, "Claude quase no limite",
                        "A " + which + " está em " + Pct(headline) + ".", ToolTipIcon.Warning);
                }
                else if (headline < 85)
                {
                    notifiedHigh = false;
                }
            }

            if (detail != null && detail.Visible) detail.SetData(last, stale, statusNote);
        }

        static string Pct(double v)
        {
            return ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture) + "%";
        }

        public static string FmtReset(DateTime? dt)
        {
            if (!dt.HasValue) return "—";
            DateTime d = dt.Value;
            if (d.Date == DateTime.Now.Date) return d.ToString("HH:mm");
            return d.ToString("ddd HH:mm", new CultureInfo("pt-PT"));
        }

        // --------------------------------------------------- desenho do ícone

        void SetIcon(string text, double pct, Color status)
        {
            int target = SystemInformation.SmallIconSize.Width;
            if (target < 16) target = 16;

            Bitmap bmp;
            if (Settings.IconStyle == "ring")
                bmp = RenderRing(target, text, pct, status);
            else
                bmp = RenderBadge(target, text, status);

            IntPtr h = bmp.GetHicon();
            Icon icon = Icon.FromHandle(h);
            Icon old = trayIcon.Icon;
            IntPtr oldHandle = currentIconHandle;
            trayIcon.Icon = icon;
            currentIconHandle = h;
            if (old != null) old.Dispose();
            if (oldHandle != IntPtr.Zero) DestroyIcon(oldHandle);
            bmp.Dispose();
        }

        // Crachá: quadrado arredondado com gradiente subtil e número por cima.
        // Desenhado a 4x e reduzido com bicúbico para ficar nítido a 16 px.
        static Bitmap RenderBadge(int target, string text, Color status)
        {
            int S = target * 4;
            Bitmap big = new Bitmap(S, S, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(big))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.Clear(Color.Transparent);

                RectangleF rc = new RectangleF(S * 0.02f, S * 0.02f, S * 0.96f, S * 0.96f);
                float radius = S * 0.24f;
                using (GraphicsPath path = Theme.RoundedRect(rc, radius))
                {
                    using (LinearGradientBrush b = new LinearGradientBrush(
                        rc, Theme.Lighten(status, 0.16), Theme.Darken(status, 0.08), 90f))
                        g.FillPath(b, path);
                    using (Pen border = new Pen(Theme.Darken(status, 0.30), S * 0.035f))
                        g.DrawPath(border, path);
                }

                float fontSize;
                if (text.Length <= 1) fontSize = S * 0.68f;
                else if (text.Length == 2) fontSize = S * 0.52f;
                else fontSize = S * 0.40f;

                Color ink = Theme.InkOn(status);
                using (Font f = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    RectangleF tr = new RectangleF(0, -S * 0.02f, S, S);
                    if (ink == Color.White)
                    {
                        using (SolidBrush shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                            g.DrawString(text, f, shadow, new RectangleF(tr.X, tr.Y + S * 0.025f, tr.Width, tr.Height), sf);
                    }
                    using (SolidBrush inkBrush = new SolidBrush(ink))
                        g.DrawString(text, f, inkBrush, tr, sf);
                }
            }
            Bitmap result = Downscale(big, target);
            big.Dispose();
            return result;
        }

        // Anel de progresso: arco na cor de estado + número (para barras escuras).
        static Bitmap RenderRing(int target, string text, double pct, Color status)
        {
            int S = target * 4;
            Bitmap big = new Bitmap(S, S, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(big))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.Clear(Color.Transparent);

                float stroke = S * 0.10f;
                float inset = stroke / 2f + S * 0.02f;
                RectangleF rc = new RectangleF(inset, inset, S - inset * 2, S - inset * 2);

                using (Pen track = new Pen(Color.FromArgb(96, status), stroke))
                    g.DrawEllipse(track, rc);

                float sweep = (float)(Math.Min(100.0, Math.Max(0.0, pct)) * 3.6);
                if (pct > 0 && sweep < 12f) sweep = 12f;
                if (sweep > 0)
                {
                    using (Pen arc = new Pen(status, stroke))
                    {
                        arc.StartCap = LineCap.Round;
                        arc.EndCap = LineCap.Round;
                        g.DrawArc(arc, rc, -90f, sweep);
                    }
                }

                float fontSize = text.Length <= 1 ? S * 0.64f : (text.Length == 2 ? S * 0.54f : S * 0.40f);
                using (Font f = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (StringFormat sf = new StringFormat())
                using (SolidBrush ink = new SolidBrush(Color.White))
                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(90, 0, 0, 0)))
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    RectangleF tr = new RectangleF(0, -S * 0.01f, S, S);
                    g.DrawString(text, f, shadow, new RectangleF(tr.X, tr.Y + S * 0.025f, tr.Width, tr.Height), sf);
                    g.DrawString(text, f, ink, tr, sf);
                }
            }
            Bitmap result = Downscale(big, target);
            big.Dispose();
            return result;
        }

        static Bitmap Downscale(Bitmap big, int target)
        {
            Bitmap outB = new Bitmap(target, target, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(outB))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.DrawImage(big, new Rectangle(0, 0, target, target));
            }
            return outB;
        }

        void SetTooltip(string text)
        {
            // NotifyIcon.Text no .NET Framework está limitado a 63 caracteres.
            if (text.Length > 63) text = text.Substring(0, 62) + "…";
            trayIcon.Text = text;
        }

        void ShowFirstRunTip()
        {
            try
            {
                Directory.CreateDirectory(Logger.Dir);
                string flag = Path.Combine(Logger.Dir, "firstrun.flag");
                if (File.Exists(flag)) return;
                File.WriteAllText(flag, "1");
                trayIcon.ShowBalloonTip(15000, "Claude Usage Widget",
                    "Para ficar sempre visível: abre a seta ^ na barra e arrasta este ícone para junto do relógio. Clique esquerdo mostra o detalhe.",
                    ToolTipIcon.Info);
            }
            catch { }
        }

        void ExitApp()
        {
            timer.Stop();
            if (updateTimer != null) updateTimer.Stop();
            trayIcon.Visible = false;
            trayIcon.Dispose();
            if (detail != null) detail.Dispose();
            if (currentIconHandle != IntPtr.Zero) DestroyIcon(currentIconHandle);
            ExitThread();
        }
    }

    // ------------------------------------------------------------ arranque --

    static class Startup
    {
        static string ShortcutPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                    "Claude Usage Widget.lnk");
            }
        }

        public static bool IsEnabled()
        {
            return File.Exists(ShortcutPath);
        }

        public static void SetEnabled(bool on)
        {
            try
            {
                if (!on)
                {
                    if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
                    return;
                }
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(t);
                object sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                    new object[] { ShortcutPath });
                Type st = sc.GetType();
                st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc,
                    new object[] { Application.ExecutablePath });
                st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc,
                    new object[] { Path.GetDirectoryName(Application.ExecutablePath) });
                st.InvokeMember("Description", BindingFlags.SetProperty, null, sc,
                    new object[] { "Consumo do Claude na área de notificação" });
                st.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            }
            catch (Exception ex)
            {
                Logger.Log("Erro no atalho de arranque: " + ex.Message);
                MessageBox.Show("Não foi possível criar o atalho de arranque.\n" + ex.Message,
                    "Claude Usage Widget", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    // -------------------------------------------------------------- painel --

    class DetailForm : Form
    {
        [DllImport("dwmapi.dll", PreserveSig = true)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        const int PanelW = 344;
        const int Pad = 20;

        readonly StatTile tileFive;
        readonly StatTile tileSeven;
        readonly MiniRow rowOpus;
        readonly MiniRow rowSonnet;
        readonly Label extraLabel;
        readonly Label noteLabel;
        readonly Label footerLabel;
        readonly LinkLabel refreshLink;
        readonly Action onRefresh;

        public DetailForm(Action onRefreshAction)
        {
            onRefresh = onRefreshAction;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Theme.PanelBg;
            ForeColor = Theme.InkPrimary;
            Font = new Font("Segoe UI", 9.5f);
            Width = PanelW;

            int tileW = (PanelW - Pad * 2 - 8) / 2;
            tileFive = new StatTile("Sessão de 5 h");
            tileFive.SetBounds(Pad, 52, tileW, 104);
            tileSeven = new StatTile("Semana");
            tileSeven.SetBounds(Pad + tileW + 8, 52, tileW, 104);
            Controls.Add(tileFive);
            Controls.Add(tileSeven);

            rowOpus = new MiniRow("Semana — Opus");
            rowOpus.SetBounds(Pad, 170, PanelW - Pad * 2, 32);
            rowSonnet = new MiniRow("Semana — Sonnet");
            rowSonnet.SetBounds(Pad, 206, PanelW - Pad * 2, 32);
            Controls.Add(rowOpus);
            Controls.Add(rowSonnet);

            extraLabel = new Label();
            extraLabel.AutoSize = true;
            extraLabel.ForeColor = Theme.InkMuted;
            extraLabel.Font = new Font("Segoe UI", 9f);
            extraLabel.Left = Pad;
            Controls.Add(extraLabel);

            noteLabel = new Label();
            noteLabel.AutoSize = true;
            noteLabel.MaximumSize = new Size(PanelW - Pad * 2, 0);
            noteLabel.ForeColor = Theme.Serious;
            noteLabel.Font = new Font("Segoe UI", 9f);
            noteLabel.Left = Pad;
            Controls.Add(noteLabel);

            footerLabel = new Label();
            footerLabel.AutoSize = true;
            footerLabel.ForeColor = Theme.InkMuted;
            footerLabel.Font = new Font("Segoe UI", 8.5f);
            footerLabel.Left = Pad;
            Controls.Add(footerLabel);

            refreshLink = new LinkLabel();
            refreshLink.AutoSize = true;
            refreshLink.Text = "Atualizar";
            refreshLink.Font = new Font("Segoe UI", 8.75f);
            refreshLink.LinkColor = Theme.Accent;
            refreshLink.ActiveLinkColor = Theme.Lighten(Theme.Accent, 0.25);
            refreshLink.LinkBehavior = LinkBehavior.HoverUnderline;
            refreshLink.LinkClicked += delegate
            {
                footerLabel.Text = "A atualizar…";
                if (onRefresh != null) onRefresh();
            };
            Controls.Add(refreshLink);

            Relayout();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Cantos arredondados nativos do Windows 11 (com sombra do sistema)
            try
            {
                int pref = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref pref, 4);
            }
            catch { }
        }

        public void SetData(UsageData d, bool stale, string note)
        {
            if (d == null)
            {
                tileFive.SetValues(null, null, stale);
                tileSeven.SetValues(null, null, stale);
                rowOpus.Visible = false;
                rowSonnet.Visible = false;
                extraLabel.Text = "";
                footerLabel.Text = "Sem dados";
            }
            else
            {
                tileFive.SetValues(WUtil(d.FiveHour), WReset(d.FiveHour), stale);
                tileSeven.SetValues(WUtil(d.SevenDay), WReset(d.SevenDay), stale);
                // Janelas por modelo só existem nalguns planos — esconde as vazias
                rowOpus.Visible = WUtil(d.SevenDayOpus).HasValue;
                rowSonnet.Visible = WUtil(d.SevenDaySonnet).HasValue;
                rowOpus.SetValues(WUtil(d.SevenDayOpus), WReset(d.SevenDayOpus), stale);
                rowSonnet.SetValues(WUtil(d.SevenDaySonnet), WReset(d.SevenDaySonnet), stale);

                if (d.ExtraEnabled && d.ExtraUsed.HasValue && d.ExtraLimit.HasValue)
                    extraLabel.Text = "Uso extra: " + d.ExtraUsed.Value.ToString("0.##") +
                        " / " + d.ExtraLimit.Value.ToString("0.##") + " USD";
                else
                    extraLabel.Text = "";

                footerLabel.Text = "Atualizado às " + d.FetchedAt.ToString("HH:mm:ss");
            }
            noteLabel.Text = string.IsNullOrEmpty(note) ? "" : "⚠  " + note;
            Relayout();
            Invalidate();
        }

        static double? WUtil(UsageWindow w)
        {
            return w != null ? w.Utilization : null;
        }

        static DateTime? WReset(UsageWindow w)
        {
            return w != null ? w.ResetsAt : null;
        }

        void Relayout()
        {
            int y = 170; // após cabeçalho (52) + tiles (104) + respiro

            if (rowOpus.Visible) { rowOpus.Top = y; y += 36; }
            if (rowSonnet.Visible) { rowSonnet.Top = y; y += 36; }
            y += 4;

            extraLabel.Visible = extraLabel.Text.Length > 0;
            if (extraLabel.Visible) { extraLabel.Top = y; y += 22; }

            noteLabel.Visible = noteLabel.Text.Length > 0;
            if (noteLabel.Visible) { noteLabel.Top = y; y += noteLabel.Height + 8; }

            footerLabel.Top = y + 2;
            refreshLink.Top = y + 1;
            refreshLink.Left = PanelW - Pad - refreshLink.Width;
            y += 26;

            Height = y + 8;
            if (Visible) AnchorToTray();
        }

        public void ShowNearTray()
        {
            AnchorToTray();
            Show();
            Activate();
        }

        void AnchorToTray()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Hide();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // Cabeçalho: ponto da marca + título + plano
            using (SolidBrush dot = new SolidBrush(Theme.Accent))
                g.FillEllipse(dot, Pad, 25, 10, 10);
            using (Font title = new Font("Segoe UI", 12f, FontStyle.Bold))
            using (SolidBrush ink = new SolidBrush(Theme.InkPrimary))
                g.DrawString("Claude", title, ink, Pad + 17, 17);

            string plan = Api.SubscriptionType;
            if (!string.IsNullOrEmpty(plan))
            {
                string planText = plan.ToUpperInvariant();
                using (Font pf = new Font("Segoe UI", 7.5f, FontStyle.Bold))
                {
                    SizeF sz = g.MeasureString(planText, pf);
                    float pw = sz.Width + 14;
                    float ph = 19;
                    RectangleF pill = new RectangleF(PanelW - Pad - pw, 21, pw, ph);
                    using (GraphicsPath pp = Theme.RoundedRect(pill, ph / 2f))
                    using (Pen border = new Pen(Theme.CardBorder))
                    using (SolidBrush txt = new SolidBrush(Theme.InkSecondary))
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.Alignment = StringAlignment.Center;
                        sf.LineAlignment = StringAlignment.Center;
                        g.DrawPath(border, pp);
                        g.DrawString(planText, pf, txt, pill, sf);
                    }
                }
            }
        }
    }

    // Tile de estatística: rótulo, valor grande em tinta primária, hora de
    // reinício e medidor — a cor de estado vive no medidor, não no texto.
    class StatTile : Control
    {
        readonly string title;
        double? pct;
        DateTime? resetsAt;
        bool stale;

        static readonly Font TitleFont = new Font("Segoe UI", 9f);
        static readonly Font ValueFont = new Font("Segoe UI", 16.5f, FontStyle.Bold);
        static readonly Font ResetTimeFont = new Font("Segoe UI", 8.25f);

        public StatTile(string titleText)
        {
            title = titleText;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Theme.PanelBg;
        }

        public void SetValues(double? utilization, DateTime? resets, bool isStale)
        {
            pct = utilization;
            resetsAt = resets;
            stale = isStale;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.PanelBg);

            RectangleF rc = new RectangleF(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = Theme.RoundedRect(rc, 10))
            {
                using (SolidBrush bg = new SolidBrush(Theme.Card))
                    g.FillPath(bg, path);
                using (Pen border = new Pen(Theme.CardBorder))
                    g.DrawPath(border, path);
            }

            using (SolidBrush muted = new SolidBrush(Theme.InkMuted))
                g.DrawString(title, TitleFont, muted, 12, 11);

            bool hasData = pct.HasValue;
            Color status = hasData ? Theme.ForUtilization(pct.Value) : Theme.Neutral;
            if (stale) status = Theme.Neutral;

            string valueText = hasData
                ? ((int)Math.Round(pct.Value)).ToString(CultureInfo.InvariantCulture) + "%"
                : "—";
            using (SolidBrush ink = new SolidBrush(hasData ? Theme.InkPrimary : Theme.InkMuted))
                g.DrawString(valueText, ValueFont, ink, 9, 30);

            string resetText = resetsAt.HasValue ? "reinicia " + TrayContext.FmtReset(resetsAt) : " ";
            using (SolidBrush sec = new SolidBrush(Theme.InkSecondary))
                g.DrawString(resetText, ResetTimeFont, sec, 12, 63);

            Theme.DrawMeter(g, new RectangleF(12, Height - 19, Width - 24, 5),
                hasData ? pct.Value / 100.0 : 0, status, hasData);
        }
    }

    // Linha compacta: rótulo à esquerda, valor à direita, medidor fino por baixo.
    class MiniRow : Control
    {
        readonly string title;
        double? pct;
        DateTime? resetsAt;
        bool stale;

        static readonly Font LabelFont = new Font("Segoe UI", 9f);
        static readonly Font ValueFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        static readonly Font ResetTimeFont = new Font("Segoe UI", 8.25f);

        public MiniRow(string titleText)
        {
            title = titleText;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = Theme.PanelBg;
        }

        public void SetValues(double? utilization, DateTime? resets, bool isStale)
        {
            pct = utilization;
            resetsAt = resets;
            stale = isStale;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Theme.PanelBg);

            using (SolidBrush sec = new SolidBrush(Theme.InkSecondary))
                g.DrawString(title, LabelFont, sec, 0, 1);

            bool hasData = pct.HasValue;
            Color status = hasData ? Theme.ForUtilization(pct.Value) : Theme.Neutral;
            if (stale) status = Theme.Neutral;

            string valueText = hasData
                ? ((int)Math.Round(pct.Value)).ToString(CultureInfo.InvariantCulture) + "%"
                : "—";
            SizeF vs = g.MeasureString(valueText, ValueFont);
            using (SolidBrush ink = new SolidBrush(hasData ? Theme.InkPrimary : Theme.InkMuted))
                g.DrawString(valueText, ValueFont, ink, Width - vs.Width, 1);

            if (hasData && resetsAt.HasValue)
            {
                string resetText = TrayContext.FmtReset(resetsAt);
                SizeF rs = g.MeasureString(resetText, ResetTimeFont);
                using (SolidBrush muted = new SolidBrush(Theme.InkMuted))
                    g.DrawString(resetText, ResetTimeFont, muted, Width - vs.Width - rs.Width - 6, 2.5f);
            }

            Theme.DrawMeter(g, new RectangleF(0, Height - 8, Width, 3),
                hasData ? pct.Value / 100.0 : 0, status, hasData);
        }
    }
}
