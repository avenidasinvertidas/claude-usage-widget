// Painel do widget: três separadores (Consumo, Sessões, Tarefas), todo desenhado à
// mão em coordenadas lógicas (96 dpi) e escalado para o DPI do ecrã.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace ClaudeUsageWidget
{
    class DetailForm : Form
    {
        [DllImport("dwmapi.dll", PreserveSig = true)]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        const float W = 408;
        const float Pad = 18;
        const float TabsY = 58;
        const float ContentTop = 106;
        const float FooterH = 40;
        const float MaxViewport = 500;

        static readonly string[] TabNames = { "Consumo", "Sessões", "Tarefas" };

        // Cores adicionais
        static readonly Color Card2 = Theme.ColorFromHex("#33312E");
        static readonly Color Hover = Theme.ColorFromHex("#2F2D2A");
        static readonly Color CInput = Theme.ColorFromHex("#4C8DF6");
        static readonly Color COutput = Theme.Accent;
        static readonly Color CCacheW = Theme.ColorFromHex("#A57BF0");
        static readonly Color CCacheR = Theme.ColorFromHex("#5E5B55");

        class Hit
        {
            public RectangleF R;
            public string Key;
            public Action Act;
        }

        readonly Action onRefresh;
        float K = 1f;
        int tab;
        float scrollY;
        float contentH;
        float viewportH;
        string hoverKey;
        readonly List<Hit> hits = new List<Hit>();

        // dados
        UsageData usage;
        bool stale;
        string note;
        List<SessionInfo> sessions = new List<SessionInfo>();
        TokenSummary tokens;
        DateTime? sessionsAt;
        List<ProjectStatus> projects = new List<ProjectStatus>();
        DateTime? gitAt;
        bool gitRunning;
        string footerOverride;

        // estado de interação
        readonly HashSet<string> collapsed = new HashSet<string>();
        readonly HashSet<string> expanded = new HashSet<string>();
        string filter; // chave de estado, "atrasadas", ou null

        public DetailForm(Action onRefreshAction)
        {
            onRefresh = onRefreshAction;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Theme.PanelBg;
            KeyPreview = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            tab = Settings.Tab;
            using (Graphics g = CreateGraphics()) K = g.DpiX / 96f;
            Relayout();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int pref = 2; // DWMWCP_ROUND: cantos arredondados do Windows 11
                DwmSetWindowAttribute(Handle, 33, ref pref, 4);
                int dark = 1; // DWMWA_USE_IMMERSIVE_DARK_MODE (contorno escuro)
                DwmSetWindowAttribute(Handle, 20, ref dark, 4);
            }
            catch { }
        }

        public static void Snapshot(string dir)
        {
            Directory.CreateDirectory(dir);
            DateTime t0 = DateTime.Now;
            ApiResult ar = Api.Fetch();
            TokenSummary sum;
            List<SessionInfo> ss = SessionScanner.Scan(out sum);
            TimeSpan tScan = DateTime.Now - t0;
            List<ProjectStatus> ps = StatusStore.Load();
            DateTime t1 = DateTime.Now;
            foreach (ProjectStatus p in ps)
                if (!string.IsNullOrEmpty(p.Folder)) p.Git = GitScanner.Scan(p.Folder.Replace('/', '\\'));
            StatusStore.LinkGit(ps);
            Dictionary<string, string> repos = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProjectStatus p in ps)
                if (!string.IsNullOrEmpty(p.Folder) && !repos.ContainsKey(StatusStore.NormPath(p.Folder)))
                {
                    string r = GhScanner.RepoOf(StatusStore.NormPath(p.Folder));
                    if (r != null) repos[StatusStore.NormPath(p.Folder)] = r;
                }
            foreach (ProjectStatus p in ps) foreach (TaskItem t in p.Tasks) { string k = StatusStore.PrKey(t, repos); if (k != null && !t.Done) wanted.Add(k); }
            StatusStore.LinkPrs(ps, repos, GhScanner.Fetch(wanted, GhScanner.LoadReviewers()));
            File.WriteAllText(Path.Combine(dir, "tempos.txt"), "sessoes " + tScan.TotalSeconds + "s, git " + (DateTime.Now - t1).TotalSeconds + "s, sessoes=" + ss.Count);

            DetailForm f = new DetailForm(null);
            f.SetUsage(ar.Data, false, ar.Error);
            f.SetSessions(ss, sum);
            f.SetProjects(ps, DateTime.Now, false);
            if (ss.Count > 0) f.expanded.Add("s:" + ss[0].Id);
            f.filter = Environment.GetEnvironmentVariable("SNAP_FILTER");
            if (f.filter != null) goto done;
            foreach (ProjectStatus p in ps)
            {
                if (p.Git != null && p.Git.Count > 0) f.expanded.Add("g:" + p.FilePath);
                else f.collapsed.Add("p:" + p.FilePath);
            }
            foreach (ProjectStatus p in ps)
                foreach (TaskItem t in p.Tasks) if (t.Nota != null && !t.Done) { f.expanded.Add("t:" + t.Project + ":" + t.Id); goto done; }
            done:
            for (int i = 0; i < 3; i++)
            {
                f.tab = i; f.scrollY = 0;
                f.Relayout();
                // Para a imagem, mostra o conteúdo todo (sem viewport)
                f.viewportH = f.contentH;
                f.Size = new Size((int)Math.Ceiling(W * f.K), (int)Math.Ceiling((ContentTop + f.viewportH + FooterH) * f.K));
                using (Bitmap b = new Bitmap(f.Width, f.Height))
                {
                    f.DrawToBitmap(b, new Rectangle(0, 0, f.Width, f.Height));
                    b.Save(Path.Combine(dir, "tab" + i + ".png"), System.Drawing.Imaging.ImageFormat.Png);
                }
            }
        }

        // ------------------------------------------------------------ dados

        public void SetUsage(UsageData d, bool isStale, string statusNote)
        {
            usage = d; stale = isStale; note = statusNote; footerOverride = null;
            Changed();
        }

        public void SetSessions(List<SessionInfo> list, TokenSummary sum)
        {
            sessions = list ?? new List<SessionInfo>();
            tokens = sum;
            sessionsAt = DateTime.Now;
            Changed();
        }

        public void SetProjects(List<ProjectStatus> list, DateTime? gitTime, bool gitBusy)
        {
            projects = list ?? new List<ProjectStatus>();
            gitAt = gitTime;
            gitRunning = gitBusy;
            Changed();
        }

        public void ShowTab(int t)
        {
            SwitchTab(t);
        }

        void Changed()
        {
            if (!IsHandleCreated) { Relayout(); return; }
            Relayout();
            Invalidate();
        }

        // ------------------------------------------------------------ janela

        public void ShowNearTray()
        {
            Relayout();
            AnchorToTray();
            Show();
            Activate();
        }

        void AnchorToTray()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - (int)(12 * K), wa.Bottom - Height - (int)(12 * K));
        }

        void Relayout()
        {
            if (tab >= TabCount) tab = 0;
            using (Bitmap b = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(b))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                List<Hit> scratch = new List<Hit>();
                contentH = DrawContent(g, 0, scratch, false);
            }
            viewportH = tab == 0 ? contentH : Math.Min(contentH, MaxViewport);
            if (viewportH < 60) viewportH = 60;
            ClampScroll();
            int h = (int)Math.Ceiling((ContentTop + viewportH + FooterH) * K);
            int w = (int)Math.Ceiling(W * K);
            if (Width != w || Height != h)
            {
                Size = new Size(w, h);
                if (Visible) AnchorToTray();
            }
        }

        void ClampScroll()
        {
            float max = Math.Max(0, contentH - viewportH);
            if (scrollY > max) scrollY = max;
            if (scrollY < 0) scrollY = 0;
        }

        void SwitchTab(int t)
        {
            if (t >= TabCount) t = 0;
            if (t == tab) return;
            tab = t;
            scrollY = 0;
            Settings.Tab = t;
            Settings.Save();
            Relayout();
            Invalidate();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Hide();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            if (keyData == (Keys.Control | Keys.Tab) || keyData == Keys.Right) { SwitchTab((tab + 1) % TabCount); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.Tab) || keyData == Keys.Left) { SwitchTab((tab + TabCount - 1) % TabCount); return true; }
            if (keyData == Keys.F5) { DoRefresh(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ------------------------------------------------------------ rato

        Hit HitAt(Point p)
        {
            float x = p.X / K, y = p.Y / K;
            for (int i = hits.Count - 1; i >= 0; i--)
                if (hits[i].R.Contains(x, y)) return hits[i];
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Hit h = HitAt(e.Location);
            string k = h != null ? h.Key : null;
            Cursor = h != null ? Cursors.Hand : Cursors.Default;
            if (k != hoverKey) { hoverKey = k; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hoverKey != null) { hoverKey = null; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            Hit h = HitAt(e.Location);
            if (h != null && h.Act != null) h.Act();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (contentH <= viewportH) return;
            scrollY -= e.Delta / 120f * 56f;
            ClampScroll();
            Invalidate();
        }

        void Toggle(HashSet<string> set, string key)
        {
            if (!set.Remove(key)) set.Add(key);
            Relayout();
            Invalidate();
        }

        void DoRefresh()
        {
            footerOverride = "A atualizar…";
            Invalidate();
            if (onRefresh != null) onRefresh();
        }

        // ------------------------------------------------------------ pintura

        static readonly Dictionary<string, Font> FontCache = new Dictionary<string, Font>();

        static Font F(float px, bool bold)
        {
            string k = px + (bold ? "b" : "");
            Font f;
            if (!FontCache.TryGetValue(k, out f))
            {
                f = new Font(bold ? "Segoe UI Semibold" : "Segoe UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
                FontCache[k] = f;
            }
            return f;
        }

        static Font FB(float px)
        {
            string k = px + "B";
            Font f;
            if (!FontCache.TryGetValue(k, out f))
            {
                f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel);
                FontCache[k] = f;
            }
            return f;
        }

        static void Txt(Graphics g, string s, Font f, Color c, float x, float y)
        {
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, x, y);
        }

        static void TextR(Graphics g, string s, Font f, Color c, float right, float y)
        {
            SizeF sz = g.MeasureString(s, f);
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, right - sz.Width, y);
        }

        static void TextBox(Graphics g, string s, Font f, Color c, RectangleF r)
        {
            using (StringFormat sf = new StringFormat(StringFormatFlags.NoWrap))
            using (SolidBrush b = new SolidBrush(c))
            {
                sf.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(s, f, b, r, sf);
            }
        }

        static float Wrap(Graphics g, string s, Font f, Color c, float x, float y, float w)
        {
            SizeF sz = g.MeasureString(s, f, (int)w);
            using (SolidBrush b = new SolidBrush(c)) g.DrawString(s, f, b, new RectangleF(x, y, w, sz.Height + 2));
            return sz.Height;
        }

        static void Fill(Graphics g, RectangleF r, float radius, Color c)
        {
            using (GraphicsPath p = Theme.RoundedRect(r, radius))
            using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
        }

        static void Stroke(Graphics g, RectangleF r, float radius, Color c)
        {
            using (GraphicsPath p = Theme.RoundedRect(r, radius))
            using (Pen pen = new Pen(c)) g.DrawPath(pen, p);
        }

        static void CardBg(Graphics g, RectangleF r, bool hover)
        {
            Fill(g, r, 10, hover ? Hover : Theme.Card);
            Stroke(g, r, 10, Theme.CardBorder);
        }

        // Pílula com texto; devolve a largura
        static float Pill(Graphics g, string s, Font f, float x, float y, float h, Color fill, Color ink)
        {
            SizeF sz = g.MeasureString(s, f);
            float w = sz.Width + 12;
            RectangleF r = new RectangleF(x, y, w, h);
            Fill(g, r, h / 2f, fill);
            using (StringFormat sf = new StringFormat())
            using (SolidBrush b = new SolidBrush(ink))
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(s, f, b, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height), sf);
            }
            return w;
        }

        static float PillWidth(Graphics g, string s, Font f) { return g.MeasureString(s, f).Width + 12; }

        // Logótipo: asterisco de 8 raios na cor da marca
        static void DrawSpark(Graphics g, float cx, float cy, float r, Color c)
        {
            using (Pen p = new Pen(c, r * 0.36f))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
                for (int i = 0; i < 4; i++)
                {
                    double a = Math.PI / 4 * i;
                    float dx = (float)(Math.Cos(a) * r), dy = (float)(Math.Sin(a) * r);
                    g.DrawLine(p, cx - dx, cy - dy, cx + dx, cy + dy);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Theme.PanelBg);
            g.ScaleTransform(K, K);
            hits.Clear();

            DrawHeader(g);
            DrawTabs(g);

            // Conteúdo com recorte e deslocamento
            GraphicsState gs = g.Save();
            g.SetClip(new RectangleF(0, ContentTop - 4, W, viewportH + 4));
            g.TranslateTransform(0, ContentTop - scrollY);
            List<Hit> contentHits = new List<Hit>();
            DrawContent(g, 0, contentHits, true);
            g.Restore(gs);
            foreach (Hit h in contentHits)
            {
                RectangleF r = h.R;
                r.Offset(0, ContentTop - scrollY);
                RectangleF vis = RectangleF.Intersect(r, new RectangleF(0, ContentTop, W, viewportH));
                if (vis.Height > 0) { h.R = vis; hits.Add(h); }
            }

            // Desvanecimento nas margens quando há scroll
            if (contentH > viewportH)
            {
                if (scrollY > 0) Fade(g, ContentTop - 2, 14, true);
                if (scrollY < contentH - viewportH) Fade(g, ContentTop + viewportH - 14, 14, false);
                float track = viewportH - 8;
                float thumb = Math.Max(28, track * viewportH / contentH);
                float ty = ContentTop + 4 + (track - thumb) * (scrollY / (contentH - viewportH));
                Fill(g, new RectangleF(W - 6, ty, 3, thumb), 1.5f, Color.FromArgb(70, 255, 255, 255));
            }

            DrawFooter(g);
        }

        static void Fade(Graphics g, float y, float h, bool top)
        {
            RectangleF r = new RectangleF(0, y, W, h);
            Color a = Color.FromArgb(top ? 255 : 0, Theme.PanelBg);
            Color b = Color.FromArgb(top ? 0 : 255, Theme.PanelBg);
            using (LinearGradientBrush br = new LinearGradientBrush(new RectangleF(0, y - 1, W, h + 2), a, b, 90f))
                g.FillRectangle(br, r);
        }

        void DrawHeader(Graphics g)
        {
            DrawSpark(g, Pad + 8, 29, 8, Theme.Accent);
            Txt(g, "Claude", FB(18), Theme.InkPrimary, Pad + 22, 15);

            string sub = "v" + AppInfo.Version;
            Txt(g, sub, F(11, false), Theme.InkMuted, Pad + 88, 22);

            string plan = Api.SubscriptionType;
            if (!string.IsNullOrEmpty(plan))
            {
                string planText = plan.ToUpperInvariant();
                Font pf = F(10, true);
                float pw = PillWidth(g, planText, pf) + 4;
                RectangleF pill = new RectangleF(W - Pad - pw, 19, pw, 20);
                Fill(g, pill, 10, Color.FromArgb(40, Theme.Accent));
                using (StringFormat sf = new StringFormat())
                using (SolidBrush txt = new SolidBrush(Theme.Lighten(Theme.Accent, 0.25)))
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(planText, pf, txt, new RectangleF(pill.X, pill.Y + 0.5f, pill.Width, pill.Height), sf);
                }
            }
        }

        static bool HasStatus { get { return Directory.Exists(StatusStore.Dir); } }
        static int TabCount { get { return HasStatus ? 3 : 2; } }

        void DrawTabs(Graphics g)
        {
            RectangleF bar = new RectangleF(Pad, TabsY, W - Pad * 2, 34);
            Fill(g, bar, 10, Theme.Card);
            int n = TabCount;
            float segW = (bar.Width - 6) / n;
            for (int i = 0; i < n; i++)
            {
                RectangleF seg = new RectangleF(bar.X + 3 + segW * i, bar.Y + 3, segW, bar.Height - 6);
                string key = "tab" + i;
                bool sel = i == tab;
                if (sel) { Fill(g, seg, 8, Card2); Stroke(g, seg, 8, Color.FromArgb(22, 255, 255, 255)); }
                else if (hoverKey == key) Fill(g, seg, 8, Hover);

                Font f = sel ? F(12.5f, true) : F(12.5f, false);
                Color ink = sel ? Theme.InkPrimary : Theme.InkSecondary;
                string label = TabNames[i];
                SizeF sz = g.MeasureString(label, f);

                // Indicadores: sessão ativa / tarefas urgentes
                string badge = null; Color badgeC = Theme.Critical;
                if (i == 1 && sessions.Exists(delegate (SessionInfo s) { return s.Active; })) { badge = ""; badgeC = Theme.Good; }
                if (i == 2)
                {
                    int urgent = 0;
                    foreach (ProjectStatus p in projects) foreach (TaskItem t in p.Tasks) if (t.Urgent) urgent++;
                    if (urgent > 0) badge = urgent.ToString(CultureInfo.InvariantCulture);
                }

                float extra = badge == null ? 0 : (badge.Length == 0 ? 12 : PillWidth(g, badge, F(10, true)) + 5);
                float tx = seg.X + (seg.Width - sz.Width - extra) / 2f;
                Txt(g, label, f, ink, tx, seg.Y + (seg.Height - sz.Height) / 2f);
                if (badge != null)
                {
                    float bx = tx + sz.Width + 3;
                    if (badge.Length == 0)
                        using (SolidBrush b = new SolidBrush(badgeC)) g.FillEllipse(b, bx + 1, seg.Y + seg.Height / 2f - 3.5f, 7, 7);
                    else
                        Pill(g, badge, F(10, true), bx, seg.Y + seg.Height / 2f - 8, 16, badgeC, Color.White);
                }
                int idx = i;
                hits.Add(new Hit { R = seg, Key = key, Act = delegate { SwitchTab(idx); } });
            }
        }

        void DrawFooter(Graphics g)
        {
            float y = ContentTop + viewportH + 12;
            using (Pen sep = new Pen(Color.FromArgb(18, 255, 255, 255)))
                g.DrawLine(sep, Pad, y - 4, W - Pad, y - 4);

            string left;
            if (footerOverride != null) left = footerOverride;
            else if (tab == 0) left = usage != null ? "Atualizado às " + usage.FetchedAt.ToString("HH:mm") : "Sem dados";
            else if (tab == 1) left = sessionsAt.HasValue ? "Últimos 7 dias · lido às " + sessionsAt.Value.ToString("HH:mm") : "A ler transcrições…";
            else
            {
                left = gitRunning ? "A verificar o git…" : (gitAt.HasValue ? "Git verificado às " + gitAt.Value.ToString("HH:mm") : "Git por verificar");
                int hid = StatusStore.HiddenCount;
                if (hid > 0) left += " · " + hid + (hid == 1 ? " projeto escondido" : " projetos escondidos");
            }
            Txt(g, left, F(11.5f, false), Theme.InkMuted, Pad, y + 4);

            float right = W - Pad;
            right = FooterLink(g, "Atualizar", "f-refresh", right, y, DoRefresh);
            if (tab == 2)
            {
                right -= 14;
                FooterLink(g, "Abrir pasta", "f-open", right, y, delegate { OpenFolder(StatusStore.Dir); });
            }
        }

        float FooterLink(Graphics g, string s, string key, float right, float y, Action act)
        {
            Font f = F(11.5f, true);
            SizeF sz = g.MeasureString(s, f);
            RectangleF r = new RectangleF(right - sz.Width, y + 3, sz.Width, sz.Height);
            Color c = hoverKey == key ? Theme.Lighten(Theme.Accent, 0.3) : Theme.Accent;
            Txt(g, s, f, c, r.X, r.Y);
            hits.Add(new Hit { R = r, Key = key, Act = act });
            return r.X;
        }

        // Desenha o conteúdo do separador atual e devolve a altura usada
        float DrawContent(Graphics g, float y, List<Hit> h, bool paint)
        {
            if (tab == 0) return DrawUsage(g, y, h);
            if (tab == 1) return DrawSessions(g, y, h);
            return DrawTasks(g, y, h);
        }

        // ============================================================ Consumo

        float DrawUsage(Graphics g, float y, List<Hit> h)
        {
            float tileW = (W - Pad * 2 - 10) / 2f;
            DrawGaugeTile(g, new RectangleF(Pad, y, tileW, 112), "Sessão de 5 h", usage != null ? usage.FiveHour : null);
            DrawGaugeTile(g, new RectangleF(Pad + tileW + 10, y, tileW, 112), "Semana", usage != null ? usage.SevenDay : null);
            y += 124;

            if (usage != null)
            {
                y = DrawMini(g, y, "Semana — Opus", usage.SevenDayOpus);
                y = DrawMini(g, y, "Semana — Sonnet", usage.SevenDaySonnet);
                if (usage.ExtraEnabled && usage.ExtraUsed.HasValue && usage.ExtraLimit.HasValue)
                {
                    Txt(g, "Uso extra: " + usage.ExtraUsed.Value.ToString("0.##", Fmt.PT) + " / " +
                        usage.ExtraLimit.Value.ToString("0.##", Fmt.PT) + " USD", F(12, false), Theme.InkSecondary, Pad, y);
                    y += 24;
                }
            }

            // Cartão de tokens com histórico de 7 dias
            RectangleF card = new RectangleF(Pad, y, W - Pad * 2, 128);
            bool hov = hoverKey == "tok-card";
            CardBg(g, card, hov);
            Txt(g, "Tokens hoje", F(12, false), Theme.InkMuted, card.X + 14, card.Y + 11);
            string big = tokens != null ? Fmt.Tokens(tokens.Today) : "—";
            Txt(g, big, FB(24), Theme.InkPrimary, card.X + 11, card.Y + 27);
            if (tokens != null)
            {
                Txt(g, tokens.SessionsToday + (tokens.SessionsToday == 1 ? " sessão" : " sessões") +
                    " · 7 dias " + Fmt.Tokens(tokens.Week), F(11.5f, false), Theme.InkSecondary, card.X + 14, card.Y + 64);
                Txt(g, "+ " + Fmt.Tokens(tokens.TodayCacheRead) + " de cache lida", F(11.5f, false), Theme.InkMuted, card.X + 14, card.Y + 84);
            }
            else
            {
                Txt(g, "A ler as transcrições…", F(11.5f, false), Theme.InkMuted, card.X + 14, card.Y + 64);
            }
            DrawBars(g, new RectangleF(card.Right - 162, card.Y + 16, 148, 98));
            h.Add(new Hit { R = card, Key = "tok-card", Act = delegate { SwitchTab(1); } });
            y += card.Height + 12;

            if (!string.IsNullOrEmpty(note))
            {
                float nh = Wrap(g, "⚠  " + note, F(12, false), Theme.Serious, Pad, y, W - Pad * 2);
                y += nh + 8;
            }
            return y + 4;
        }

        void DrawGaugeTile(Graphics g, RectangleF r, string title, UsageWindow w)
        {
            CardBg(g, r, false);
            Txt(g, title, F(12, false), Theme.InkMuted, r.X + 14, r.Y + 11);

            double? pct = w != null ? w.Utilization : null;
            bool has = pct.HasValue;
            Color status = has ? Theme.ForUtilization(pct.Value) : Theme.Neutral;
            if (stale) status = Theme.Neutral;

            // Anel
            float d = 58, cx = r.X + 14, cy = r.Y + 36;
            RectangleF ring = new RectangleF(cx + 3, cy + 3, d - 6, d - 6);
            using (Pen track = new Pen(Color.FromArgb(48, status), 6f)) g.DrawEllipse(track, ring);
            if (has && pct.Value > 0)
            {
                float sweep = (float)(Math.Min(100.0, pct.Value) * 3.6);
                if (sweep < 8) sweep = 8;
                using (Pen arc = new Pen(status, 6f))
                {
                    arc.StartCap = LineCap.Round; arc.EndCap = LineCap.Round;
                    g.DrawArc(arc, ring, -90f, sweep);
                }
            }
            string val = has ? ((int)Math.Round(pct.Value)).ToString(CultureInfo.InvariantCulture) : "—";
            Font vf = FB(val.Length > 2 ? 13 : 16);
            Font pf = F(10, true);
            SizeF vs = g.MeasureString(val, vf);
            SizeF ps = has ? g.MeasureString("%", pf) : SizeF.Empty;
            float totalW = vs.Width + ps.Width - (has ? 6 : 0);
            float vx = cx + (d - totalW) / 2f, vy = cy + (d - vs.Height) / 2f + 0.5f;
            Txt(g, val, vf, has ? Theme.InkPrimary : Theme.InkMuted, vx, vy);
            if (has) Txt(g, "%", pf, Theme.InkSecondary, vx + vs.Width - 6, vy + vs.Height - ps.Height - 2);

            float tx = cx + d + 12;
            if (w != null && w.ResetsAt.HasValue)
            {
                Txt(g, "reinicia", F(11.5f, false), Theme.InkMuted, tx, cy + 12);
                Txt(g, TrayContext.FmtReset(w.ResetsAt), F(14, true), Theme.InkPrimary, tx, cy + 27);
            }
            else Txt(g, has ? "" : "sem dados", F(11.5f, false), Theme.InkMuted, tx, cy + 20);
        }

        float DrawMini(Graphics g, float y, string title, UsageWindow w)
        {
            if (w == null || !w.Utilization.HasValue) return y;
            double pct = w.Utilization.Value;
            Color status = stale ? Theme.Neutral : Theme.ForUtilization(pct);
            Txt(g, title, F(12, false), Theme.InkSecondary, Pad + 2, y);
            string v = ((int)Math.Round(pct)).ToString(CultureInfo.InvariantCulture) + "%";
            TextR(g, v, F(12, true), Theme.InkPrimary, W - Pad - 2, y);
            if (w.ResetsAt.HasValue)
            {
                float vw = g.MeasureString(v, F(12, true)).Width;
                TextR(g, TrayContext.FmtReset(w.ResetsAt), F(11, false), Theme.InkMuted, W - Pad - 8 - vw, y + 1);
            }
            Theme.DrawMeter(g, new RectangleF(Pad + 2, y + 21, W - Pad * 2 - 4, 4), pct / 100.0, status, true);
            return y + 34;
        }

        void DrawBars(Graphics g, RectangleF r)
        {
            long max = 1;
            if (tokens != null) foreach (long v in tokens.Days) if (v > max) max = v;
            string[] dn = { "D", "S", "T", "Q", "Q", "S", "S" };
            float gap = 6;
            float bw = (r.Width - gap * 6) / 7f;
            float chartH = r.Height - 18;
            for (int i = 0; i < 7; i++)
            {
                long v = tokens != null ? tokens.Days[i] : 0;
                float bh = v > 0 ? Math.Max(3, chartH * v / (float)max) : 2;
                float x = r.X + i * (bw + gap);
                bool today = i == 6;
                Fill(g, new RectangleF(x, r.Y, bw, chartH), 3, Color.FromArgb(14, 255, 255, 255));
                Fill(g, new RectangleF(x, r.Y + chartH - bh, bw, bh), 3, today ? Theme.Accent : Theme.ColorFromHex("#6B6862"));
                DateTime day = DateTime.Now.Date.AddDays(i - 6);
                using (StringFormat sf = new StringFormat())
                using (SolidBrush b = new SolidBrush(today ? Theme.InkPrimary : Theme.InkMuted))
                {
                    sf.Alignment = StringAlignment.Center;
                    g.DrawString(dn[(int)day.DayOfWeek], F(10.5f, today), b, new RectangleF(x - 4, r.Y + chartH + 3, bw + 8, 14), sf);
                }
            }
        }

        // ============================================================ Sessões

        float DrawSessions(Graphics g, float y, List<Hit> h)
        {
            if (tokens != null)
            {
                Txt(g, "Hoje", F(12, false), Theme.InkMuted, Pad, y);
                Txt(g, Fmt.Tokens(tokens.Today), F(12.5f, true), Theme.InkPrimary, Pad + 34, y - 0.5f);
                TextR(g, "7 dias  " + Fmt.Tokens(tokens.Week), F(12, false), Theme.InkMuted, W - Pad, y);
                y += 20;
                Txt(g, "Sem a cache lida (contexto relido) · totais da sessão inteira",
                    F(11, false), Theme.InkMuted, Pad, y);
                y += 22;
            }

            // Legenda das cores
            float lx = Pad;
            lx = Legend(g, lx, y, CInput, "entrada");
            lx = Legend(g, lx, y, COutput, "saída");
            Legend(g, lx, y, CCacheW, "cache escrita");
            y += 22;

            if (sessions.Count == 0)
            {
                Txt(g, sessionsAt.HasValue ? "Sem sessões nos últimos 7 dias." : "A ler transcrições…",
                    F(12.5f, false), Theme.InkMuted, Pad, y + 6);
                return y + 40;
            }

            int shown = 0;
            foreach (SessionInfo s in sessions)
            {
                if (shown++ >= 30) break;
                string key = "s:" + s.Id;
                bool open = expanded.Contains(key);
                float rh = open ? 108 : 64;
                RectangleF r = new RectangleF(Pad, y, W - Pad * 2, rh);
                CardBg(g, r, hoverKey == key);

                float x0 = r.X + 14;
                if (s.Active)
                {
                    using (SolidBrush b = new SolidBrush(Theme.Good)) g.FillEllipse(b, x0, r.Y + 15, 7, 7);
                    x0 += 13;
                }
                string tot = Fmt.Tokens(s.Main);
                float totW = g.MeasureString(tot, F(13.5f, true)).Width;
                TextBox(g, s.Title, F(13, true), Theme.InkPrimary, new RectangleF(x0, r.Y + 9, r.Right - 20 - totW - x0, 20));
                TextR(g, tot, F(13.5f, true), Theme.InkPrimary, r.Right - 12, r.Y + 8);

                string meta = s.Project + "  ·  " + Fmt.Ago(s.LastActivity);
                string model = Fmt.Model(s.Model);
                if (model.Length > 0) meta += "  ·  " + model;
                string ctx = s.Context > 0 ? "contexto " + Fmt.Tokens(s.Context) : "";
                float ctxW = ctx.Length > 0 ? g.MeasureString(ctx, F(11.5f, false)).Width : 0;
                TextBox(g, meta, F(11.5f, false), Theme.InkMuted, new RectangleF(r.X + 14, r.Y + 30, r.Width - 34 - ctxW, 18));
                if (ctx.Length > 0) TextR(g, ctx, F(11.5f, false), Theme.InkMuted, r.Right - 12, r.Y + 30);

                // Barra de composição dos tokens
                RectangleF bar = new RectangleF(r.X + 14, r.Y + 51, r.Width - 28, 4);
                Fill(g, bar, 2, Color.FromArgb(20, 255, 255, 255));
                long[] parts = { s.Input, s.Output, s.CacheWrite };
                Color[] cols = { CInput, COutput, CCacheW };
                float bx = bar.X;
                GraphicsState st = g.Save();
                using (GraphicsPath clip = Theme.RoundedRect(bar, 2)) g.SetClip(clip, CombineMode.Intersect);
                for (int i = 0; i < 3; i++)
                {
                    if (s.Main == 0 || parts[i] == 0) continue;
                    float pw = Math.Max(2f, bar.Width * parts[i] / (float)s.Main);
                    using (SolidBrush b = new SolidBrush(cols[i])) g.FillRectangle(b, bx, bar.Y, pw, bar.Height);
                    bx += pw;
                }
                g.Restore(st);

                if (open)
                {
                    float ty = r.Y + 64;
                    Txt(g, "entrada " + Fmt.Tokens(s.Input) + "   ·   saída " + Fmt.Tokens(s.Output),
                        F(11.5f, false), Theme.InkSecondary, r.X + 14, ty);
                    Txt(g, "cache escrita " + Fmt.Tokens(s.CacheWrite) + "   ·   cache lida " + Fmt.Tokens(s.CacheRead),
                        F(11.5f, false), Theme.InkSecondary, r.X + 14, ty + 18);
                    if (s.AgentTokens > 0)
                        TextR(g, "agentes " + Fmt.Tokens(s.AgentTokens), F(11.5f, false), Theme.InkMuted, r.Right - 12, ty);
                }

                string kk = key;
                h.Add(new Hit { R = r, Key = key, Act = delegate { Toggle(expanded, kk); } });
                y += rh + 8;
            }
            return y;
        }

        float Legend(Graphics g, float x, float y, Color c, string label)
        {
            Fill(g, new RectangleF(x, y + 4, 9, 9), 2.5f, c);
            Txt(g, label, F(11, false), Theme.InkMuted, x + 12, y);
            return x + 12 + g.MeasureString(label, F(11, false)).Width + 10;
        }

        // ============================================================ Tarefas

        float DrawTasks(Graphics g, float y, List<Hit> h)
        {
            if (projects.Count == 0)
            {
                float hh = Wrap(g, "Ainda não há pontos de situação.\n\nOs chats do Claude Code escrevem-nos em\n" +
                    StatusStore.Dir + "\n(um ficheiro .json por projeto).", F(12.5f, false), Theme.InkMuted, Pad, y + 4, W - Pad * 2);
                return y + hh + 16;
            }

            // Contagens globais para os filtros
            Dictionary<string, int> counts = new Dictionary<string, int>();
            int overdue = 0, stale = 0, news = 0;
            foreach (ProjectStatus p in projects)
                foreach (TaskItem t in p.Tasks)
                {
                    if (t.ReviewNews || t.MergedNews) news++;
                    if (t.Overdue) overdue++;
                    if (t.Stale) stale++;
                    if (t.Done) continue;
                    int c; counts.TryGetValue(t.State, out c); counts[t.State] = c + 1;
                }

            // Linha de filtros (quebra automaticamente)
            float cx = Pad, cy = y;
            List<KeyValuePair<string, string>> chips = new List<KeyValuePair<string, string>>();
            List<Color> chipColors = new List<Color>();
            if (news > 0) { chips.Add(new KeyValuePair<string, string>("respostas", news + (news == 1 ? " resposta no PR" : " respostas nos PRs"))); chipColors.Add(ReviewColor); }
            if (overdue > 0) { chips.Add(new KeyValuePair<string, string>("atrasadas", overdue + " atrasada" + (overdue == 1 ? "" : "s"))); chipColors.Add(Theme.Critical); }
            if (stale > 0) { chips.Add(new KeyValuePair<string, string>("paradas", stale + " parada" + (stale == 1 ? "" : "s"))); chipColors.Add(StaleColor); }
            foreach (TaskState s in TaskState.All)
            {
                int c;
                if (s.Key == "feito" || !counts.TryGetValue(s.Key, out c) || c == 0) continue;
                chips.Add(new KeyValuePair<string, string>(s.Key, c + "  " + s.Label));
                chipColors.Add(s.Color);
            }
            for (int i = 0; i < chips.Count; i++)
            {
                string label = chips[i].Value;
                Font f = F(11.5f, true);
                float w = PillWidth(g, label, f) + 12;
                if (cx + w > W - Pad) { cx = Pad; cy += 30; }
                RectangleF r = new RectangleF(cx, cy, w, 24);
                string k = "chip:" + chips[i].Key;
                bool sel = filter == chips[i].Key;
                Color col = chipColors[i];
                Fill(g, r, 12, sel ? Color.FromArgb(70, col) : (hoverKey == k ? Hover : Theme.Card));
                Stroke(g, r, 12, sel ? col : Color.FromArgb(40, col));
                using (SolidBrush b = new SolidBrush(col)) g.FillEllipse(b, r.X + 10, r.Y + 9, 7, 7);
                Txt(g, label, f, sel ? Theme.InkPrimary : Theme.InkSecondary, r.X + 21, r.Y + 4);
                string fk = chips[i].Key;
                h.Add(new Hit { R = r, Key = k, Act = delegate { filter = filter == fk ? null : fk; scrollY = 0; Relayout(); Invalidate(); } });
                cx += w + 6;
            }
            y = cy + 36;

            // Projetos: primeiro os que têm atrasos, depois os com mais tarefas abertas
            List<ProjectStatus> ordered = new List<ProjectStatus>(projects);
            ordered.Sort(delegate (ProjectStatus a, ProjectStatus b)
            {
                int c = b.OverdueCount.CompareTo(a.OverdueCount);
                if (c != 0) return c;
                c = b.OpenCount.CompareTo(a.OpenCount);
                return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            foreach (ProjectStatus p in ordered)
            {
                List<TaskItem> visible = new List<TaskItem>();
                int done = 0;
                foreach (TaskItem t in p.Tasks)
                {
                    if (t.Done) { done++; continue; }
                    if (filter == "atrasadas" && !t.Overdue) continue;
                    if (filter == "paradas" && !t.Stale) continue;
                    if (filter == "respostas" && !(t.ReviewNews || t.MergedNews)) continue;
                    if (filter != null && filter != "atrasadas" && filter != "paradas" && filter != "respostas" && t.State != filter) continue;
                    visible.Add(t);
                }
                visible.Sort(CompareTasks);
                if (filter != null && visible.Count == 0) continue;

                y = DrawProject(g, y, h, p, visible, done);
            }
            return y;
        }

        static int CompareTasks(TaskItem a, TaskItem b)
        {
            bool na = a.ReviewNews || a.MergedNews, nb = b.ReviewNews || b.MergedNews;
            if (na != nb) return na ? -1 : 1;
            int? da = a.DaysLeft, db = b.DaysLeft;
            if (da.HasValue && db.HasValue && da.Value != db.Value) return da.Value.CompareTo(db.Value);
            if (da.HasValue != db.HasValue) return da.HasValue ? -1 : 1;
            int c = a.StateInfo.Order.CompareTo(b.StateInfo.Order);
            return c != 0 ? c : string.Compare(a.Id, b.Id, StringComparison.Ordinal);
        }

        float DrawProject(Graphics g, float y, List<Hit> h, ProjectStatus p, List<TaskItem> tasks, int done)
        {
            string pk = "p:" + p.FilePath;
            bool isCollapsed = collapsed.Contains(pk);

            // Cabeçalho do projeto
            RectangleF hr = new RectangleF(Pad - 6, y, W - Pad * 2 + 12, 30);
            if (hoverKey == pk) Fill(g, hr, 8, Hover);
            DrawChevron(g, Pad + 3, y + 15, !isCollapsed);
            Txt(g, p.Name, FB(14), Theme.InkPrimary, Pad + 14, y + 5);

            // Mini-barra com a distribuição por estado + nº de abertas
            int open = p.OpenCount;
            string cnt = open + (open == 1 ? " aberta" : " abertas");
            float cntW = g.MeasureString(cnt, F(11.5f, false)).Width;
            TextR(g, cnt, F(11.5f, false), Theme.InkMuted, W - Pad, y + 7);
            if (open > 0)
            {
                RectangleF mb = new RectangleF(W - Pad - cntW - 70, y + 13, 62, 5);
                GraphicsState st = g.Save();
                using (GraphicsPath clip = Theme.RoundedRect(mb, 2.5f)) g.SetClip(clip, CombineMode.Intersect);
                float bx = mb.X;
                foreach (TaskState s in TaskState.All)
                {
                    if (s.Key == "feito") continue;
                    int n = 0;
                    foreach (TaskItem t in p.Tasks) if (t.State == s.Key) n++;
                    if (n == 0) continue;
                    float w = mb.Width * n / open;
                    using (SolidBrush b = new SolidBrush(s.Color)) g.FillRectangle(b, bx, mb.Y, w + 0.5f, mb.Height);
                    bx += w;
                }
                g.Restore(st);
            }
            h.Add(new Hit { R = hr, Key = pk, Act = delegate { Toggle(collapsed, pk); } });
            y += 34;
            if (isCollapsed) return y + 4;

            if (p.Error != null)
            {
                y += Wrap(g, "⚠  " + p.Error, F(11.5f, false), Theme.Serious, Pad + 14, y, W - Pad * 2 - 14) + 6;
            }

            // Git: worktrees com trabalho por commitar/enviar
            if (p.Git != null && p.Git.Count > 0 && filter == null)
            {
                string gk = "g:" + p.FilePath;
                bool gOpen = expanded.Contains(gk);
                int ahead = 0, dirty = 0;
                foreach (WorktreeIssue w in p.Git) { ahead += w.Ahead; if (w.Dirty > 0) dirty++; }
                List<string> parts = new List<string>();
                if (dirty > 0) parts.Add(dirty + (dirty == 1 ? " pasta com alterações" : " pastas com alterações"));
                if (ahead > 0) parts.Add(ahead + " commits por enviar");
                RectangleF gr = new RectangleF(Pad, y, W - Pad * 2, 28);
                Fill(g, gr, 8, hoverKey == gk ? Color.FromArgb(40, Theme.Serious) : Color.FromArgb(24, Theme.Serious));
                DrawBranchIcon(g, gr.X + 10, gr.Y + 7, Theme.Serious);
                TextBox(g, string.Join("  ·  ", parts.ToArray()), F(11.5f, true), Theme.Lighten(Theme.Serious, 0.2),
                    new RectangleF(gr.X + 28, gr.Y + 6, gr.Width - 52, 18));
                DrawChevron(g, gr.Right - 14, gr.Y + 14, gOpen);
                h.Add(new Hit { R = gr, Key = gk, Act = delegate { Toggle(expanded, gk); } });
                y += 32;
                if (gOpen)
                {
                    foreach (WorktreeIssue w in p.Git)
                    {
                        string wk = "w:" + w.Path;
                        RectangleF wr = new RectangleF(Pad + 4, y - 1, W - Pad * 2 - 4, 19);
                        bool wh = hoverKey == wk;
                        if (wh) Fill(g, wr, 5, Hover);
                        TextBox(g, w.Name, F(11.5f, true), wh ? Theme.InkPrimary : Theme.InkSecondary, new RectangleF(Pad + 12, y, 150, 17));
                        TextBox(g, w.Describe(), F(11.5f, false), Theme.InkMuted, new RectangleF(Pad + 166, y, W - Pad * 2 - 166 - (wh ? 80 : 0), 17));
                        if (wh) TextR(g, "VS Code ↗", F(11, true), Theme.Lighten(Theme.Accent, 0.3), W - Pad - 6, y);
                        string wp = w.Path;
                        h.Add(new Hit { R = wr, Key = wk, Act = delegate { OpenInCode(wp); } });
                        y += 19;
                    }
                    y += 6;
                }
            }

            if (tasks.Count == 0 && filter == null)
            {
                Txt(g, done > 0 ? "Tudo feito." : "Sem tarefas.", F(12, false), Theme.InkMuted, Pad + 14, y);
                y += 24;
            }

            foreach (TaskItem t in tasks) y = DrawTask(g, y, h, t);

            if (done > 0 && filter == null)
            {
                Txt(g, "+ " + done + (done == 1 ? " feita" : " feitas") + " no último mês", F(11, false), Theme.InkMuted, Pad + 14, y);
                y += 20;
            }
            return y + 10;
        }

        static readonly Color StaleColor = Theme.ColorFromHex("#B8A27A");
        static readonly Color ReviewColor = Theme.ColorFromHex("#2BB3A3");

        float DrawTask(Graphics g, float y, List<Hit> h, TaskItem t)
        {
            string key = "t:" + t.Project + ":" + t.Id;
            bool open = expanded.Contains(key);
            TaskState s = t.StateInfo;

            // Crachá à direita: prazo; se não houver prazo, "parada há N d"
            Color dueC;
            string due = Fmt.DueText(t, out dueC);
            bool stalePill = false;
            if (due == null && t.Stale) { due = "parada " + t.StaleDays.Value + " d"; dueC = StaleColor; stalePill = true; }
            Font dueF = F(11, true);
            float dueW = due != null ? PillWidth(g, due, dueF) : 0;

            float textW = W - Pad * 2 - 30 - (due != null ? dueW + 8 : 0);
            float nh = 0;
            List<string> details = new List<string>();
            string openPath = open ? t.OpenPath : null;
            if (open)
            {
                if (!string.IsNullOrEmpty(t.Nota)) details.Add(t.Nota);
                List<string> meta = new List<string>();
                if (t.PrazoInicio.HasValue) meta.Add("começar até " + t.PrazoInicio.Value.ToString("d MMM", Fmt.PT));
                if (t.PrazoFim.HasValue) meta.Add("concluir até " + t.PrazoFim.Value.ToString("d MMM", Fmt.PT));
                if (meta.Count > 0) details.Add(string.Join("  ·  ", meta.ToArray()));
                if (!string.IsNullOrEmpty(t.Ramo)) details.Add("ramo  " + t.Ramo);
                if (t.Git != null) details.Add("git  " + t.Git.Describe() + "  (" + t.Git.Name + ")");
                if (t.PrInfo != null) details.Add("PR #" + t.Pr + "  ·  " + (t.PrInfo.State ?? "?").ToLowerInvariant() +
                    (t.PrInfo.LastReviewAt.HasValue ? "  ·  última revisão " + t.PrInfo.LastReviewAt.Value.ToString("d/MM HH:mm") : ""));
                string upd = t.Updated.HasValue ? "atualizado " + t.Updated.Value.ToString("d MMM", Fmt.PT) : "sem data de atualização";
                if (t.StaleDays.HasValue && t.StaleDays.Value > 0) upd += " (há " + t.StaleDays.Value + " d)";
                details.Add(upd + "  ·  " + t.Id);
                foreach (string d in details) nh += g.MeasureString(d, F(11.5f, false), (int)(W - Pad * 2 - 30)).Height + 3;
                nh += 6;
                if (openPath != null || t.PrInfo != null) nh += 26;
            }
            bool news = t.ReviewNews || t.MergedNews;
            if (news) nh += 24;
            float rh = 46 + nh;
            RectangleF r = new RectangleF(Pad, y, W - Pad * 2, rh);
            CardBg(g, r, hoverKey == key);

            // Faixa de estado à esquerda
            Fill(g, new RectangleF(r.X + 6, r.Y + 9, 3.5f, rh - 18), 1.75f, s.Color);

            TextBox(g, t.Title, F(13, true), Theme.InkPrimary, new RectangleF(r.X + 18, r.Y + 7, textW, 20));
            if (due != null)
                Pill(g, due, dueF, r.Right - 10 - dueW, r.Y + 9, 19, Color.FromArgb(dueC == Theme.InkMuted ? 30 : 46, dueC),
                    dueC == Theme.InkMuted ? Theme.InkSecondary : Theme.Lighten(dueC, 0.35));

            string line2 = s.Label;
            if (!string.IsNullOrEmpty(t.With)) line2 += "  ·  " + t.With;
            float l2w = g.MeasureString(line2, F(11.5f, true)).Width;
            Txt(g, line2, F(11.5f, true), Theme.Lighten(s.Color, 0.15), r.X + 18, r.Y + 26);
            float after = r.X + 18 + l2w;
            if (t.Stale && !stalePill)
            {
                string st = "parada " + t.StaleDays.Value + " d";
                Txt(g, "·  " + st, F(11, false), StaleColor, after + 2, r.Y + 27);
                after += g.MeasureString("·  " + st, F(11, false)).Width + 4;
            }
            if (t.Git != null)
            {
                DrawBranchIcon(g, after + 6, r.Y + 30, Theme.Serious);
                TextBox(g, t.Git.Describe(), F(11, false), Theme.Serious,
                    new RectangleF(after + 22, r.Y + 27, r.Right - after - 34, 16));
            }

            // Resposta nova no PR: faixa destacada por baixo da linha de estado
            if (news)
            {
                RectangleF nr = new RectangleF(r.X + 18, r.Y + 45, r.Width - 30, 20);
                Fill(g, nr, 6, Color.FromArgb(38, ReviewColor));
                DrawBubble(g, nr.X + 7, nr.Y + 5, ReviewColor);
                TextBox(g, Fmt.ReviewText(t) + (t.MergedNews ? "" : "  — atualizar a tarefa"), F(11.5f, true),
                    Theme.Lighten(ReviewColor, 0.3), new RectangleF(nr.X + 24, nr.Y + 2, nr.Width - 30, 17));
            }

            // Cartão primeiro; os botões (desenhados depois) têm prioridade no clique
            h.Add(new Hit { R = r, Key = key, Act = delegate { Toggle(expanded, key); } });

            if (open)
            {
                float dy = r.Y + 46 + (news ? 24 : 0);
                foreach (string d in details)
                    dy += Wrap(g, d, F(11.5f, false), d == t.Nota ? Theme.InkSecondary : Theme.InkMuted, r.X + 18, dy, W - Pad * 2 - 30) + 3;
                float bx = r.X + 18, by = dy + 6;
                if (t.PrInfo != null)
                {
                    string url = "https://github.com/" + t.PrInfo.Repo + "/pull/" + t.PrInfo.Number;
                    bx += ActionButton(g, h, "Ver PR #" + t.PrInfo.Number, key + ":pr", bx, by, delegate
                    {
                        try { Process.Start(url); } catch { }
                    }) + 6;
                }
                if (openPath != null)
                {
                    string p = openPath;
                    bx += ActionButton(g, h, "Abrir no VS Code", key + ":code", bx, by, delegate { OpenInCode(p); }) + 6;
                    ActionButton(g, h, "Abrir pasta", key + ":dir", bx, by, delegate { OpenFolder(p); });
                }
            }
            return y + rh + 6;
        }

        // Balão de conversa
        static void DrawBubble(Graphics g, float x, float y, Color c)
        {
            using (SolidBrush b = new SolidBrush(c))
            {
                RectangleF body = new RectangleF(x, y, 12, 8.5f);
                using (GraphicsPath p = Theme.RoundedRect(body, 2.5f)) g.FillPath(b, p);
                g.FillPolygon(b, new PointF[] { new PointF(x + 3, y + 8), new PointF(x + 3, y + 11.5f), new PointF(x + 6.5f, y + 8) });
            }
        }

        float ActionButton(Graphics g, List<Hit> h, string label, string key, float x, float y, Action act)
        {
            Font f = F(11, true);
            float w = PillWidth(g, label, f) + 6;
            RectangleF r = new RectangleF(x, y, w, 20);
            bool hov = hoverKey == key;
            Fill(g, r, 6, hov ? Color.FromArgb(60, Theme.Accent) : Color.FromArgb(28, Theme.Accent));
            using (StringFormat sf = new StringFormat())
            using (SolidBrush b = new SolidBrush(Theme.Lighten(Theme.Accent, 0.3)))
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(label, f, b, new RectangleF(r.X, r.Y + 0.5f, r.Width, r.Height), sf);
            }
            h.Add(new Hit { R = r, Key = key, Act = act });
            return w;
        }

        static string codeExe;

        static string FindCode()
        {
            if (codeExe != null) return codeExe;
            string[] c = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Microsoft VS Code\Code.exe"),
                @"C:\Program Files\Microsoft VS Code\Code.exe" };
            foreach (string p in c) if (File.Exists(p)) { codeExe = p; return p; }
            codeExe = "";
            return codeExe;
        }

        public static void OpenInCode(string path)
        {
            try
            {
                string exe = FindCode();
                if (exe.Length > 0) Process.Start(exe, "\"" + path + "\"");
                else
                {
                    ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c code \"" + path + "\"");
                    psi.CreateNoWindow = true; psi.UseShellExecute = false;
                    Process.Start(psi);
                }
            }
            catch (Exception ex) { Logger.Log("Abrir no VS Code: " + ex.Message); OpenFolder(path); }
        }

        public static void OpenFolder(string path)
        {
            try { Process.Start("explorer.exe", "\"" + path + "\""); } catch { }
        }

        static void DrawChevron(Graphics g, float cx, float cy, bool down)
        {
            using (Pen p = new Pen(Theme.InkMuted, 1.6f))
            {
                p.StartCap = LineCap.Round; p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                if (down) g.DrawLines(p, new PointF[] { new PointF(cx - 4, cy - 2), new PointF(cx, cy + 2), new PointF(cx + 4, cy - 2) });
                else g.DrawLines(p, new PointF[] { new PointF(cx - 2, cy - 4), new PointF(cx + 2, cy), new PointF(cx - 2, cy + 4) });
            }
        }

        // Ícone de ramo git (dois nós e uma ligação)
        static void DrawBranchIcon(Graphics g, float x, float y, Color c)
        {
            using (Pen p = new Pen(c, 1.5f))
            using (SolidBrush b = new SolidBrush(c))
            {
                g.DrawLine(p, x + 3, y + 2, x + 3, y + 12);
                g.DrawBezier(p, x + 3, y + 10, x + 3, y + 6, x + 10, y + 7, x + 10, y + 3);
                g.FillEllipse(b, x + 1, y + 10, 4.5f, 4.5f);
                g.FillEllipse(b, x + 1, y, 4.5f, 4.5f);
                g.FillEllipse(b, x + 8, y + 1, 4.5f, 4.5f);
            }
        }
    }
}
