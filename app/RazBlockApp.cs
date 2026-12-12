using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RazBlock
{
    // ============================================================ тема
    static class Theme
    {
        public static readonly Color Bg      = Color.FromArgb(16, 16, 20);
        public static readonly Color Bg2     = Color.FromArgb(23, 23, 29);
        public static readonly Color Bg3     = Color.FromArgb(31, 31, 39);
        public static readonly Color Bg4     = Color.FromArgb(42, 42, 53);
        public static readonly Color Fg      = Color.FromArgb(233, 233, 239);
        public static readonly Color Dim     = Color.FromArgb(125, 125, 140);
        public static readonly Color Red     = Color.FromArgb(226, 59, 59);
        public static readonly Color Green   = Color.FromArgb(63, 217, 123);
        public static readonly Color Yellow  = Color.FromArgb(232, 197, 71);
        public static readonly Color Blue    = Color.FromArgb(90, 169, 230);
        public static readonly Color Line    = Color.FromArgb(44, 44, 56);

        public static Font UI(float size, FontStyle style = FontStyle.Regular)
        {
            return new Font("Segoe UI", size, style);
        }
        public static Font Mono(float size)
        {
            return new Font("Consolas", size);
        }
    }

    // ============================================================ Панель с рамкой
    class Card : Panel
    {
        public string Title { get; set; }
        public Card()
        {
            BackColor = Theme.Bg2;
            Padding = new Padding(16, 12, 16, 14);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var pen = new Pen(Theme.Line))
            using (var path = Round(r, 12))
                g.DrawPath(pen, path);
            if (!string.IsNullOrEmpty(Title))
            {
                using (var f = Theme.UI(7.5f, FontStyle.Bold))
                using (var b = new SolidBrush(Theme.Dim))
                    g.DrawString(Title.ToUpperInvariant(), f, b, 18, 10);
            }
        }
        static GraphicsPath Round(Rectangle r, int rad)
        {
            var p = new GraphicsPath();
            int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ============================================================ кнопка
    class FlatButton : Button
    {
        public Color BaseColor = Theme.Bg3;
        public Color HoverColor = Theme.Bg4;

        public FlatButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            BackColor = BaseColor;
            ForeColor = Theme.Fg;
            Font = Theme.UI(9f, FontStyle.Bold);
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnMouseEnter(EventArgs e) { BackColor = HoverColor; base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { BackColor = BaseColor; base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e)
        {
            BackColor = Enabled ? BaseColor : Color.FromArgb(40, 40, 48);
            ForeColor = Enabled ? Theme.Fg : Theme.Dim;
            base.OnEnabledChanged(e);
        }
    }

    // ============================================================ модель профиля
    class Profile
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string SplitPos { get; set; }
        public string Seqovl { get; set; }
        public string Mode { get; set; }
        public string Fake { get; set; }
        public string FakeSni { get; set; }
        public string FakeTtl { get; set; }
        public string IpIdZero { get; set; }
        public override string ToString() { return Name; }
    }

    // ============================================================ главная форма
    class MainForm : Form
    {
        readonly string appDir;
        Process engine;
        long connCount = 0;
        DateTime? startedAt;
        string lastSni = "-";

        readonly Dictionary<string, Profile> profiles = new Dictionary<string, Profile>();
        string activeProfile = "youtube";

        // элементы
        Label lblStatus, lblStats, lblDesc, lblListsSum, lblCheckSum;
        FlatButton btnStart, btnStop, btnRefreshLists, btnRunCheck;
        ComboBox cmbProfile;
        FlowLayoutPanel flowParams;
        RichTextBox log;
        ListView listLists, listCheck;
        TabControl tabs;
        System.Windows.Forms.Timer uiTimer;

        public MainForm()
        {
            appDir = AppDomain.CurrentDomain.BaseDirectory;
            Text = "RAZBLOCK — обход DPI";
            Size = new Size(980, 760);
            MinimumSize = new Size(880, 620);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            ForeColor = Theme.Fg;
            Font = Theme.UI(9f);
            DoubleBuffered = true;

            LoadProfiles();
            BuildUi();
            RefreshLists();

            uiTimer = new System.Windows.Forms.Timer { Interval = 300 };
            uiTimer.Tick += (s, e) => UpdateStats();
            uiTimer.Start();

            FormClosing += (s, e) => StopEngine();
        }

        // ---------------------------------------------------------- данные
        string ProfilesPath { get { return Path.Combine(appDir, "config", "profiles.json"); } }
        string ListsDir { get { return Path.Combine(appDir, "lists"); } }
        string EnginePath { get { return Path.Combine(appDir, "razsplitcore.exe"); } }

        void LoadProfiles()
        {
            profiles.Clear();
            try
            {
                if (!File.Exists(ProfilesPath)) return;
                string txt = File.ReadAllText(ProfilesPath);
                var lines = new List<string>();
                foreach (var l in txt.Split('\n'))
                    if (!l.TrimStart().StartsWith("#")) lines.Add(l);
                string json = string.Join("\n", lines);

                activeProfile = JsonText.Get(json, "active") ?? "youtube";

                int pIdx = json.IndexOf("\"profiles\"");
                if (pIdx < 0) return;
                json = json.Substring(pIdx);

                // проходим по объектам профилей верхнего уровня
                int i = 0;
                while (i < json.Length)
                {
                    int q = json.IndexOf('"', i);
                    if (q < 0) break;
                    int qe = json.IndexOf('"', q + 1);
                    if (qe < 0) break;
                    string key = json.Substring(q + 1, qe - q - 1);

                    int colon = json.IndexOf(':', qe);
                    if (colon < 0) break;
                    int brace = json.IndexOf('{', colon);
                    int close = FindMatch(json, brace);
                    if (brace < 0 || close < 0) break;

                    string body = json.Substring(brace, close - brace + 1);
                    if (key != "profiles")
                    {
                        profiles[key] = new Profile
                        {
                            Name = key,
                            Description = JsonText.Get(body, "description") ?? "",
                            SplitPos = JsonText.Get(body, "split_pos") ?? "",
                            Seqovl = JsonText.Get(body, "seqovl") ?? "",
                            Mode = JsonText.Get(body, "mode") ?? "",
                            Fake = JsonText.Get(body, "fake") ?? "",
                            FakeSni = JsonText.Get(body, "fake_sni") ?? "",
                            FakeTtl = JsonText.Get(body, "fake_ttl") ?? "",
                            IpIdZero = JsonText.Get(body, "ip_id_zero") ?? "",
                        };
                    }
                    i = close + 1;
                }
            }
            catch { }
        }

        static int FindMatch(string s, int open)
        {
            if (open < 0 || open >= s.Length || s[open] != '{') return -1;
            int depth = 0;
            bool inStr = false;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && inStr) { i++; continue; }
                if (c == '"') { inStr = !inStr; continue; }
                if (inStr) continue;
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        void SaveActive(string name)
        {
            try
            {
                string txt = File.ReadAllText(ProfilesPath);
                var idx = txt.IndexOf("\"active\"");
                if (idx < 0) return;
                int colon = txt.IndexOf(':', idx);
                int q1 = txt.IndexOf('"', colon);
                int q2 = txt.IndexOf('"', q1 + 1);
                txt = txt.Substring(0, q1 + 1) + name + txt.Substring(q2);
                File.WriteAllText(ProfilesPath, txt);
            }
            catch { }
        }

        int CountFile(string path)
        {
            try
            {
                int n = 0;
                foreach (var l in File.ReadAllLines(path))
                    if (l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")) n++;
                return n;
            }
            catch { return 0; }
        }

        // ---------------------------------------------------------- интерфейс
        void BuildUi()
        {
            // ---- шапка
            var header = new Panel { Dock = DockStyle.Top, Height = 68, BackColor = Theme.Bg, Padding = new Padding(20, 0, 20, 0) };

            lblStatus = new Label
            {
                Text = "●  остановлен",
                ForeColor = Theme.Dim,
                Font = Theme.UI(13f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(20, 22),
                BackColor = Color.Transparent,
            };

            lblStats = new Label
            {
                Text = "",
                ForeColor = Theme.Green,
                Font = Theme.Mono(8.5f),
                AutoSize = false,
                Size = new Size(260, 20),
                TextAlign = ContentAlignment.MiddleRight,
                Location = new Point(0, 24),
                BackColor = Color.Transparent,
            };

            btnStart = new FlatButton
            {
                Text = "Старт",
                Size = new Size(96, 34),
                BaseColor = Theme.Red,
                HoverColor = Color.FromArgb(200, 45, 45),
                ForeColor = Color.White,
            };
            btnStart.Click += (s, e) => StartEngine();

            btnStop = new FlatButton
            {
                Text = "Стоп",
                Size = new Size(96, 34),
            };
            btnStop.Enabled = false;
            btnStop.Click += (s, e) => StopEngine();

            header.Controls.AddRange(new Control[] { lblStatus, lblStats, btnStart, btnStop });

            header.Resize += (s, e) =>
            {
                btnStart.Location = new Point(header.Width - 20 - btnStart.Width, 17);
                btnStop.Location = new Point(header.Width - 20 - btnStart.Width - 8 - btnStop.Width, 17);
                lblStats.Location = new Point(header.Width - 20 - btnStart.Width - 8 - btnStop.Width - 275, 24);
            };

            // ---- вкладки
            tabs = new TabControl { Dock = DockStyle.Fill, Font = Theme.UI(9f), Padding = new Point(16, 6) };
            tabs.TabPages.Add(BuildMainTab());
            tabs.TabPages.Add(BuildListsTab());
            tabs.TabPages.Add(BuildCheckTab());

            Controls.Add(tabs);
            Controls.Add(header);
        }

        TabPage BuildMainTab()
        {
            var page = new TabPage("Главная") { BackColor = Theme.Bg, Padding = new Padding(16) };

            // профиль
            var cardProf = new Card { Title = "Профиль стратегии", Dock = DockStyle.Top, Height = 128 };

            cmbProfile = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = Theme.Bg3,
                ForeColor = Theme.Fg,
                FlatStyle = FlatStyle.Flat,
                Font = Theme.UI(9f),
                Width = 240,
                Location = new Point(18, 34),
            };
            foreach (var p in profiles.Values) cmbProfile.Items.Add(p);
            if (profiles.ContainsKey(activeProfile)) cmbProfile.SelectedItem = profiles[activeProfile];
            else if (cmbProfile.Items.Count > 0) cmbProfile.SelectedIndex = 0;
            cmbProfile.SelectedIndexChanged += (s, e) =>
            {
                var p0 = cmbProfile.SelectedItem as Profile;
                if (p0 != null)
                {
                    SaveActive(p0.Name);
                    ShowProfile(p0);
                }
            };

            lblDesc = new Label
            {
                ForeColor = Theme.Dim,
                Font = Theme.UI(8.5f),
                Location = new Point(18, 66),
                Size = new Size(880, 18),
                BackColor = Color.Transparent,
            };

            flowParams = new FlowLayoutPanel
            {
                Location = new Point(18, 88),
                Size = new Size(880, 30),
                BackColor = Color.Transparent,
                WrapContents = false,
            };

            cardProf.Controls.AddRange(new Control[] { cmbProfile, lblDesc, flowParams });

            // лог
            var cardLog = new Card { Title = "Соединения", Dock = DockStyle.Fill, Padding = new Padding(14, 30, 14, 14) };

            log = new RichTextBox
            {
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(12, 12, 16),
                ForeColor = Theme.Fg,
                BorderStyle = BorderStyle.None,
                Font = Theme.Mono(8.5f),
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                DetectUrls = false,
            };
            cardLog.Controls.Add(log);

            page.Controls.Add(cardLog);
            page.Controls.Add(cardProf);
            page.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 10, BackColor = Theme.Bg });

            var sel0 = cmbProfile.SelectedItem as Profile;
            if (sel0 != null) ShowProfile(sel0);
            return page;
        }

        TabPage BuildListsTab()
        {
            var page = new TabPage("Списки") { BackColor = Theme.Bg, Padding = new Padding(16) };

            var top = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Theme.Bg };
            lblListsSum = new Label
            {
                ForeColor = Theme.Fg,
                Font = Theme.UI(10f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(2, 10),
                BackColor = Color.Transparent,
            };
            btnRefreshLists = new FlatButton { Text = "Обновить", Size = new Size(110, 30), Location = new Point(760, 4) };
            btnRefreshLists.Click += (s, e) => RefreshLists();
            top.Controls.AddRange(new Control[] { lblListsSum, btnRefreshLists });

            var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(10) };
            listLists = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                BackColor = Theme.Bg2,
                ForeColor = Theme.Fg,
                BorderStyle = BorderStyle.None,
                Font = Theme.Mono(8.5f),
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
                MultiSelect = false,
            };
            listLists.Columns.Add("Файл", 300);
            listLists.Columns.Add("Тип", 140);
            listLists.Columns.Add("Записей", 90, HorizontalAlignment.Right);
            listLists.DoubleClick += (s, e) => OpenSelectedList();
            card.Controls.Add(listLists);

            page.Controls.Add(card);
            page.Controls.Add(top);
            return page;
        }

        TabPage BuildCheckTab()
        {
            var page = new TabPage("Проверка") { BackColor = Theme.Bg, Padding = new Padding(16) };

            var top = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Theme.Bg };
            lblCheckSum = new Label
            {
                Text = "Доступность сервисов",
                ForeColor = Theme.Fg,
                Font = Theme.UI(10f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(2, 10),
                BackColor = Color.Transparent,
            };
            btnRunCheck = new FlatButton
            {
                Text = "Проверить всё",
                Size = new Size(140, 30),
                Location = new Point(730, 4),
                BaseColor = Theme.Blue,
                HoverColor = Color.FromArgb(70, 140, 200),
                ForeColor = Color.White,
            };
            btnRunCheck.Click += (s, e) => RunCheck();
            top.Controls.AddRange(new Control[] { lblCheckSum, btnRunCheck });

            var card = new Card { Dock = DockStyle.Fill, Padding = new Padding(10) };
            listCheck = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                BackColor = Theme.Bg2,
                ForeColor = Theme.Fg,
                BorderStyle = BorderStyle.None,
                Font = Theme.Mono(8.5f),
                HeaderStyle = ColumnHeaderStyle.Nonclickable,
            };
            listCheck.Columns.Add("Хост", 300);
            listCheck.Columns.Add("Статус", 110);
            listCheck.Columns.Add("Адрес", 160);
            card.Controls.Add(listCheck);

            page.Controls.Add(card);
            page.Controls.Add(top);
            return page;
        }

        void ShowProfile(Profile p)
        {
            lblDesc.Text = p.Description;
            flowParams.Controls.Clear();
            AddChip("split", p.SplitPos);
            AddChip("seqovl", p.Seqovl);
            AddChip("mode", p.Mode);
            AddChip("fake", p.Fake == "true" ? p.FakeSni : "нет");
            AddChip("ttl", p.FakeTtl);
            AddChip("ip_id_zero", p.IpIdZero == "true" ? "да" : "нет");
        }

        void AddChip(string key, string val)
        {
            if (string.IsNullOrEmpty(val)) return;
            var lbl = new Label
            {
                Text = key + "=" + val,
                AutoSize = true,
                BackColor = Theme.Bg3,
                ForeColor = Theme.Blue,
                Font = Theme.Mono(8.5f),
                Padding = new Padding(8, 4, 8, 4),
                Margin = new Padding(0, 0, 8, 0),
            };
            flowParams.Controls.Add(lbl);
        }

        // ---------------------------------------------------------- списки
        void RefreshLists()
        {
            listLists.Items.Clear();
            int hosts = 0, ips = 0, excl = 0;
            if (!Directory.Exists(ListsDir)) return;
            foreach (var f in Directory.GetFiles(ListsDir, "*.txt"))
            {
                string name = Path.GetFileName(f);
                int c = CountFile(f);
                string kind;
                if (name.Contains("exclude")) { kind = "исключение"; excl += c; }
                else if (name.StartsWith("hosts")) { kind = "домены"; hosts += c; }
                else if (name.StartsWith("ipset")) { kind = "подсети"; ips += c; }
                else kind = "прочее";

                var it = new ListViewItem(new[] { name, kind, c.ToString() });
                it.Tag = f;
                if (kind == "исключение") it.ForeColor = Theme.Dim;
                listLists.Items.Add(it);
            }
            lblListsSum.Text = string.Format("домены: {0}   подсети: {1}   исключения: {2}", hosts, ips, excl);
        }

        void OpenSelectedList()
        {
            if (listLists.SelectedItems.Count == 0) return;
            try { Process.Start("notepad.exe", (string)listLists.SelectedItems[0].Tag); }
            catch { }
        }

        // ---------------------------------------------------------- проверка
        void RunCheck()
        {
            if (engine != null)
            {
                MessageBox.Show("Остановите движок: иначе проверка покажет ложный результат.",
                    "RAZBLOCK", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            btnRunCheck.Enabled = false;
            btnRunCheck.Text = "проверяю…";
            listCheck.Items.Clear();

            Task.Run(() =>
            {
                var services = new Dictionary<string, string[]>
                {
                    { "youtube", new[] { "www.youtube.com", "i.ytimg.com", "youtubei.googleapis.com" } },
                    { "google", new[] { "www.google.com", "www.gstatic.com" } },
                    { "telegram", new[] { "telegram.org", "t.me", "web.telegram.org" } },
                    { "twitter", new[] { "twitter.com", "x.com", "api.twitter.com" } },
                    { "instagram", new[] { "www.instagram.com" } },
                    { "facebook", new[] { "www.facebook.com" } },
                    { "discord", new[] { "discord.com", "gateway.discord.gg" } },
                    { "openai", new[] { "chatgpt.com", "api.openai.com" } },
                    { "twitch", new[] { "www.twitch.tv" } },
                    { "reddit", new[] { "www.reddit.com" } },
                    { "github", new[] { "github.com" } },
                };

                int total = 0, blocked = 0;
                foreach (var kv in services)
                {
                    foreach (var host in kv.Value)
                    {
                        string status, ip;
                        CheckHost(host, out status, out ip);
                        total++;
                        if (status == "BLOCK") blocked++;

                        string st = status;
                        string h = host;
                        string dip = ip;
                        BeginInvoke((Action)(() =>
                        {
                            var it = new ListViewItem(new[] { h, st, dip });
                            it.ForeColor = st == "OK" ? Theme.Green
                                          : st == "BLOCK" ? Theme.Red : Theme.Yellow;
                            listCheck.Items.Add(it);
                            listCheck.EnsureVisible(listCheck.Items.Count - 1);
                        }));
                    }
                }
                int b = blocked, t = total;
                BeginInvoke((Action)(() =>
                {
                    lblCheckSum.Text = string.Format("Заблокировано {0} из {1} хостов", b, t);
                    btnRunCheck.Text = "Проверить всё";
                    btnRunCheck.Enabled = true;
                }));
            });
        }

        static void CheckHost(string host, out string status, out string ip)
        {
            status = "ERR";
            ip = "";
            try
            {
                var addrs = System.Net.Dns.GetHostAddresses(host);
                foreach (var a in addrs)
                    if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a.ToString(); break; }
                if (ip == "") { status = "DNS"; return; }

                using (var client = new TcpClient())
                {
                    var task = client.ConnectAsync(ip, 443);
                    if (!task.Wait(6000)) { status = "BLOCK"; return; }

                    using (var ssl = new SslStream(client.GetStream(), false))
                    {
                        var t2 = ssl.AuthenticateAsClientAsync(host);
                        if (!t2.Wait(6000)) { status = "BLOCK"; return; }
                    }
                }
                status = "OK";
            }
            catch (AggregateException ae)
            {
                var inner = ae.InnerException ?? ae;
                status = (inner is SocketException || inner is IOException ||
                          inner is TimeoutException || inner is OperationCanceledException)
                         ? "BLOCK" : "ERR";
            }
            catch { status = "ERR"; }
        }

        // ---------------------------------------------------------- движок
        void StartEngine()
        {
            if (engine != null) return;
            if (!File.Exists(EnginePath))
            {
                MessageBox.Show("Не найден razsplitcore.exe рядом с программой.",
                    "RAZBLOCK", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            try
            {
                var psi = new ProcessStartInfo(EnginePath, "--profile " +
                    ((Profile)cmbProfile.SelectedItem).Name)
                {
                    WorkingDirectory = appDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                engine = new Process { StartInfo = psi, EnableRaisingEvents = true };
                engine.OutputDataReceived += (s, e) => { if (e.Data != null) AddLog(e.Data); };
                engine.ErrorDataReceived += (s, e) => { if (e.Data != null) AddLog(e.Data); };
                engine.Exited += (s, e) => BeginInvoke((Action)OnEngineExit);
                engine.Start();
                engine.BeginOutputReadLine();
                engine.BeginErrorReadLine();

                startedAt = DateTime.Now;
                connCount = 0;
                log.Clear();
                lblStatus.Text = "●  работает";
                lblStatus.ForeColor = Theme.Green;
                btnStart.Enabled = false;
                btnStop.Enabled = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось запустить движок:\n" + ex.Message +
                    "\n\nЗапустите программу от имени администратора.",
                    "RAZBLOCK", MessageBoxButtons.OK, MessageBoxIcon.Error);
                engine = null;
            }
        }

        void StopEngine()
        {
            var p = engine;
            if (p == null) return;
            try { p.Kill(); } catch { }
            engine = null;
            OnEngineExit();
        }

        void OnEngineExit()
        {
            engine = null;
            lblStatus.Text = "●  остановлен";
            lblStatus.ForeColor = Theme.Dim;
            btnStart.Enabled = true;
            btnStop.Enabled = false;
        }

        void AddLog(string line)
        {
            BeginInvoke((Action)(() =>
            {
                if (line.Contains("SNI="))
                {
                    connCount++;
                    int i = line.IndexOf("SNI=");
                    lastSni = line.Substring(i + 4).Split(' ')[0];
                    AppendLog(line, Theme.Fg);
                }
                else if (line.ToLower().Contains("failed") || line.Contains("ошиб"))
                    AppendLog(line, Theme.Red);
                else
                    AppendLog(line, Theme.Dim);
            }));
        }

        void AppendLog(string text, Color color)
        {
            log.SelectionStart = log.TextLength;
            log.SelectionColor = color;
            log.AppendText(text + "\n");
            if (log.Lines.Length > 500)
            {
                log.SelectionStart = 0;
                log.SelectionLength = log.Text.Length / 2;
                log.SelectedText = "";
            }
            log.ScrollToCaret();
        }

        void UpdateStats()
        {
            if (engine == null) return;
            string up = "0:00";
            if (startedAt.HasValue)
            {
                var span = DateTime.Now - startedAt.Value;
                up = string.Format("{0}:{1:00}", (int)span.TotalMinutes, span.Seconds);
            }
            lblStats.Text = string.Format("{0} соединений · {1} · {2}", connCount, up, lastSni);
        }
    }

    // ============================================================ разбор JSON
    static class JsonText
    {
        /// <summary>Достаёт значение строкового/числового поля верхнего уровня.</summary>
        public static string Get(string obj, string key)
        {
            int i = obj.IndexOf("\"" + key + "\"");
            if (i < 0) return null;
            int colon = obj.IndexOf(':', i);
            if (colon < 0) return null;

            int p = colon + 1;
            while (p < obj.Length && (obj[p] == ' ' || obj[p] == '\n' || obj[p] == '\r' || obj[p] == '\t')) p++;
            if (p >= obj.Length) return null;

            if (obj[p] == '"')
            {
                int e = obj.IndexOf('"', p + 1);
                if (e < 0) return null;
                return obj.Substring(p + 1, e - p - 1);
            }
            int end = p;
            while (end < obj.Length && obj[end] != ',' && obj[end] != '}' && obj[end] != '\n') end++;
            return obj.Substring(p, end - p).Trim();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                Application.Run(new MainForm());
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "RAZBLOCK — ошибка");
            }
        }
    }
}


