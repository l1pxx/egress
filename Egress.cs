using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Egress
{
    // ══════════════════════════════════════════════════════════
    //  Палитра
    // ══════════════════════════════════════════════════════════
    static class C
    {
        public static readonly Color Bg    = Color.FromArgb(16, 16, 20);
        public static readonly Color Bg2   = Color.FromArgb(23, 23, 29);
        public static readonly Color Bg3   = Color.FromArgb(31, 31, 39);
        public static readonly Color Bg4   = Color.FromArgb(42, 42, 53);
        public static readonly Color Fg    = Color.FromArgb(233, 233, 239);
        public static readonly Color Dim   = Color.FromArgb(125, 125, 140);
        public static readonly Color Red   = Color.FromArgb(226, 59, 59);
        public static readonly Color Green = Color.FromArgb(63, 217, 123);
        public static readonly Color Line  = Color.FromArgb(44, 44, 56);
        public static readonly Color Yellow = Color.FromArgb(232, 197, 71);
    }

    // ══════════════════════════════════════════════════════════
    //  Главное окно
    // ══════════════════════════════════════════════════════════
    class MainForm : Form
    {
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();

        const int WM_NCLBUTTONDOWN = 0xA1;
        const int HTCAPTION = 2;

        // элементы
        Panel titleBar;
        Panel content;
        PowerButton powerBtn;
        StatsPanel statsPanel;
        Label statusLabel;

        // нижняя панель: состояние сервисов
        Label lblYoutube;
        Label lblDiscord;
        Label lblVoice;
        Label lblRefresh;

        // движок
        Process engine;
        DateTime startedAt;
        int connectionCount = 0;
        bool running = false;
        bool engineStarted = false;          // движок успешно запущен нами
        readonly List<string> engineStderr = new List<string>();

        // лог
        RichTextBox logBox;
        Form logForm;
        Label logCountLabel;
        Label logStatusLabel;
        List<string> logLines = new List<string>();

        // окна
        Form settingsForm;

        // трей
        NotifyIcon tray;
        ToolStripMenuItem trayToggle;
        bool trayTipShown = false;      // «свёрнуто в трей» показываем один раз
        bool exiting = false;           // пользователь выбрал «Выход» в трее

        string appDir;

        /*
         * Режимы запуска (их ставит автозапуск и кнопка «В трей»):
         *   --silent  — свернуться в трей сразу, окно не показывать
         *   --start   — свернуться в трей И сразу включить обход
         */
        bool startHidden = false;
        bool startEngineOnLoad = false;

        public MainForm(bool silent, bool autoStart)
        {
            startHidden = silent || autoStart;
            startEngineOnLoad = autoStart;

            appDir = Path.GetDirectoryName(Application.ExecutablePath);

            Text = "EGRESS";
            Width = 360;
            Height = 580;
            MinimumSize = new Size(330, 520);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = C.Bg;
            ForeColor = C.Fg;
            FormBorderStyle = FormBorderStyle.None;
            Font = new Font("Segoe UI", 9f);
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.AllPaintingInWmPaint, true);

            BuildTitleBar();
            BuildContent();
            BuildTray();

            // таймер обновления
            var timer = new System.Windows.Forms.Timer();
            timer.Interval = 1000;
            timer.Tick += (s, e) => UpdateStats();
            timer.Start();

            Load += (s, e) =>
            {
                LayoutContent();
                LayoutStats();
            };

            /*
             * Silent-режим и автовключение — здесь, а не в Load:
             * Load приходит ДО Show(), и вызов из него запирал
             * поток до показа окна.
             */
            Shown += (s, e) =>
            {
                if (startHidden) HideToTray(true);

                /*
                 * Самолечение при переносе папки.
                 *
                 * Программу могли переместить (или её передали на
                 * другой ПК). Тогда служба WinDivert и задача
                 * автозапуска ссылаются на старый путь: движок не
                 * поднимется, автозапуск молча не работает.
                 *
                 * Правки в системе делает SettingsForm (у него есть
                 * нужные привилегии и методы работы с задачей),
                 * поэтому просто создаём форму — она всё починит.
                 */
                try
                {
                    if (Program.IsAdmin())
                    {
                        using (var sf = new SettingsForm(appDir))
                            sf.SelfHeal();
                    }
                }
                catch { }

                if (startEngineOnLoad) StartEngine();
            };

            // перетаскивание
            titleBar.MouseDown += DragWindow;
        }

        // ──────────────────────────────────────────────────
        //  Трей
        // ──────────────────────────────────────────────────
        void BuildTray()
        {
            tray = new NotifyIcon();
            tray.Icon = LoadAppIcon();
            tray.Text = "EGRESS — выключен";
            tray.Visible = true;
            tray.DoubleClick += (s, e) => RestoreFromTray();

            var menu = new ContextMenuStrip();
            menu.ForeColor = C.Fg;
            menu.BackColor = C.Bg2;

            var miOpen = new ToolStripMenuItem("Открыть");
            miOpen.Click += (s, e) => RestoreFromTray();

            trayToggle = new ToolStripMenuItem("Включить");
            trayToggle.Click += (s, e) =>
            {
                ToggleEngine();
                UpdateTrayIcon();
            };

            var miExit = new ToolStripMenuItem("Выход");
            miExit.Click += (s, e) =>
            {
                // выход из трея — полный: гасим движок и закрываемся
                StopEngine();
                exiting = true;                 // разрешаем настоящий Close
                if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
                Close();
            };

            menu.Items.Add(miOpen);
            menu.Items.Add(trayToggle);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(miExit);
            tray.ContextMenuStrip = menu;
        }

        /*
         * Иконка для трея: берём встроенную в exe.
         * Если её нет (сборка без /win32icon) — рисуем простую иконку.
         */
        Icon LoadAppIcon()
        {
            try
            {
                var ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ico != null) return ico;
            }
            catch { }
            return MakeStateIcon(false);
        }

        /*
         * Иконка трея по состоянию: красная — выключено, зелёная — работает.
         *
         * Раньше иконка всегда была одна (красная E из exe), а UpdateTrayIcon
         * менял только подсказку — поэтому «ВКЛ» никак не отличался
         * на глаз. Теперь цвет самый заметный признак состояния.
         */
        static Icon MakeStateIcon(bool on)
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                using (var br = new SolidBrush(on ? C.Green : C.Red))
                    g.FillRectangle(br, 2, 2, 28, 28);

                using (var f = new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var br = new SolidBrush(Color.White))
                using (var sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString("E", f, br, new RectangleF(2, 2, 28, 28), sf);
                }

                // при включении — белая точка, заметная даже на маленьком значке
                if (on)
                    using (var br = new SolidBrush(Color.White))
                        g.FillEllipse(br, 24, 24, 6, 6);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        /// <summary>Сворачивает окно в трей.</summary>
        public void HideToTray(bool quiet)
        {
            Hide();
            if (!quiet && !trayTipShown && tray != null)
            {
                trayTipShown = true;
                tray.ShowBalloonTip(2500, "EGRESS",
                    "Свёрнуто в трей. Двойной клик — вернуть окно.",
                    ToolTipIcon.Info);
            }
            UpdateTrayIcon();
        }

        /// <summary>Возвращает окно из трея.</summary>
        public void RestoreFromTray()
        {
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Show();
            Activate();
            BringToFront();
        }

        /// <summary>Текст и цвет иконки в трее по состоянию движка.</summary>
        void UpdateTrayIcon()
        {
            if (tray == null) return;
            try
            {
                string state = running ? "включён" : "выключен";
                // подсказка ограничена 63 символами
                tray.Text = ("EGRESS — " + state).Substring(0, Math.Min(63, ("EGRESS — " + state).Length));

                /*
                 * Иконка пересоздаётся при смене состояния.
                 * Сравниваем с прошлым, чтобы не дёргать трей зря:
                 * UpdateTrayIcon вызывается и из UpdateStats каждую секунду.
                 */
                if (trayShowsOn != running)
                {
                    trayShowsOn = running;
                    var old = tray.Icon;
                    tray.Icon = MakeStateIcon(running);
                    if (old != null) old.Dispose();
                }

                if (trayToggle != null) trayToggle.Text = running ? "Выключить" : "Включить";
            }
            catch { }
        }

        bool trayShowsOn = false;

        // ──────────────────────────────────────────────────
        //  Один экземпляр
        // ──────────────────────────────────────────────────
        /// <summary>
        /// true — программа уже работает; текущий процесс должен выйти.
        /// </summary>
        internal static bool PassToRunning(bool quiet)
        {
            /*
             * Просто и предсказуемо: показываем сообщение, что программа
             * уже открыта, и выходим. Никаких попыток поднять чужое окно
             * или разбудить его сигналом — на разных токенах (один экземпляр
             * под админом, второй нет) это ненадёжно и давало ложные сбои.
             */
            if (!quiet)
                MessageBox.Show(
                    "EGRESS уже запущен.\n\n" +
                    "Окно программы открыто — посмотрите на панели задач " +
                    "или в трее (значок у часов).",
                    "EGRESS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }

        // ──────────────────────────────────────────────────
        //  Заголовок
        // ──────────────────────────────────────────────────
        /*
         * Ресайз окна без системной рамки.
         *
         * У окна с FormBorderStyle.None нет рамки, за которую тянет
         * мышь. Вешаем на все окна с такой формой обработчик
         * WM_NCHITTEST через Application.AddMessageFilter — он видит
         * сообщения до окна и может подменить результат на код грани.
         * Тогда Windows сама делает ресайз, как в обычных окнах.
         */
        static readonly System.Collections.Generic.List<Form>
            edgeResizeForms = new System.Collections.Generic.List<Form>();

        static bool edgeFilterInstalled = false;

        static void ApplyEdgeResize(Form form)
        {
            try
            {

                if (!edgeResizeForms.Contains(form))
                    edgeResizeForms.Add(form);

                form.FormClosed += (s, e) => { edgeResizeForms.Remove(form); };

                if (!edgeFilterInstalled)
                {
                    Application.AddMessageFilter(new EdgeResizeFilter());
                    edgeFilterInstalled = true;
                }
            }
            catch { }
        }

        /// <summary>Подменяет WM_NCHITTEST у окон из edgeResizeForms.</summary>
        class EdgeResizeFilter : IMessageFilter
        {
            const int WM_NCHITTEST = 0x0084;

            public bool PreFilterMessage(ref Message m)
            {
                if (m.Msg != WM_NCHITTEST) return false;

                try
                {
                    Form target = null;
                    foreach (var f in edgeResizeForms)
                    {
                        if (f == null || f.IsDisposed) continue;
                        if (f.Handle == m.HWnd) { target = f; break; }
                    }
                    if (target == null) return false;

                    // координаты в клиентские
                    int sx = m.LParam.ToInt32() & 0xFFFF;
                    int sy = (m.LParam.ToInt32() >> 16) & 0xFFFF;
                    var screen = new Point(sx, sy);
                    Point p = target.PointToClient(screen);

                    // если не в клиентской области — не мешаем
                    if (p.X < 0 || p.Y < 0 ||
                        p.X > target.ClientSize.Width || p.Y > target.ClientSize.Height)
                        return false;

                    const int g = 6;
                    bool left = p.X <= g;
                    bool right = p.X >= target.ClientSize.Width - g;
                    bool top = p.Y <= g;
                    bool bottom = p.Y >= target.ClientSize.Height - g;

                    int hit = 0;
                    if (left && top) hit = 13;          // HTTOPLEFT
                    else if (right && top) hit = 14;    // HTTOPRIGHT
                    else if (left && bottom) hit = 16;  // HTBOTTOMLEFT
                    else if (right && bottom) hit = 17; // HTBOTTOMRIGHT
                    else if (left) hit = 10;            // HTLEFT
                    else if (right) hit = 11;           // HTRIGHT
                    else if (top) hit = 12;             // HTTOP
                    else if (bottom) hit = 15;          // HTBOTTOM

                    if (hit != 0)
                    {
                        m.Result = (IntPtr)hit;
                        return true;
                    }
                }
                catch { }
                return false;
            }
        }

        /// <summary>
        /// Перетаскивание окна логов за свою шапку.
        ///
        /// Реализовано вручную (запоминаем позицию курсора и двигаем
        /// окно), а не через WM_NCLBUTTONDOWN+HTCAPTION: у окна
        /// с Owner этот путь ненадёжен — перетаскивание не
        /// начинается, если кнопка нажата на панели, а не на самой
        /// форме. Ручной вариант работает всегда.
        /// </summary>
        bool logDragging = false;
        Point logDragOffset;

        void DragLogStart(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (logForm == null || logForm.IsDisposed) return;

            logDragging = true;
            Point screen = Control.MousePosition;
            logDragOffset = new Point(
                screen.X - logForm.Left,
                screen.Y - logForm.Top);
        }

        void DragLogMove(object sender, MouseEventArgs e)
        {
            if (!logDragging) return;
            if (logForm == null || logForm.IsDisposed) return;

            Point screen = Control.MousePosition;
            logForm.Location = new Point(
                screen.X - logDragOffset.X,
                screen.Y - logDragOffset.Y);
        }

        void DragLogEnd(object sender, MouseEventArgs e)
        {
            logDragging = false;
        }

        /// <summary>Перетаскивание окна настроек за свою шапку.</summary>
        void DragSettings(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
        }

        /// <summary>Кнопка для своей шапки окна логов (стиль как у главного).</summary>
        Button LogTitleButton(string text)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(32, 32);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = C.Bg2;
            b.ForeColor = C.Dim;
            b.Font = new Font("Segoe UI", 11f);
            b.Cursor = Cursors.Hand;
            b.TabStop = false;
            b.MouseEnter += (s, e) => { b.ForeColor = C.Fg; b.BackColor = C.Bg3; };
            b.MouseLeave += (s, e) => { b.ForeColor = C.Dim; b.BackColor = C.Bg2; };
            return b;
        }
        void BuildTitleBar()
        {
            titleBar = new Panel();
            titleBar.Dock = DockStyle.Top;
            titleBar.Height = 40;
            titleBar.BackColor = C.Bg2;
            titleBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(C.Line))
                    e.Graphics.DrawLine(pen, 0, titleBar.Height - 1,
                                        titleBar.Width, titleBar.Height - 1);
            };

            // логотип
            var logo = new Label();
            logo.Text = "E";
            logo.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            logo.ForeColor = Color.White;
            logo.BackColor = C.Red;
            logo.TextAlign = ContentAlignment.MiddleCenter;
            logo.Size = new Size(26, 26);
            logo.Location = new Point(12, 7);
            titleBar.Controls.Add(logo);

            var title = new Label();
            title.Text = "EGRESS";
            title.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            title.ForeColor = C.Fg;
            title.AutoSize = true;
            title.Location = new Point(46, 12);
            titleBar.Controls.Add(title);

            /*
             * Крестик НЕ трогает движок: обход должен работать дальше,
             * окно просто уходит в трей. Движок гасят только кнопка ВЫКЛ
             * и «Выход» в меню трея.
             */
            var btnClose = MakeTitleButton("✕", false);
            btnClose.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClose.Click += (s, e) => HideToTray(false);

            // «—» — в панель задач (как обычно)
            var btnMin = MakeTitleButton("—", true);
            btnMin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnMin.Click += (s, e) => WindowState = FormWindowState.Minimized;

            var btnSettings = MakeTitleButton("⚙", true);
            btnSettings.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSettings.Click += (s, e) => OpenSettings();

            var btnLogs = MakeTitleButton("☰", true);
            btnLogs.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnLogs.Click += (s, e) => OpenLogs();

            titleBar.Controls.Add(btnClose);
            titleBar.Controls.Add(btnMin);
            titleBar.Controls.Add(btnSettings);
            titleBar.Controls.Add(btnLogs);

            titleBar.Resize += (s, e) =>
            {
                int right = titleBar.Width - 8;
                btnClose.Location = new Point(right - 32, 4);
                right -= 38;
                btnMin.Location = new Point(right - 32, 4);
                right -= 38;
                btnSettings.Location = new Point(right - 32, 4);
                right -= 38;
                btnLogs.Location = new Point(right - 32, 4);
            };

            Controls.Add(titleBar);
        }

        Button MakeTitleButton(string text, bool normal)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(32, 32);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = C.Bg2;
            b.ForeColor = C.Dim;
            b.Font = new Font("Segoe UI", 11f);
            b.Cursor = Cursors.Hand;
            b.TabStop = false;
            b.MouseEnter += (s, e) => { b.ForeColor = C.Fg; b.BackColor = C.Bg3; };
            b.MouseLeave += (s, e) => { b.ForeColor = C.Dim; b.BackColor = C.Bg2; };
            return b;
        }

        // ──────────────────────────────────────────────────
        //  Содержимое
        // ──────────────────────────────────────────────────
        void BuildContent()
        {
            content = new Panel();
            content.Dock = DockStyle.Fill;
            content.BackColor = C.Bg;
            Controls.Add(content);

            // большая кнопка по центру
            powerBtn = new PowerButton();
            powerBtn.Size = new Size(300, 300);
            powerBtn.Click += (s, e) => ToggleEngine();
            content.Controls.Add(powerBtn);

            // статус: только для служебных сообщений (не виден по умолчанию)
            statusLabel = new Label();
            statusLabel.Text = "";
            statusLabel.Visible = false;
            content.Controls.Add(statusLabel);

            // ── статус сервисов внизу ──
            statsPanel = new StatsPanel();
            content.Controls.Add(statsPanel);
            statsPanel.BringToFront();

            /*
             * Вместо сухих счётчиков — состояние того, ради чего
             * программа и нужна: YouTube, Discord, голос.
             *
             * Проверка НЕ идёт сама по себе: сеть не дёргаем,
             * пока пользователь не нажмёт «Обновить».
             */
            lblYoutube = MakeStatLabel("—", "YouTube");
            lblDiscord = MakeStatLabel("—", "Discord");
            lblVoice = MakeStatLabel("—", "голос");

            statsPanel.Controls.Add(lblYoutube);
            statsPanel.Controls.Add(lblDiscord);
            statsPanel.Controls.Add(lblVoice);

            // маленькая надпись «Обновить» в правом верхнем углу панели
            lblRefresh = new Label();
            lblRefresh.Text = "Обновить";
            lblRefresh.ForeColor = C.Dim;
            lblRefresh.Font = new Font("Segoe UI", 7.5f);
            lblRefresh.AutoSize = false;
            lblRefresh.Size = new Size(64, 16);
            lblRefresh.TextAlign = ContentAlignment.MiddleRight;
            lblRefresh.BackColor = Color.Transparent;
            lblRefresh.Cursor = Cursors.Hand;
            lblRefresh.MouseEnter += (s, e) => lblRefresh.ForeColor = C.Fg;
            lblRefresh.MouseLeave += (s, e) => lblRefresh.ForeColor = C.Dim;
            lblRefresh.Click += (s, e) =>
            {
                if (statusBusy) return;
                /*
                 * Работает ВСЕГДА, даже при выключенном обходе:
                 * это диагностика сети, а не часть обхода.
                 */
                lblRefresh.Text = "тест...";
                lblRefresh.ForeColor = C.Yellow;
                statusBusy = true;
                RefreshServiceStatus();
            };
            statsPanel.Controls.Add(lblRefresh);
            lblRefresh.BringToFront();

            statsPanel.Resize += (s, e) => LayoutStats();

            content.Resize += (s, e) => LayoutContent();
        }

        Label MakeStatLabel(string value, string caption)
        {
            var l = new Label();
            l.Text = value + "\n" + caption;
            l.Font = new Font("Segoe UI", 8f);
            l.ForeColor = C.Dim;
            l.AutoSize = false;
            l.Size = new Size(80, 52);
            l.TextAlign = ContentAlignment.BottomCenter;
            l.Padding = new Padding(0, 0, 0, 8);
            l.BackColor = Color.Transparent;
            return l;
        }

        void LayoutContent()
        {
            if (content == null || powerBtn == null) return;

            int cx = content.Width / 2;
            // кнопка ровно по центру контента
            int cy = content.Height / 2;

            powerBtn.Location = new Point(cx - powerBtn.Width / 2,
                                          cy - powerBtn.Height / 2);

            if (statusLabel != null)
            {
                statusLabel.Width = content.Width;
                statusLabel.Location = new Point(0, powerBtn.Bottom + 10);
            }

            // панель счётчиков внизу — по ширине окна с отступами
            if (statsPanel != null)
            {
                int margin = 18;
                int pw = content.Width - margin * 2;
                int ph = 72;

                statsPanel.Size = new Size(pw, ph);
                statsPanel.Location = new Point(margin,
                                                content.Height - ph - 18);
                statsPanel.Invalidate();
                statsPanel.Update();
            }

            content.Invalidate();
        }

        void LayoutStats()
        {
            if (statsPanel == null || lblYoutube == null) return;

            /*
             * Три сервиса делят панель поровну. Отступ справа раньше
             * приходился на колонку «Обновить», но она рисуется
             * сверху и место не занимает — из-за этого весь блок
             * съезжал влево, а разделители не совпадали с колонками.
             */
            int w = statsPanel.Width / 3;
            int h = statsPanel.Height;

            lblYoutube.Size = new Size(w, h);
            lblDiscord.Size = new Size(w, h);
            lblVoice.Size = new Size(w, h);

            lblYoutube.Location = new Point(0, 0);
            lblDiscord.Location = new Point(w, 0);
            lblVoice.Location = new Point(w * 2, 0);

            // надпись прижимаем к правому краю с небольшим отступом
            if (lblRefresh != null)
                lblRefresh.Location = new Point(statsPanel.Width - 68, 4);
        }

        // ──────────────────────────────────────────────────
        //  Перетаскивание окна
        // ──────────────────────────────────────────────────
        void DragWindow(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
            }
        }

        // ──────────────────────────────────────────────────
        //  Движок
        // ──────────────────────────────────────────────────
        /// <summary>
        /// Убивает все egrsplitcore.exe, кроме того, которым управляем мы.
        /// </summary>
        void KillOrphanEngines()
        {
            try
            {
                int myPid = engine != null && !engine.HasExited
                    ? engine.Id : -1;

                foreach (var p in Process.GetProcessesByName("egrsplitcore"))
                {
                    if (p.Id == myPid) continue;
                    try
                    {
                        p.Kill();
                        p.WaitForExit(2000);
                        AppendLog("убран старый движок PID " + p.Id);
                    }
                    catch { }
                }

                // ждём, пока драйвер освободит хэндл
                if (myPid < 0) Thread.Sleep(400);
            }
            catch { }
        }

        void ToggleEngine()
        {
            if (running) StopEngine();
            else StartEngine();
        }

        void StartEngine()
        {
            if (running) return;

            /*
             * Повторный клик, пока движок поднимается: не глушим и не
             * запускаем второй. Раньше это давало ложное «завершился».
             */
            if (engine != null && !engine.HasExited)
            {
                try
                {
                    TimeSpan age = DateTime.Now - engine.StartTime;
                    if (age.TotalSeconds < 5) return;
                }
                catch { }
            }

            string exe = Path.Combine(appDir, "egrsplitcore.exe");
            if (!File.Exists(exe))
            {
                MessageBox.Show("Не найден egrsplitcore.exe", "EGRESS",
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            /*
             * Без прав администратора драйвер не открыть: движок
             * умирает на WinDivertOpen с кодом 5 (отказано в доступе),
             * а кнопка молча откатывается. Проверяем заранее.
             */
            if (!Program.IsAdmin())
            {
                MessageBox.Show(
                    "Для включения нужны права администратора.\n\n" +
                    "Драйвер WinDivert не открывается без них — движок " +
                    "сразу завершится с ошибкой «отказано в доступе».\n\n" +
                    "Перезапустить EGRESS от имени администратора?",
                    "EGRESS", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                RelaunchAsAdmin();
                return;
            }

            // убираем движки от прошлых запусков, иначе они
            // перехватывают пакеты и лог молчит
            KillOrphanEngines();
            engineStarted = false;
            engineStderr.Clear();
            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = exe;
                psi.Arguments = "--verbose";
                psi.WorkingDirectory = appDir;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.StandardOutputEncoding = Encoding.UTF8;

                engine = new Process();
                engine.StartInfo = psi;
                engine.OutputDataReceived += OnEngineOutput;
                engine.ErrorDataReceived += OnEngineOutput;
                engine.EnableRaisingEvents = true;
                engine.Exited += (s, e) => BeginInvoke(new Action(OnEngineDied));
                engine.Start();

                /*
                 * Привязываем движок к Job Object.
                 *
                 * Зачем: если EGRESS упадёт (или его снимут через
                 * диспетчер задач), процесс egrsplitcore.exe иначе
                 * останется висеть с открытым WinDivert — драйвер
                 * занят, и следующий запуск не может его открыть.
                 * Получается «обход не включается, перезагрузите ПК».
                 *
                 * С Job Object с флагом KILL_ON_JOB_CLOSE Windows
                 * сама убивает движок, когда закрывается наш процесс
                 * или его описатель. Идея из zapret2 (job_object.rs).
                 */
                try { JobObject.Assign(engine); } catch { }

                engine.BeginOutputReadLine();
                engine.BeginErrorReadLine();

                running = true;
                engineStarted = true;
                startedAt = DateTime.Now;
                connectionCount = 0;

                powerBtn.Active = true;
                UpdateTrayIcon();      // иконка в трее сразу становится зелёной

            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось запустить движок:\n" + ex.Message,
                                "EGRESS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void StopEngine()
        {
            running = false;
            engineStarted = false;          // это наш выход, не авария
            if (engine != null)
            {
                try
                {
                    if (!engine.HasExited)
                    {
                        engine.Kill();
                        engine.WaitForExit(2000);
                    }
                    /*
                     * Даём дочитать stderr: при Kill() поток чтения ещё может
                     * не успеть получить строку с причиной, и тогда окно
                     * ошибки показывало «причина неизвестна».
                     */
                    engine.WaitForExit();
                }
                catch { }
                engine = null;
            }
            if (powerBtn != null) powerBtn.Active = false;
            UpdateTrayIcon();
        }

        /*
         * Движок завершился. Раньше здесь только гасилась кнопка —
         * пользователь видел «нажал и не включилось» без причины.
         */
        void OnEngineDied()
        {
            running = false;
            powerBtn.Active = false;
            UpdateTrayIcon();

            /*
             * Выход по нашей команде (ВЫКЛ, остановка перед перезапуском,
             * чистка сирот) — молчим. Ложные срабатывания были из-за того,
             * что флаг ставился уже ПОСЛЕ Kill(), и Exited успевал
             * прийти раньше.
             */
            if (!engineStarted) return;

            int code = 0;
            try { if (engine != null) { engine.Refresh(); code = engine.ExitCode; } }
            catch { code = -1; }

            /*
             * Ненулевой код = авария. Ноль или наше собственное
             * прерывание (чистка сирот из другого окна) — не авария:
             * раньше это давало ложное «движок завершился» сразу
             * после нажатия ВКЛ.
             */
            if (code == 0 || code == -1) return;

            string text = "Движок завершился и обход не работает.\n\n" + EngineDeathText();

            /*
             * При автозапуске окна нет и на экране его нет — модальное
             * сообщение из Load повисло бы в потоке, и программа
             * не дорисовалась бы вовсе. В этом режиме уходим в трей
             * и предупреждаем там.
             */
            if (startHidden)
            {
                if (tray != null)
                {
                    try
                    {
                        tray.BalloonTipTitle = "EGRESS не запустился";
                        tray.BalloonTipText = EngineDeathText();
                        tray.ShowBalloonTip(5000);
                    }
                    catch { }
                }
                return;
            }

            MessageBox.Show(text, "EGRESS", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        /*
         * Текст причины смерти движка — без показа окна.
         * Нужен, чтобы автозапуск мог уйти в трей и предупредить
         * там, а не запирать поток сообщением посреди загрузки.
         */
        string EngineDeathText()
        {
            string why = "";
            string last = "";
            lock (engineStderr)
            {
                // ищем строку с ошибкой; если её нет — берём последнюю строку
                for (int i = engineStderr.Count - 1; i >= 0; i--)
                {
                    string l = engineStderr[i];
                    if (l.Trim().Length == 0) continue;
                    if (last.Length == 0) last = l.Trim();
                    if (l.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        l.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
                    { why = l.Trim(); break; }
                }
            }
            if (why.Length == 0) why = last;

            if (why.Contains("WinDivertOpen failed: 5"))
                return "Движок не запустился: драйвер WinDivert не пустил.\n" +
                       "Откройте EGRESS от имени администратора.";
            if (why.Contains("WinDivertOpen failed: 577"))
                return "Движок не запустился: драйвер WinDivert заблокирован Windows.";
            if (why.Length > 0)
                return "Движок не запустился: " + why;
            return "Движок не запустился. Подробности — в журнале (☰).";
        }

        /*
         * Перезапуск программы от имени администратора.
         * UAC спросит подтверждение; если пользователь откажется,
         * вернётся ошибка 1223 — тогда просто выходим.
         */
        void RelaunchAsAdmin()
        {
            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = Application.ExecutablePath;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                Close();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // отказ в UAC — остаёмся как есть, кнопка просто не включит
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось перезапустить от администратора:\n" + ex.Message,
                                "EGRESS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void OnEngineOutput(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            string line = e.Data;

            /*
             * Ошибки движка идут в stderr — запоминаем их последними,
             * чтобы при смерти показать причину, а не голую кнопку.
             */
            if (sender == engine)
            {
                lock (engineStderr)
                {
                    engineStderr.Add(line);
                    if (engineStderr.Count > 40) engineStderr.RemoveAt(0);
                }
            }

            // считаем соединения
            if (line.Contains("SNI="))
                Interlocked.Increment(ref connectionCount);

            lock (logLines)
            {
                logLines.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + line);
                if (logLines.Count > 5000) logLines.RemoveRange(0, 1000);
            }

            if (logForm != null && !logForm.IsDisposed)
            {
                try
                {
                    logForm.BeginInvoke(new Action(() => AppendLog(line)));
                }
                catch { }
            }
        }

        /*
         * Журнал на диске с ограничением размера.
         *
         * Раньше app.log рос без предела: подбор стратегий пишет туда
         * на каждом запуске, и файл незаметно доходил до десятков
         * мегабайт. Идея из zapret2 (микро-батчинг + cap): держим
         * файл не больше 1 МБ и одну резервную копию.
         */
        const long MaxLogBytes = 1024 * 1024;      // 1 МБ на файл

        void FileLog(string message)
        {
            try
            {
                string dir = Path.Combine(appDir, "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string path = Path.Combine(dir, "app.log");
                string old = Path.Combine(dir, "app.old.log");

                // файл перерос предел — сдвигаем (старая копия стирается)
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                }
                catch { }

                File.AppendAllText(path,
                    DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }

        void AppendLog(string line)
        {
            if (logBox == null || logBox.IsDisposed) return;

            // автопрокрутка только если пользователь внизу
            bool atBottom = logBox.SelectionStart >= logBox.TextLength - 3;

            string clean = line.Replace("[egrsplitcore] ", "").Replace("[egrsplitcore]", "");
            clean = clean.Replace("drop", "").TrimEnd();
            string full = DateTime.Now.ToString("HH:mm:ss") + "  " + clean;
            AppendStyled(full);

            // ограничиваем размер
            if (logBox.TextLength > 400000)
            {
                logBox.Select(0, 60000);
                logBox.SelectedText = "";
            }

            if (atBottom) logBox.ScrollToCaret();

            // обновляем счётчики
            if (logCountLabel != null && !logCountLabel.IsDisposed)
            {
                int n = 0;
                lock (logLines) n = logLines.Count;
                logCountLabel.Text = n + " записей";
                if (logStatusLabel != null && !logStatusLabel.IsDisposed)
                    logStatusLabel.Text = "записей: " + n;
            }
        }

        /// <summary>
        /// Честная проверка сервиса: вердикт по TLS, а не по TCP.
        ///
        /// Почему так. DPI рвёт соединение ПОСЛЕ ClientHello, когда
        /// видит SNI в чёрном списке. TCP при этом устанавливается
        /// нормально. Поэтому проверка «TCP прошёл» ничего не говорит
        /// о блокировке — именно на этом панель раньше врала.
        ///
        /// Возможные исходы:
        ///   "OK"       — TLS-рукопожатие прошло, сервис работает
        ///   "blocked"  — TCP есть, но TLS оборван (DPI или отказ сервера)
        ///   "noTCP"    — TCP не установился (блок по IP)
        ///   "unknown"  — TLS невозможен ЛОКАЛЬНО (нет SSL, нет корней):
        ///                это не блокировка, судить нельзя
        /// </summary>
        static string CheckServiceTls(string host, out int ms)
        {
            ms = -1;
            var sw = Stopwatch.StartNew();
            System.Net.Sockets.TcpClient tcp = null;
            try
            {
                tcp = new System.Net.Sockets.TcpClient();
                var task = tcp.ConnectAsync(host, 443);

                if (!task.Wait(3000))
                {
                    try { tcp.Close(); } catch { }
                    return "noTCP";
                }
                if (!tcp.Connected) return "noTCP";

                int tcpMs = (int)sw.ElapsedMilliseconds;

                try
                {
                    using (var ssl = new System.Net.Security.SslStream(
                        tcp.GetStream(), false, (a, b, c, d) => true))
                    {
                        var auth = ssl.AuthenticateAsClientAsync(host, null,
                            System.Security.Authentication.SslProtocols.Tls12, false);

                        if (!auth.Wait(4000))
                            return "blocked";   // рукопожатие зависло

                        sw.Stop();
                        ms = (int)sw.ElapsedMilliseconds;
                        return "OK";
                    }
                }
                catch (System.Security.Authentication.AuthenticationException)
                {
                    /*
                     * Сертификат/протокол не сошлись, но TLS-сессия
                     * установилась — сервер ответил, значит не блокировка.
                     */
                    ms = (int)Math.Max(sw.ElapsedMilliseconds, tcpMs);
                    return "OK";
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // локально нет криптопровайдера — судить не можем
                    return "unknown";
                }
                catch (System.IO.IOException)
                {
                    // соединение оборвано посреди рукопожатия — DPI
                    return "blocked";
                }
                catch
                {
                    return "unknown";
                }
            }
            catch (System.Net.Sockets.SocketException)
            {
                return "noTCP";
            }
            catch
            {
                return "noTCP";
            }
            finally
            {
                if (tcp != null) { try { tcp.Close(); } catch { } }
            }
        }

        // ──────────────────────────────────────────────────
        //  Статистика
        // ──────────────────────────────────────────────────
        void UpdateStats()
        {
            if (running && startedAt != default(DateTime))
            {
                var t = DateTime.Now - startedAt;
                powerBtn.TimeText = string.Format("{0}:{1:00}", (int)t.TotalMinutes, t.Seconds);
            }
            else
            {
                powerBtn.TimeText = "0:00";
            }
        }

        // ──────────────────────────────────────────────────
        //  Статус сервисов (нижняя панель)
        // ──────────────────────────────────────────────────
        /*
         * Проверка НЕ автоматическая: сеть дёргается только когда
         * пользователь нажал «Обновить» на панели.
         *   YouTube  — www.youtube.com
         *   Discord  — gateway.discord.gg (то, что нужно для входа)
         *   голос    — UDP-проба к Discord-медиа, замер ответа
         *
         * Пока обход выключен или тест не запускали — прочерки.
         */
        volatile bool statusBusy = false;

        void ResetServiceLabels()
        {
            Action<Label> set = (l) =>
            {
                if (l == null || l.IsDisposed) return;
                l.Text = "—\n" + Caption(l);
                l.ForeColor = C.Dim;
            };
            set(lblYoutube);
            set(lblDiscord);
            set(lblVoice);
        }

        static string Caption(Label l)
        {
            int nl = l.Text.IndexOf('\n');
            return nl >= 0 ? l.Text.Substring(nl + 1) : l.Text;
        }

        void RefreshServiceStatus()
        {
            var th = new Thread(() =>
            {
                int msYt, msDc, msTorrent;
                string yt = CheckServiceTls("www.youtube.com", out msYt);
                string dc = CheckServiceTls("gateway.discord.gg", out msDc);
                string voice = CheckDiscordVoice(out msTorrent);

                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        /*
                         * У каждого сервиса своё время отклика.
                         * значок — доступность, число — задержка в мс.
                         */
                        SetServiceMs(lblYoutube, yt, msYt);
                        SetServiceMs(lblDiscord, dc, msDc);

                        if (lblVoice != null && !lblVoice.IsDisposed)
                        {
                            SetServiceMs(lblVoice, voice, msTorrent);
                        }

                        if (lblRefresh != null && !lblRefresh.IsDisposed)
                        {
                            lblRefresh.Text = "Обновить";
                            lblRefresh.ForeColor = C.Dim;
                        }
                    }));
                }
                catch { }
                finally { statusBusy = false; }
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>Цвет по задержке: зелёный/жёлтый/красный.</summary>
        static Color SpeedColor(int ms)
        {
            if (ms <= 0) return C.Dim;
            return ms < 500 ? C.Green : ms < 1500 ? C.Yellow : C.Red;
        }

        /// <summary>Ставит значок и время по результату честной проверки.</summary>
        static void SetServiceMs(Label l, string state, int ms)
        {
            if (l == null || l.IsDisposed) return;

            /*
             * OK      — TLS прошёл: ✓ и время, цвет по задержке
             * blocked — TCP есть, TLS оборван: ✗ «блок»
             * noTCP   — соединения нет: ✗ «—»
             * unknown — локально нет SSL: ? «?»
             */
            switch (state)
            {
                case "OK":
                    l.Text = "✓ " + ms + " мс\n" + Caption(l);
                    l.ForeColor = SpeedColor(ms);
                    break;
                case "blocked":
                    l.Text = "✗ блок\n" + Caption(l);
                    l.ForeColor = C.Red;
                    break;
                case "unknown":
                    l.Text = "? —\n" + Caption(l);
                    l.ForeColor = C.Yellow;
                    break;
                default:
                    l.Text = "✗ —\n" + Caption(l);
                    l.ForeColor = C.Red;
                    break;
            }
        }

        static void SetService(Label l, string val, bool ok)
        {
            if (l == null || l.IsDisposed) return;
            l.Text = val + "\n" + Caption(l);
            l.ForeColor = ok ? C.Green : C.Red;
        }

        /// <summary>«OK  230 мс» -> «230»; иначе «—».</summary>
        static string ExtractMs(string st)
        {
            if (!st.StartsWith("OK")) return "—";
            var m = System.Text.RegularExpressions.Regex.Match(st, "(\\d+)\\s*мс");
            return m.Success ? m.Groups[1].Value : "—";
        }

        /// <summary>
        /// Голос Discord.
        ///
        /// Голос идёт по UDP, но конкретный медиа-сервер выдаётся
        /// при подключении к каналу — заранее его не узнать.
        /// Раньше проверялся несуществующий домен eu.discord.media,
        /// из-за чего индикатор ВСЕГДА показывал ✗.
        ///
        /// Теперь проверяем то, что реально доступно и отвечает:
        ///   discord.media — медиа-CDN Discord (TCP 443)
        /// и, если удалось, UDP-пробу STUN на его же адрес.
        /// </summary>
        static string CheckDiscordVoice(out int ms)
        {
            ms = -1;

            /*
             * Честный вердикт: голос считается доступным, только если
             * TLS до медиа-домена прошёл. Если DPI режет — вернём
             * статус как есть («blocked» / «noTCP»).
             */
            int msTcp;
            string tcp = CheckServiceTls("discord.media", out msTcp);
            if (tcp != "OK") return tcp;
            ms = msTcp;

            // 2) дополнительно: UDP-проба STUN на тот же адрес
            try
            {
                var addrs = System.Net.Dns.GetHostAddresses("discord.media");
                foreach (var a in addrs)
                {
                    if (a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        using (var udp = new System.Net.Sockets.UdpClient())
                        {
                            udp.Client.ReceiveTimeout = 2500;
                            udp.Connect(a, 19294);
                            // минимальный STUN binding request
                            byte[] req = new byte[20];
                            req[0] = 0x00; req[1] = 0x01;               // Binding Request
                            req[2] = 0x00; req[3] = 0x00;               // length 0
                            req[4] = 0x21; req[5] = 0x12;
                            req[6] = 0xA4; req[7] = 0x42;               // magic cookie
                            for (int i = 8; i < 20; i++) req[i] = (byte)(i * 7 + 13);

                            udp.Send(req, req.Length);
                            System.Net.IPEndPoint ep = null;
                            bool got = false;
                            var t = new Thread(() =>
                            {
                                try
                                {
                                    ep = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                                    udp.Receive(ref ep);
                                    got = true;
                                }
                                catch { }
                            });
                            t.IsBackground = true;
                            t.Start();
                            if (t.Join(2500) && got)
                            {
                                sw.Stop();
                                ms = (int)sw.ElapsedMilliseconds;
                                return "OK";
                            }
                            // UDP-проба не прошла — не беда:
                            // медиа-домен уже ответил по TCP
                            return "OK";
                        }
                    }
                    catch { }
                }
                return "OK";
            }
            catch { return "OK"; }
        }

        // ──────────────────────────────────────────────────
        //  Окна
        // ──────────────────────────────────────────────────
        void OpenSettings()
        {
            if (settingsForm != null && !settingsForm.IsDisposed)
            {
                settingsForm.Activate();
                return;
            }
            settingsForm = new SettingsForm(appDir);
            settingsForm.Show(this);
        }

        void OpenLogs()
        {
            if (logForm != null && !logForm.IsDisposed)
            {
                logForm.Activate();
                return;
            }

            logForm = new Form();
            logForm.Text = "EGRESS — Логи";
            logForm.Size = new Size(820, 560);
            logForm.MinimumSize = new Size(600, 400);
            logForm.StartPosition = FormStartPosition.CenterParent;
            logForm.BackColor = C.Bg;
            logForm.ForeColor = C.Fg;
            logForm.Font = new Font("Segoe UI", 9f);
            logForm.Icon = this.Icon;

            /*
             * Своя тёмная шапка — как у главного окна и настроек.
             * Системный белый заголовок выбивался из оформления.
             */
            logForm.FormBorderStyle = FormBorderStyle.None;
            var lf = logForm;

            var titleBar2 = new Panel();
            titleBar2.Dock = DockStyle.Top;
            titleBar2.Height = 40;
            titleBar2.BackColor = C.Bg2;
            titleBar2.Paint += (s, e) =>
            {
                using (var pen = new Pen(C.Line))
                    e.Graphics.DrawLine(pen, 0, 39, titleBar2.Width, 39);
            };
            titleBar2.MouseDown += DragLogStart;
            titleBar2.MouseMove += DragLogMove;
            titleBar2.MouseUp += DragLogEnd;

            var logo2 = new Label();
            logo2.Text = "E";
            logo2.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            logo2.ForeColor = Color.White;
            logo2.BackColor = C.Red;
            logo2.TextAlign = ContentAlignment.MiddleCenter;
            logo2.Size = new Size(26, 26);
            logo2.Location = new Point(12, 7);
            logo2.MouseDown += DragLogStart;
            logo2.MouseMove += DragLogMove;
            logo2.MouseUp += DragLogEnd;
            titleBar2.Controls.Add(logo2);

            var titleLbl = new Label();
            titleLbl.Text = "EGRESS — Логи";
            titleLbl.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            titleLbl.ForeColor = C.Fg;
            titleLbl.AutoSize = true;
            titleLbl.Location = new Point(46, 12);
            titleLbl.MouseDown += DragLogStart;
            titleLbl.MouseMove += DragLogMove;
            titleLbl.MouseUp += DragLogEnd;
            titleBar2.Controls.Add(titleLbl);

            var lcMin = LogTitleButton("—");
            lcMin.Click += (s, e) => lf.WindowState = FormWindowState.Minimized;
            var lcMax = LogTitleButton("□");
            lcMax.Click += (s, e) =>
            {
                lf.WindowState = lf.WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal : FormWindowState.Maximized;
            };
            var lcClose = LogTitleButton("✕");
            lcClose.Click += (s, e) => lf.Close();
            titleBar2.Controls.Add(lcClose);
            titleBar2.Controls.Add(lcMax);
            titleBar2.Controls.Add(lcMin);

            titleBar2.Resize += (s, e) =>
            {
                int right = titleBar2.Width - 8;
                foreach (Control c in new Control[] { lcClose, lcMax, lcMin })
                {
                    c.Location = new Point(right - 32, 4);
                    right -= 34;
                }
            };
            lcClose.Location = new Point(titleBar2.Width - 40, 4);

            /*
             * ПОРЯДОК DOCK ВАЖЕН.
             *
             * WinForms кладёт Dock=Top контролы в обратном порядке
             * добавления: последний добавленный оказывается выше.
             * Шапка должна быть САМОЙ ВЕРХНЕЙ, поэтому её добавляем
             * последней. Раньше шапку добавляли здесь, а панель
             * инструментов ниже — и панель оказывалась над шапкой.
             */

            // ── панель кнопок сверху ──
            var bar = new Panel();
            bar.Dock = DockStyle.Top;
            bar.Height = 46;
            bar.BackColor = C.Bg2;
            bar.Padding = new Padding(12, 7, 12, 7);
            logForm.Controls.Add(bar);
            
            /*
             * Шапку добавляем ПОСЛЕДНЕЙ среди Dock=Top — только тогда
             * она окажется самой верхней полосой окна.
             */
            logForm.Controls.Add(titleBar2);

            var title = new Label();
            title.Text = "Журнал соединений";
            title.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            title.ForeColor = C.Fg;
            title.AutoSize = true;
            title.Location = new Point(12, 13);
            bar.Controls.Add(title);

            logCountLabel = new Label();
            var countLabel = logCountLabel;
            countLabel.Text = "0";
            countLabel.Font = new Font("Segoe UI", 8.5f);
            countLabel.ForeColor = C.Dim;
            countLabel.AutoSize = true;
            countLabel.Location = new Point(160, 15);
            bar.Controls.Add(countLabel);

            // кнопки справа
            var btnCopy = MakeLogButton("копировать", C.Fg);
            btnCopy.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnCopy.Click += (s, e) =>
            {
                try
                {
                    if (logBox.TextLength > 0)
                    {
                        Clipboard.SetText(logBox.Text);
                        btnCopy.Text = "скопировано";
                        var t = new System.Windows.Forms.Timer();
                        t.Interval = 1400;
                        t.Tick += (a, b) =>
                        {
                            btnCopy.Text = "копировать";
                            t.Stop(); t.Dispose();
                        };
                        t.Start();
                    }
                }
                catch { }
            };

            var btnClear = MakeLogButton("очистить", C.Dim);
            btnClear.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClear.Click += (s, e) =>
            {
                logBox.Clear();
                lock (logLines) logLines.Clear();
                countLabel.Text = "0";
            };

            var btnSave = MakeLogButton("сохранить", C.Dim);
            btnSave.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnSave.Click += (s, e) =>
            {
                var dlg = new SaveFileDialog();
                dlg.Filter = "Текстовый файл (*.txt)|*.txt";
                dlg.FileName = "egress-log-" +
                    DateTime.Now.ToString("yyyy-MM-dd-HHmm") + ".txt";
                if (dlg.ShowDialog(logForm) == DialogResult.OK)
                {
                    try { File.WriteAllText(dlg.FileName, logBox.Text, Encoding.UTF8); }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Не удалось сохранить:\n" + ex.Message,
                            "EGRESS", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
            };

            bar.Controls.Add(btnCopy);
            bar.Controls.Add(btnClear);
            bar.Controls.Add(btnSave);

            // расставляем кнопки справа
            Action placeButtons = () =>
            {
                int right = bar.ClientSize.Width - 12;
                btnCopy.Location = new Point(right - btnCopy.Width, 8);
                right -= btnCopy.Width + 8;
                btnClear.Location = new Point(right - btnClear.Width, 8);
                right -= btnClear.Width + 8;
                btnSave.Location = new Point(right - btnSave.Width, 8);
            };

            bar.Resize += (s, e) => placeButtons();
            logForm.Shown += (s, e) => placeButtons();
            placeButtons();

            /*
             * Без системной рамки окно нельзя растянуть мышью.
             * Ловим WM_NCHITTEST на уровне формы логов.
             */
            ApplyEdgeResize(logForm);

            // ── поле лога ──
            logBox = new RichTextBox();
            logBox.Dock = DockStyle.Fill;
            logBox.BackColor = C.Bg;
            logBox.ForeColor = C.Fg;
            logBox.BorderStyle = BorderStyle.None;
            logBox.ReadOnly = true;
            logBox.Font = new Font("Consolas", 9.5f);
            logBox.WordWrap = true;
            logBox.DetectUrls = false;
            logBox.HideSelection = false;
            logBox.Margin = new Padding(0);

            // внутренние отступы
            var pad = new Panel();
            pad.Dock = DockStyle.Fill;
            pad.BackColor = C.Bg;
            pad.Padding = new Padding(14, 10, 8, 10);
            pad.Controls.Add(logBox);
            logForm.Controls.Add(pad);

            // ── строка состояния снизу ──
            var status = new Panel();
            status.Dock = DockStyle.Bottom;
            status.Height = 28;
            status.BackColor = C.Bg2;
            logForm.Controls.Add(status);

            logStatusLabel = new Label();
            var statusText = logStatusLabel;
            statusText.Text = "готов";
            statusText.Font = new Font("Segoe UI", 8.5f);
            statusText.ForeColor = C.Dim;
            statusText.AutoSize = true;
            statusText.Location = new Point(12, 6);
            status.Controls.Add(statusText);

            // ── заполняем историей ──
            lock (logLines)
            {
                foreach (var l in logLines)
                    AppendStyled(l);
            }
            UpdateLogCount(countLabel, statusText);

            logForm.Show(this);
        }

        Button MakeLogButton(string text, Color fg)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(96, 28);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = C.Line;
            b.BackColor = C.Bg3;
            b.ForeColor = fg;
            b.Font = new Font("Segoe UI", 8.5f);
            b.Cursor = Cursors.Hand;
            b.TabStop = false;
            b.MouseEnter += (s, e) => b.BackColor = C.Bg4;
            b.MouseLeave += (s, e) => b.BackColor = C.Bg3;
            return b;
        }

        void UpdateLogCount(Label count, Label status)
        {
            int n = 0;
            lock (logLines) n = logLines.Count;
            if (count != null) count.Text = n + " записей";
            if (status != null) status.Text = "записей: " + n;
        }

        /// <summary>Добавляет строку с цветовой подсветкой.</summary>
        void AppendStyled(string line)
        {
            if (logBox == null || logBox.IsDisposed) return;

            Color col = C.Dim;
            if (line.Contains("SNI=")) col = C.Fg;
            else if (line.Contains("ошибк") || line.Contains("ОШИБК")) col = C.Red;
            else if (line.Contains("загружен") || line.Contains("загружено")) col = C.Green;

            logBox.SelectionStart = logBox.TextLength;
            logBox.SelectionLength = 0;
            logBox.SelectionColor = col;
            logBox.AppendText(line + "\n");
            logBox.SelectionColor = logBox.ForeColor;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutContent();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            /*
             * Закрытие окна сворачивает в трей, а не завершает программу —
             * иначе автозапуск терял бы смысл: движок остался бы без
             * управления, и вернуться к нему было бы нечем.
             *
             * Полный выход — только через трей («Выход»).
             */
            if (!exiting && e.CloseReason == CloseReason.UserClosing && tray != null)
            {
                e.Cancel = true;
                HideToTray(false);
                return;
            }

            // реальное закрытие: убираем иконку, иначе она висит в трее
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                tray = null;
            }
            base.OnFormClosing(e);
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Кнопка питания
    // ══════════════════════════════════════════════════════════
    class PowerButton : Control
    {
        bool active = false;
        string timeText = "0:00";

        // анимация
        System.Windows.Forms.Timer animTimer;
        float pulse = 0f;           // фаза пульсации 0..1
        float glowLevel = 0f;       // плавное появление свечения 0..1
        float targetGlow = 0f;
        float pressScale = 1f;      // сжатие при нажатии

        public bool Active
        {
            get { return active; }
            set
            {
                active = value;
                targetGlow = value ? 1f : 0f;
                Invalidate();
            }
        }

        public string TimeText
        {
            get { return timeText; }
            set { timeText = value; Invalidate(); }
        }

        public PowerButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = C.Bg;
            Cursor = Cursors.Hand;
            Size = new Size(220, 220);

            // анимация: 30 кадров в секунду
            animTimer = new System.Windows.Forms.Timer();
            animTimer.Interval = 33;
            animTimer.Tick += (s, e) => Tick();
            animTimer.Start();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using (var bg = new SolidBrush(BackColor))
                g.FillRectangle(bg, ClientRectangle);

            float scale = pressScale;
            float wave = active ? (float)(Math.Sin(pulse * Math.PI * 2) * 0.5 + 0.5) : 0f;
            Color accent = BlendColor(C.Red, C.Green, glowLevel);
            Color faint = Color.FromArgb(70, accent);
            Color veryFaint = Color.FromArgb(35, accent);

            int cx = Width / 2;
            int cy = Height / 2;
            int baseR = (int)((Width / 2 - 24) * scale);

            // ═══ 1. ВНЕШНИЕ ОРБИТАЛЬНЫЕ ДУГИ ═══
            // вращаются при включении
            float rot1 = active ? pulse * 360f : 0f;
            float rot2 = active ? -pulse * 240f : 0f;

            int r1 = baseR;
            using (var pen = new Pen(faint, 2f))
            {
                var rect = new Rectangle(cx - r1, cy - r1, r1 * 2, r1 * 2);
                // 4 дуги по 60°
                for (int i = 0; i < 4; i++)
                    g.DrawArc(pen, rect, rot1 + i * 90f + 15f, 55f);
            }

            int r2 = baseR - 10;
            using (var pen = new Pen(veryFaint, 2f))
            {
                var rect = new Rectangle(cx - r2, cy - r2, r2 * 2, r2 * 2);
                for (int i = 0; i < 3; i++)
                    g.DrawArc(pen, rect, rot2 + i * 120f + 20f, 70f);
            }

            // ═══ 2. ШКАЛА-РИСКИ ═══
            int rTicks = baseR - 22;
            float tickAlpha = active ? (0.35f + 0.25f * wave) : 0.25f;
            using (var pen = new Pen(Color.FromArgb((int)(255 * tickAlpha), accent), 1.5f))
            {
                for (int i = 0; i < 72; i++)
                {
                    float a = (float)(i * Math.PI * 2 / 72);
                    bool major = (i % 6 == 0);
                    int len = major ? 9 : 5;
                    float x1 = cx + (float)Math.Cos(a) * (rTicks - len);
                    float y1 = cy + (float)Math.Sin(a) * (rTicks - len);
                    float x2 = cx + (float)Math.Cos(a) * rTicks;
                    float y2 = cy + (float)Math.Sin(a) * rTicks;
                    g.DrawLine(pen, x1, y1, x2, y2);
                }
            }

            // ═══ 3. СВЕЧЕНИЕ ═══
            int rMain = baseR - 40;
            int glowInt = (int)(glowLevel * 7);
            for (int i = glowInt; i >= 1; i--)
            {
                int alpha = (int)((2 + i * 3) * (0.6f + 0.4f * wave));
                if (alpha > 55) alpha = 55;
                if (alpha < 1) continue;
                using (var glow = new Pen(Color.FromArgb(alpha, accent), i * 2f))
                {
                    var r = new Rectangle(cx - rMain - i, cy - rMain - i,
                                          (rMain + i) * 2, (rMain + i) * 2);
                    g.DrawEllipse(glow, r);
                }
            }

            // ═══ 4. ЗАЛИВКА КРУГА ═══
            var mainRect = new Rectangle(cx - rMain, cy - rMain, rMain * 2, rMain * 2);
            Color fillTop = active
                ? Color.FromArgb(26, 52, 40)
                : Color.FromArgb(52, 26, 26);
            using (var path = new GraphicsPath())
            {
                path.AddEllipse(mainRect);
                using (var brush = new LinearGradientBrush(mainRect, fillTop, C.Bg, 70f))
                    g.FillPath(brush, path);
            }

            // ═══ 5. ОСНОВНОЕ КОЛЬЦО ═══
            float ringW = 3.5f + glowLevel * 1.5f + wave * 1f;
            using (var pen = new Pen(accent, ringW))
                g.DrawEllipse(pen, mainRect);

            // тонкое внутреннее кольцо
            var innerRect = new Rectangle(cx - rMain + 9, cy - rMain + 9,
                                          (rMain - 9) * 2, (rMain - 9) * 2);
            using (var pen = new Pen(veryFaint, 1f))
                g.DrawEllipse(pen, innerRect);

            // ═══ 6. ТЕКСТ ═══
            var sf = new StringFormat();
            sf.Alignment = StringAlignment.Center;
            sf.LineAlignment = StringAlignment.Center;

            // ═══ ИКОНКА ПИТАНИЯ ═══
            int iconSize = 54;
            int iconY = cy - iconSize / 2 - 14;
            DrawPowerIcon(g, cx, iconY, iconSize, accent, active);

            // ═══ ВРЕМЯ ═══
            using (var f2 = new Font("Segoe UI", 15f))
            using (var b2 = new SolidBrush(Color.FromArgb(210, accent)))
            {
                g.DrawString(timeText, f2, b2,
                    new Rectangle(0, iconY + iconSize + 4, Width, 26), sf);
            }
        }

        /// <summary>Значок питания: круг с разрывом сверху + вертикальная черта.</summary>
        static void DrawPowerIcon(Graphics g, int cx, int top, int size,
                                  Color color, bool on)
        {
            float cxF = cx;
            float cyF = top + size / 2f;
            float r = size / 2f - 4;

            var rect = new RectangleF(cxF - r, cyF - r, r * 2, r * 2);

            // кольцо с разрывом сверху (от -55° до 235°)
            using (var pen = new Pen(color, size * 0.11f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                // StartAngle измеряется от 3 часов по часовой
                g.DrawArc(pen, rect, -55f, 290f);
            }

            // вертикальная черта сверху
            float lineW = size * 0.11f;
            float lineTop = cyF - r * 1.02f;
            float lineBot = cyF - r * 0.15f;
            using (var pen = new Pen(color, lineW))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, cxF, lineTop, cxF, lineBot);
            }

            // при включении — точка в центре
            if (on)
            {
                float dotR = size * 0.06f;
                using (var b = new SolidBrush(Color.FromArgb(120, color)))
                    g.FillEllipse(b, cxF - dotR, cyF - dotR, dotR * 2, dotR * 2);
            }
        }

        static Color BlendColor(Color from, Color to, float t)
        {
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            return Color.FromArgb(
                (int)(from.R + (to.R - from.R) * t),
                (int)(from.G + (to.G - from.G) * t),
                (int)(from.B + (to.B - from.B) * t));
        }

        void Tick()
        {
            bool need = false;

            // пульсация — только когда включено
            if (active)
            {
                pulse += 0.022f;
                if (pulse > 1f) pulse -= 1f;
                need = true;
            }

            // плавное свечение
            if (Math.Abs(glowLevel - targetGlow) > 0.01f)
            {
                glowLevel += (targetGlow - glowLevel) * 0.18f;
                need = true;
            }
            else if (glowLevel != targetGlow)
            {
                glowLevel = targetGlow;
                need = true;
            }

            // сжатие при нажатии
            if (Math.Abs(pressScale - 1f) > 0.005f)
            {
                pressScale += (1f - pressScale) * 0.25f;
                need = true;
            }
            else if (pressScale != 1f)
            {
                pressScale = 1f;
                need = true;
            }

            if (need) Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            pressScale = 0.94f;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            pressScale = 1f;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            Invalidate();
        }
    }


    // ══════════════════════════════════════════════════════════
    //  Современная кнопка
    // ══════════════════════════════════════════════════════════
    class FlatButton : Control
    {
        public bool Primary = false;
        bool hover = false;
        bool down = false;

        public FlatButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = C.Bg;
            Cursor = Cursors.Hand;
            Size = new Size(120, 34);
            Font = new Font("Segoe UI", 9f);
            ForeColor = C.Fg;
            Text = "кнопка";
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            Invalidate();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hover = true; Invalidate();
        }
        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = false; down = false; Invalidate();
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            down = true; Invalidate();
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            down = false; Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Color bg, fg;
            if (Primary)
            {
                bg = down ? Color.FromArgb(200, 48, 48)
                          : (hover ? Color.FromArgb(245, 75, 75) : C.Red);
                fg = Color.White;
            }
            else
            {
                bg = down ? C.Bg4 : (hover ? C.Bg4 : C.Bg3);
                fg = hover ? C.Fg : Color.FromArgb(220, C.Fg);
            }

            var rc = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = RR(rc, 6))
            {
                using (var b = new SolidBrush(bg))
                    g.FillPath(b, path);

                if (!Primary)
                    using (var p = new Pen(C.Line, 1f))
                        g.DrawPath(p, path);
            }

            using (var f = new Font(Font.FontFamily, Font.Size, Font.Style))
            using (var b = new SolidBrush(fg))
            using (var sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(Text, f, b, rc, sf);
            }
        }

        internal static GraphicsPath RR(Rectangle r, int rad)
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


    // ══════════════════════════════════════════════════════════
    //  Поле ввода с рамкой
    // ══════════════════════════════════════════════════════════
    class NiceBox : Panel
    {
        public TextBox Inner;
        bool focus = false;
        bool hover = false;

        public NiceBox(bool multiline)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = C.Bg;

            Inner = new TextBox();
            Inner.BorderStyle = BorderStyle.None;
            Inner.BackColor = C.Bg3;
            Inner.ForeColor = C.Fg;
            Inner.Font = new Font("Consolas", 10f);
            Inner.Multiline = multiline;
            if (multiline)
            {
                Inner.ScrollBars = ScrollBars.Vertical;
                Inner.AcceptsReturn = true;
            }
            Controls.Add(Inner);

            Inner.GotFocus += (s, e) => { focus = true; Invalidate(); };
            Inner.LostFocus += (s, e) => { focus = false; Invalidate(); };
            Inner.MouseEnter += (s, e) => { hover = true; Invalidate(); };
            Inner.MouseLeave += (s, e) => { hover = false; Invalidate(); };
        }

        public override string Text
        {
            get { return Inner.Text; }
            set { Inner.Text = value; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutInner();
        }

        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            LayoutInner();
        }

        void LayoutInner()
        {
            if (Inner == null) return;
            int pad = 9;
            // у многострочного поля верхний отступ больше —
            // иначе первая строка прилипает к рамке
            int top = Inner.Multiline ? pad + 3 : pad + 2;
            Inner.Bounds = new Rectangle(pad, top,
                Math.Max(10, Width - pad * 2),
                Math.Max(10, Height - top - pad));
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var b = new SolidBrush(C.Bg))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var rc = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = FlatButton.RR(rc, 6))
            {
                using (var b = new SolidBrush(C.Bg3))
                    g.FillPath(b, path);

                Color bc = focus ? C.Red : (hover ? C.Dim : C.Line);
                float bw = focus ? 1.6f : 1f;

                using (var p = new Pen(bc, bw))
                    g.DrawPath(p, path);
            }
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Карточка
    // ══════════════════════════════════════════════════════════
    class CardPanel : Panel
    {
        public CardPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = C.Bg;
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var b = new SolidBrush(C.Bg))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rc = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = FlatButton.RR(rc, 10))
            {
                using (var b = new SolidBrush(C.Bg2))
                    g.FillPath(b, path);
                using (var p = new Pen(C.Line, 1f))
                    g.DrawPath(p, path);
            }
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Поле ввода в стиле приложения
    // ══════════════════════════════════════════════════════════
    /// <summary>
    /// Выпадающий список в оформлении EGRESS.
    ///
    /// Обычный ComboBox рисует Windows: светлая рамка, белый
    /// выпадающий список, серый треугольник. На тёмном фоне это
    /// выглядело чужеродно. Здесь всё рисуется вручную:
    /// тёмный фон, тонкая рамка, свой треугольник, а выпадающая
    /// часть — через DrawItem.
    /// </summary>
    class DarkCombo : ComboBox
    {
        public DarkCombo()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = 20;
            FlatStyle = FlatStyle.Flat;
            BackColor = C.Bg3;
            ForeColor = C.Fg;
            Font = new Font("Segoe UI", 9f);
            Height = 26;
        }

        /*
         * Стрелка рисуется поверх, а сам ComboBox остаётся
         * системным — так выпадающий список ведёт себя правильно
         * (открывается под полем и не ломает раскладку).
         *
         * Раньше стояли UserPaint + AllPaintingInWmPaint +
         * OptimizedDoubleBuffer: ComboBox переставал правильно
         * позиционировать список, и он открывался поверх соседних
         * элементов — прямо на строке автозапуска.
         */
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0)
            {
                // пустая область самого поля
                using (var b = new SolidBrush(C.Bg3))
                    e.Graphics.FillRectangle(b, e.Bounds);
                return;
            }

            var g = e.Graphics;
            bool sel = (e.State & DrawItemState.Selected) != 0;

            using (var b = new SolidBrush(sel ? C.Bg4 : C.Bg3))
                g.FillRectangle(b, e.Bounds);

            using (var b = new SolidBrush(C.Fg))
            using (var sf = new StringFormat())
            {
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString(Items[e.Index].ToString(), Font, b,
                    new RectangleF(e.Bounds.X + 6, e.Bounds.Y,
                                   e.Bounds.Width - 10, e.Bounds.Height), sf);
            }
        }
    }

    /// <summary>
    /// Флажок в оформлении EGRESS: свой квадрат с галочкой
    /// вместо системного светлого.
    /// </summary>
    class DarkCheck : CheckBox
    {
        public DarkCheck()
        {
            SetStyle(ControlStyles.UserPaint |
                     ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            ForeColor = C.Fg;
            BackColor = Color.Transparent;
            Font = new Font("Segoe UI", 9f);
            AutoSize = false;
            Height = 22;
            Width = 240;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;

            /*
             * Стираем свою область фоном родителя.
             *
             * Без этого при перерисовке (наведение, смена состояния)
             * старый текст оставался под новым — на скриншоте
             * «задача создана» и подсказка накладывались друг на
             * друга. BackColor=Transparent в WinForms не очищает
             * область сам, нужно залить вручную.
             */
            Color parentBg = Parent != null ? Parent.BackColor : C.Bg;
            using (var b = new SolidBrush(parentBg))
                g.FillRectangle(b, ClientRectangle);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int box = 14;
            int by = (Height - box) / 2;
            var rc = new Rectangle(1, by, box, box);

            // фон квадрата
            using (var b = new SolidBrush(Checked ? C.Red : C.Bg3))
                g.FillRectangle(b, rc);

            // рамка
            using (var p = new Pen(Checked ? C.Red : C.Line, 1f))
                g.DrawRectangle(p, rc);

            // галочка
            if (Checked)
            {
                using (var p = new Pen(Color.White, 1.8f))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    g.DrawLines(p, new[]
                    {
                        new Point(rc.X + 3, rc.Y + 7),
                        new Point(rc.X + 6, rc.Y + 10),
                        new Point(rc.X + 11, rc.Y + 3)
                    });
                }
            }

            // текст
            using (var b = new SolidBrush(Enabled ? ForeColor : C.Dim))
                g.DrawString(Text, Font, b,
                    new PointF(rc.Right + 7, (Height - Font.Height) / 2f + 1));
        }

        protected override void OnCheckedChanged(EventArgs e)
        {
            base.OnCheckedChanged(e);
            Invalidate();
        }
    }

    class DarkBox : Control
    {
        public string Value = "";
        bool hover = false;

        public DarkBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint, true);
            BackColor = C.Bg;
            Font = new Font("Segoe UI", 9.5f);
            ForeColor = C.Fg;
            Size = new Size(240, 34);
            Cursor = Cursors.IBeam;
        }

        protected override void OnMouseEnter(EventArgs e)
        { base.OnMouseEnter(e); hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e)
        { base.OnMouseLeave(e); hover = false; Invalidate(); }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var b = new SolidBrush(C.Bg))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rc = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = FlatButton.RR(rc, 6))
            {
                using (var b = new SolidBrush(C.Bg3))
                    g.FillPath(b, path);
                using (var p = new Pen(hover ? C.Dim : C.Line, 1f))
                    g.DrawPath(p, path);
            }
            using (var b = new SolidBrush(ForeColor))
            using (var sf = new StringFormat())
            {
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString(Value, Font, b, new Rectangle(12, 0, Width - 24, Height), sf);
            }
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Панель статистики
    // ══════════════════════════════════════════════════════════
    class StatsPanel : Panel
    {
        public StatsPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = C.Bg;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // фон родителя (окна)
            using (var b = new SolidBrush(BackColor))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);

            // фон панели
            using (var path = RoundRect(rect, 10))
            using (var brush = new SolidBrush(C.Bg2))
                g.FillPath(brush, path);

            // рамка
            using (var path = RoundRect(rect, 10))
            using (var pen = new Pen(C.Line, 1f))
                g.DrawPath(pen, path);

            // разделители между колонками
            int w = Width / 3;
            using (var pen = new Pen(Color.FromArgb(50, C.Line), 1f))
            {
                g.DrawLine(pen, w, 12, w, Height - 12);
                g.DrawLine(pen, w * 2, 12, w * 2, Height - 12);
            }
        }

        static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Настройки
    // ══════════════════════════════════════════════════════════
    class SettingsForm : Form
    {
        string appDir;
        Panel body;
        Panel flow;
        NavPanel nav;
        FlatButton fixBtn;
        bool fixWired = false;
        int currentSection = 0;

        /*
         * Разделы по смыслу:
         *   Обход       — фейковый SNI, автозапуск
         *   Сеть        — DNS/DoH, hosts, сертификаты
         *   Стратегии   — правила по доменам
         *   Сервисы, Диагностика, Списки, Подбор
         *   Программа   — версия, папка, сброс настроек
         */
        static readonly string[] Sections = {
            "Обход", "Сеть", "Стратегии", "Сервисы", "Диагностика",
            "Списки", "Подбор", "Программа"
        };

        public SettingsForm(string dir)
        {
            appDir = dir;

            Text = "EGRESS — Настройки";
            Size = new Size(740, 960);
            MinimumSize = new Size(680, 600);
            StartPosition = FormStartPosition.CenterParent;
            BackColor = C.Bg;
            ForeColor = C.Fg;
            Font = new Font("Segoe UI", 9f);
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.AllPaintingInWmPaint, true);

            /*
             * Своя рамка вместо системной — как у главного окна.
             *
             * Стандартный заголовок Windows (белая полоса с крестиком)
             * выбивался из тёмного оформления. Теперь у настроек такая
             * же тёмная шапка с логотипом, как у EGRESS, а системный
             * заголовок скрыт. Перетаскивание и ресайз — вручную.
             */
            FormBorderStyle = FormBorderStyle.None;
            BuildSettingsTitleBar();

            // ── меню слева ──
            nav = new NavPanel();
            nav.Sections = Sections;
            nav.Selected = 0;
            nav.SelectionChanged += (idx) =>
            {
                currentSection = idx;
                ShowSection(idx);
            };
            Controls.Add(nav);

            // ── содержимое ──
            /*
             * body прокручивается: раздел «Обход» длиннее окна,
             * и без прокрутки нижние блоки (стандартные настройки)
             * оказывались за границей и были недоступны.
             *
             * AutoScrollMinSize задаётся в LayoutBody по фактической
             * высоте содержимого — иначе WinForms не знает, сколько
             * прокручивать.
             */
            body = new Panel();
            body.BackColor = C.Bg;
            body.AutoScroll = true;
            body.HorizontalScroll.Enabled = false;
            body.HorizontalScroll.Visible = false;
            Controls.Add(body);

            // позиции задаём вручную
            DoLayout();
            Resize += (s, e) => DoLayout();

            /*
             * Без системной рамки окно нельзя растянуть мышью.
             * Ловим WM_NCHITTEST и возвращаем код той грани,
             * на которой курсор — Windows сама сделает ресайз.
             */
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        const int WM_NCHITTEST = 0x0084;
        const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13,
                  HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16,
                  HTBOTTOMRIGHT = 17;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST)
            {
                base.WndProc(ref m);
                if ((int)m.Result == 1)   // HTCLIENT
                {
                    Point p = PointToClient(new Point(
                        m.LParam.ToInt32() & 0xFFFF,
                        (m.LParam.ToInt32() >> 16) & 0xFFFF));

                    const int g = 6;      // толщина зоны захвата
                    bool left = p.X <= g;
                    bool right = p.X >= ClientSize.Width - g;
                    bool top = p.Y <= g;
                    bool bottom = p.Y >= ClientSize.Height - g;

                    int hit = 0;
                    if (left && top) hit = HTTOPLEFT;
                    else if (right && top) hit = HTTOPRIGHT;
                    else if (left && bottom) hit = HTBOTTOMLEFT;
                    else if (right && bottom) hit = HTBOTTOMRIGHT;
                    else if (left) hit = HTLEFT;
                    else if (right) hit = HTRIGHT;
                    else if (top) hit = HTTOP;
                    else if (bottom) hit = HTBOTTOM;

                    if (hit != 0) m.Result = (IntPtr)hit;
                }
                return;
            }
            base.WndProc(ref m);
        }

        // ── шапка окна настроек ──
        Panel sTitleBar;

        // Win32 для перетаскивания окна за свою шапку
        // (у главного окна такие же объявления в MainForm)
        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        const int WM_NCLBUTTONDOWN = 0xA1;
        const int HTCAPTION = 0x2;

        void BuildSettingsTitleBar()
        {
            sTitleBar = new Panel();
            sTitleBar.Dock = DockStyle.Top;
            sTitleBar.Height = 40;
            sTitleBar.BackColor = C.Bg2;
            sTitleBar.Paint += (s, e) =>
            {
                using (var pen = new Pen(C.Line))
                    e.Graphics.DrawLine(pen, 0, sTitleBar.Height - 1,
                                        sTitleBar.Width, sTitleBar.Height - 1);
            };

            // перетаскивание окна за шапку
            sTitleBar.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                }
            };

            var logo = new Label();
            logo.Text = "E";
            logo.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            logo.ForeColor = Color.White;
            logo.BackColor = C.Red;
            logo.TextAlign = ContentAlignment.MiddleCenter;
            logo.Size = new Size(26, 26);
            logo.Location = new Point(12, 7);
            logo.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                }
            };
            sTitleBar.Controls.Add(logo);

            var title = new Label();
            title.Text = "EGRESS — Настройки";
            title.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            title.ForeColor = C.Fg;
            title.AutoSize = true;
            title.Location = new Point(46, 12);
            title.MouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ReleaseCapture();
                    SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                }
            };
            sTitleBar.Controls.Add(title);

            var btnMin = SettingsTitleButton("—");
            btnMin.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnMin.Click += (s, e) => WindowState = FormWindowState.Minimized;

            var btnMax = SettingsTitleButton("□");
            btnMax.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnMax.Click += (s, e) =>
            {
                WindowState = WindowState == FormWindowState.Maximized
                    ? FormWindowState.Normal : FormWindowState.Maximized;
            };

            var btnClose = SettingsTitleButton("✕");
            btnClose.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClose.Click += (s, e) => Close();

            sTitleBar.Controls.Add(btnClose);
            sTitleBar.Controls.Add(btnMax);
            sTitleBar.Controls.Add(btnMin);

            sTitleBar.Resize += (s, e) => PlaceSettingsTitleButtons();
            Controls.Add(sTitleBar);
            PlaceSettingsTitleButtons();
        }

        void PlaceSettingsTitleButtons()
        {
            if (sTitleBar == null) return;
            int right = sTitleBar.Width - 8;
            int idx = 0;
            foreach (Control c in sTitleBar.Controls)
            {
                if (c is Button && c.Text != "E")
                {
                    c.Location = new Point(right - 32, 4);
                    right -= 34;
                    idx++;
                    if (idx >= 3) break;
                }
            }
        }

        Button SettingsTitleButton(string text)
        {
            var b = new Button();
            b.Text = text;
            b.Size = new Size(32, 32);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.BackColor = C.Bg2;
            b.ForeColor = C.Dim;
            b.Font = new Font("Segoe UI", 11f);
            b.Cursor = Cursors.Hand;
            b.TabStop = false;
            b.MouseEnter += (s, e) => { b.ForeColor = C.Fg; b.BackColor = C.Bg3; };
            b.MouseLeave += (s, e) => { b.ForeColor = C.Dim; b.BackColor = C.Bg2; };
            return b;
        }

        void DoLayout()
        {
            const int navW = 176;
            int w = ClientSize.Width;
            int h = ClientSize.Height;

            /*
             * Высота своей шапки: FormBorderStyle.None убрал
             * системный заголовок, значит навигация и содержимое
             * начинаются ниже панели с логотипом.
             */
            int top = sTitleBar != null ? sTitleBar.Height : 0;
            int inner = Math.Max(10, h - top);

            if (nav != null)
                nav.Bounds = new Rectangle(0, top, navW, inner);

            if (body != null)
            {
                body.Bounds = new Rectangle(navW, top, Math.Max(10, w - navW), inner);
                LayoutBody();
            }

            /*
             * Раздел показываем ТОЛЬКО при первом построении.
             *
             * Раньше здесь безусловно стоял ShowSection(0), а DoLayout
             * вызывается на каждый Resize. Из-за этого при любом
             * изменении размера окна пользователя выбрасывало
             * в «Основные» из того раздела, в котором он был.
             */
            if (!rootShown)
            {
                rootShown = true;
                ShowSection(0);
                return;
            }

            /*
             * При изменении размера остаёмся в текущем разделе,
             * но перестраиваем его: элементы разложены по ширине,
             * и без перестройки поля оставались бы прежнего размера.
             * Ползунок прокрутки при этом запоминаем и восстанавливаем.
             */
            if (currentSection >= 0)
            {
                int scroll = body.VerticalScroll.Value;
                ShowSection(currentSection);
                try { body.VerticalScroll.Value = scroll; } catch { }
            }
        }

        bool rootShown = false;

        // ─────────────────────────────────────────
        //  Разделы
        // ─────────────────────────────────────────
        void LayoutBody()
        {
            if (body == null || flow == null) return;

            int w = Math.Max(10, body.ClientSize.Width - 52);
            int h = Math.Max(10, body.ClientSize.Height - 36);

            /*
             * flow растягивается по содержимому: берём самый нижний
             * элемент. Если содержимое выше окна — body прокрутит.
             * Без этого высокий раздел (Основные) обрезался снизу.
             */
            int contentH = 0;
            foreach (Control c in flow.Controls)
            {
                int bottom = c.Bottom + (c.Parent == flow ? 0 : 0);
                if (bottom > contentH) contentH = bottom;
            }
            if (contentH < h) contentH = h;

            flow.Bounds = new Rectangle(26, 18, w, contentH);
            body.AutoScrollMinSize = new Size(0, contentH + 36);
        }

        void ShowSection(int idx)
        {
            body.Controls.Clear();

            flow = new Panel();
            flow.BackColor = C.Bg;
            body.Controls.Add(flow);
            LayoutBody();

            switch (idx)
            {
                case 0: BuildGeneral(); break;
                case 1: BuildNetwork(); break;
                case 2: BuildStrategies(); break;
                case 3: BuildServices(); break;
                case 4: BuildDiagnostics(); break;
                case 5: BuildLists(); break;
                case 6: BuildPicker(); break;
                case 7: BuildProgram(); break;
            }

            /*
             * ПОВТОРНАЯ раскладка ПОСЛЕ построения: высота содержимого
             * известна только теперь. Без неё раздел «Основные»
             * обрезался и кнопка «Сбросить настройки» была недоступна.
             */
            LayoutBody();
            body.AutoScrollPosition = new Point(0, 0);
        }

        int LayoutWidth
        {
            get { return (flow != null ? flow.ClientSize.Width : body.ClientSize.Width) - 4; }
        }

        int FlowHeight
        {
            get { return flow != null ? flow.ClientSize.Height : body.ClientSize.Height; }
        }

        Label AddTitle(string text, ref int y)
        {
            // отступ сверху между блоками
            if (y > 0) y += 14;

            var l = new Label();
            l.Text = text.ToUpper();
            l.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            l.ForeColor = Color.FromArgb(150, 150, 168);
            l.AutoSize = true;
            l.Location = new Point(0, y);
            flow.Controls.Add(l);
            y += 24;
            return l;
        }

        Label AddText(string text, ref int y, Color? color = null)
        {
            var l = new Label();
            l.Text = text;
            l.Font = new Font("Segoe UI", 9f);
            l.ForeColor = color ?? C.Dim;
            l.AutoSize = false;
            l.Width = LayoutWidth;
            l.Height = 20;
            l.Location = new Point(0, y);
            flow.Controls.Add(l);
            y += 22;
            return l;
        }

        FlatButton MakeButton(string text, bool primary)
        {
            var b = new FlatButton();
            b.Text = text;
            b.Primary = primary;
            b.Size = new Size(primary ? 132 : 112, 34);
            return b;
        }

        ComboBox MakeCombo(string[] items)
        {
            /*
             * Стандартный ComboBox рисует Windows: светлая рамка,
             * белый список, серый треугольник — выбивается из
             * тёмного интерфейса. DarkCombo рисует всё сам.
             */
            var c = new DarkCombo();
            c.Width = 240;
            c.Items.AddRange(items);
            c.SelectedIndex = 0;
            return c;
        }

        CheckBox MakeCheck(string text)
        {
            var c = new DarkCheck();
            c.Text = text;
            c.Width = 240;


            return c;
        }

        // ─────────────────────────────────────────
        //  Основные
        // ─────────────────────────────────────────
        CardPanel MakeCard(int x, int y, int w, int h)
        {
            var c = new CardPanel();
            c.Bounds = new Rectangle(x, y, w, h);
            flow.Controls.Add(c);
            return c;
        }

        void BuildGeneral()
        {
            int y = 0;

            // ── SNI ──
            AddTitle("ФЕЙКОВЫЙ SNI", ref y);
            AddText("Подставной домен для поддельных пакетов", ref y);
            y += 6;

            var combo = MakeCombo(new string[] {
                "www.google.com", "cloudflare.com", "apple.com",
                "microsoft.com", "github.com", "yandex.ru", "ya.ru"
            });
            combo.Location = new Point(0, y);
            combo.Width = 240;
            flow.Controls.Add(combo);

            var btnCheck = MakeButton("Проверить", false);
            btnCheck.Location = new Point(250, y - 1);
            var sniInfo = new Label();
            sniInfo.Text = "";
            sniInfo.ForeColor = C.Green;
            sniInfo.AutoSize = true;
            sniInfo.Location = new Point(btnCheck.Right + 10, y + 8);
            flow.Controls.Add(sniInfo);
            btnCheck.Click += (s, e) =>
            {
                sniInfo.Text = "";
                btnCheck.Enabled = false;
                string sni = combo.SelectedItem.ToString();
                var th = new Thread(() =>
                {
                    string r = CheckHostTls(sni);
                    try
                    {
                        btnCheck.BeginInvoke(new Action(() =>
                        {
                            if (r.StartsWith("OK"))
                            {
                                sniInfo.ForeColor = C.Green;
                                sniInfo.Text = "✓ " + r;
                            }
                            else
                            {
                                sniInfo.ForeColor = C.Red;
                                sniInfo.Text = "✗ " + r;
                            }
                            btnCheck.Enabled = true;
                        }));
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };
            flow.Controls.Add(btnCheck);
            y += 48;

            // ── Автозапуск ──
            AddTitle("АВТОЗАПУСК", ref y);
            var chk = new DarkCheck();
            chk.Text = "запускать при входе в Windows";
            chk.Width = 236;
            chk.Location = new Point(0, y);
            chk.Checked = TaskExists();
            flow.Controls.Add(chk);

            var autoInfo = new Label();
            autoInfo.Text = chk.Checked ? "задача создана" : "задача не создана";
            autoInfo.ForeColor = C.Dim;
            autoInfo.AutoSize = true;
            autoInfo.Location = new Point(248, y + 3);
            flow.Controls.Add(autoInfo);

            chk.CheckedChanged += (s, e) =>
            {
                bool ok = chk.Checked ? CreateTask() : DeleteTask();
                autoInfo.Text = ok
                    ? (chk.Checked ? "задача создана" : "задача удалена")
                    : "нужны права администратора";
                autoInfo.ForeColor = ok ? C.Dim : C.Red;
            };
            y += 44;

        }

        // ─────────────────────────────────────────
        //  Сеть: DNS, hosts, сертификаты
        // ─────────────────────────────────────────
        void BuildNetwork()
        {
            int y = 0;

            // ── DNS ──
            AddTitle("DNS — ЗАЩИТА ОТ ПОДМЕНЫ", ref y);
            AddText("Провайдер перехватывает обычный DNS. DoH идёт по HTTPS", ref y);
            y += 6;

            var dnsNow = new Label();
            dnsNow.Text = "сейчас: " + DnsSummary();
            dnsNow.ForeColor = C.Fg;
            dnsNow.AutoSize = true;
            dnsNow.Font = new Font("Segoe UI", 8.5f);
            dnsNow.Location = new Point(0, y);
            flow.Controls.Add(dnsNow);
            y += 28;

            /*
             * Выбор DNS-сервера.
             *
             * Почему это важно: у разных провайдеров перехвачены разные
             * серверы. На этой сети Cloudflare (1.1.1.1) и Google
             * (8.8.8.8) отдают заглушки 8.47.69.0/8.6.112.0,
             * а Quad9 (9.9.9.9) — настоящие адреса.
             * Поэтому перед установкой каждый сервер проверяется.
             *
             * ВАЖНО: список берём из DnsChoiceNames, а не пишем здесь
             * заново. Иначе селектор и массив адресов расходятся —
             * ровно так выводились четыре старых пункта вместо восьми.
             */
            var dnsPick = MakeCombo(DnsChoiceNames);
            dnsPick.Location = new Point(0, y);
            dnsPick.Width = 300;
            flow.Controls.Add(dnsPick);
            y += 42;

            /*
             * Три кнопки — минимум, который нужен:
             *   Применить DNS — проверяет сервер и ставит его
             *                   (проверка встроена, отдельная не нужна)
             *   Обновить      — перечитать таблицу доменов
             *   Вернуть DNS   — откат к прежним настройкам
             *
             * «Переподключить» убрана из интерфейса: она делает
             * release/renew и рвёт сеть, а нужна редко. Если понадобится,
             * вызвать можно из диагностики.
             */
            var btnApplyDns = MakeButton("Применить DNS", true);
            btnApplyDns.Width = 160;
            btnApplyDns.Location = new Point(0, y);
            var btnRefreshDns = MakeButton("Обновить", false);
            btnRefreshDns.Width = 120;
            btnRefreshDns.Location = new Point(170, y);
            var btnDnsReset = MakeButton("Вернуть DNS", false);
            btnDnsReset.Width = 130;
            btnDnsReset.Location = new Point(300, y);
            flow.Controls.Add(btnApplyDns);
            flow.Controls.Add(btnRefreshDns);
            flow.Controls.Add(btnDnsReset);
            y += 48;

            var dnsInfo = new Label();
            dnsInfo.Text = "";
            dnsInfo.ForeColor = C.Dim;
            dnsInfo.AutoSize = false;
            dnsInfo.Size = new Size(LayoutWidth, 44);
            dnsInfo.Font = new Font("Segoe UI", 8.5f);
            dnsInfo.Location = new Point(0, y);
            flow.Controls.Add(dnsInfo);
            y += 48;

            var dnsGrid = MakeGrid();
            dnsGrid.Columns.Clear();
            dnsGrid.Columns.Add("host", "ДОМЕН");
            dnsGrid.Columns.Add("before", "СЕЙЧАС");
            dnsGrid.Columns.Add("res", "ИТОГ");
            dnsGrid.Columns[0].FillWeight = 46;
            dnsGrid.Columns[1].FillWeight = 32;
            dnsGrid.Columns[2].FillWeight = 22;
            dnsGrid.Columns[2].DefaultCellStyle.Alignment =
                DataGridViewContentAlignment.MiddleCenter;
            dnsGrid.Location = new Point(0, y);
            dnsGrid.Size = new Size(LayoutWidth, 150);
            dnsGrid.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            flow.Controls.Add(dnsGrid);
            y += 158;

            /*
             * Домены, которые провайдер подменяет заглушкой.
             * Именно на них видно, сработал DoH или нет.
             */
            var dnsTest = new[] { "itch.io", "frankerfacez.com", "klipy.com" };

            Action fillBefore = () =>
            {
                dnsGrid.Rows.Clear();

                int stubs = 0;
                foreach (var h in dnsTest)
                {
                    string ip = FirstIp(h);
                    bool stub = IsStubIp(ip);
                    if (stub) stubs++;

                    var row = dnsGrid.Rows[dnsGrid.Rows.Add(h, ip, stub ? "заглушка" : "ок")];
                    row.Cells[1].Style.ForeColor = stub ? C.Red : C.Green;
                    row.Cells[2].Style.ForeColor = stub ? C.Red : C.Green;
                }

                if (stubs == 0)
                {
                    dnsInfo.ForeColor = C.Green;
                    dnsInfo.Text = "✓ Подмена снята: все проверенные домены "
                                 + "резолвятся в настоящие адреса.";
                }
                else
                {
                    dnsInfo.ForeColor = C.Yellow;
                    dnsInfo.Text = "Заглушек: " + stubs + " из " + dnsTest.Length
                                 + ". Выберите DNS-сервер и нажмите «Применить DNS».";
                }
            };

            fillBefore();

            /*
             * «Обновить» — перечитывает таблицу.
             *
             * Важно: сначала сбрасываем DNS-кеш Windows и опрашиваем
             * сервер напрямую (QueryDnsDirect), иначе System.Net.Dns
             * вернёт закешированный старый ответ, и кнопка будет
             * выглядеть нерабочей.
             */
            btnRefreshDns.Click += (s, e) =>
            {
                btnRefreshDns.Enabled = false;
                dnsInfo.ForeColor = C.Dim;
                dnsInfo.Text = "обновляю...";

                var th = new Thread(() =>
                {
                    RunPowershell("Clear-DnsClientCache");
                    Thread.Sleep(600);

                    // какой сервер сейчас стоит на адаптере
                    string curSrv = null;
                    try
                    {
                        foreach (var s in ReadDnsState())
                            if (s.Servers.Length > 0) { curSrv = s.Servers[0]; break; }
                    }
                    catch { }

                    // читаем заново: напрямую у сервера, если он известен
                    var rows = new System.Collections.Generic.List<string[]>();
                    int stubs = 0;
                    foreach (var h in dnsTest)
                    {
                        string ip = null;
                        if (curSrv != null) ip = QueryDnsDirect(curSrv, h);
                        if (ip == null) ip = FirstIp(h);

                        bool stub = IsStubIp(ip);
                        if (stub) stubs++;
                        rows.Add(new[] { h, ip, stub ? "заглушка" : "ок" });
                    }

                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            dnsGrid.Rows.Clear();
                            foreach (var r in rows)
                            {
                                bool stub = r[2] == "заглушка";
                                var row = dnsGrid.Rows[dnsGrid.Rows.Add(r[0], r[1], r[2])];
                                row.Cells[1].Style.ForeColor = stub ? C.Red : C.Green;
                                row.Cells[2].Style.ForeColor = stub ? C.Red : C.Green;
                            }

                            if (stubs == 0)
                            {
                                dnsInfo.ForeColor = C.Green;
                                dnsInfo.Text = "✓ Подмена снята: все проверенные домены "
                                             + "резолвятся в настоящие адреса.";
                            }
                            else
                            {
                                dnsInfo.ForeColor = C.Yellow;
                                dnsInfo.Text = "Заглушек: " + stubs + " из " + dnsTest.Length
                                             + ". Выберите DNS-сервер и нажмите «Применить DNS».";
                            }

                            dnsNow.Text = "сейчас: " + DnsSummary();
                            btnRefreshDns.Enabled = true;
                        }));
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };

            btnApplyDns.Click += (s, e) =>
            {
                int pick = dnsPick.SelectedIndex < 0 ? 0 : dnsPick.SelectedIndex;
                string[] servers = DnsChoices[pick];

                btnApplyDns.Enabled = false;
                dnsInfo.ForeColor = C.Dim;
                dnsInfo.Text = "проверяю " + DnsChoiceNames[pick] + " ...";

                var th = new Thread(() =>
                {
                    string result = ApplyDnsServer(servers, false);

                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            bool refused = result.StartsWith("✗");
                            bool bad = refused ||
                                       result.Contains("ошибка") ||
                                       result.Contains("возвращены");

                            /*
                             * ПОРЯДОК ВАЖЕН: fillBefore() пишет своё
                             * сообщение в dnsInfo («подмена снята» /
                             * «заглушек N»). Если вызвать его ПОСЛЕ
                             * вывода результата, отказ затирается,
                             * и пользователь видит «всё хорошо»,
                             * хотя сервер не применён. Поэтому сначала
                             * перечитываем таблицу, потом пишем итог.
                             */
                            dnsNow.Text = "сейчас: " + DnsSummary();
                            fillBefore();

                            // итог применения — поверх сообщения fillBefore
                            if (refused)
                            {
                                dnsInfo.ForeColor = C.Red;
                                dnsInfo.Text = result;
                            }
                            else if (bad)
                            {
                                dnsInfo.ForeColor = C.Red;
                                dnsInfo.Text = result;
                            }
                            else
                            {
                                dnsInfo.ForeColor = C.Green;
                                dnsInfo.Text = result;
                            }

                            btnApplyDns.Enabled = true;
                        }));
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };

            btnDnsReset.Click += (s, e) =>
            {
                btnDnsReset.Enabled = false;
                dnsInfo.ForeColor = C.Dim;
                dnsInfo.Text = "возвращаю...";

                var th = new Thread(() =>
                {
                    dnsBackup.Clear();
                    string r = RestoreDns();
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            dnsInfo.ForeColor = C.Yellow;
                            dnsInfo.Text = r;
                            dnsNow.Text = "сейчас: " + DnsSummary();
                            fillBefore();
                            btnDnsReset.Enabled = true;
                        }));
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };


            y += 8;

            y += 12;

            // ── hosts ──
            AddTitle("ПОДМЕНА АДРЕСОВ (HOSTS)", ref y);
            AddText("Домены, которым Windows подставляет другой адрес", ref y);
            y += 4;

            var hostsBox = new NiceBox(true);
            hostsBox.Size = new Size(Math.Min(LayoutWidth - 20, 520), 100);
            hostsBox.Location = new Point(0, y);
            hostsBox.Text = LoadHostsRules();
            flow.Controls.Add(hostsBox);
            y += 108;

            var btnHosts = MakeButton("Применить", false);
            btnHosts.Location = new Point(0, y);
            var btnHostsOff = MakeButton("Убрать", false);
            btnHostsOff.Location = new Point(122, y);
            var hostsInfo = new Label();
            hostsInfo.Text = HostsApplied() ? "применено" : "не применено";
            hostsInfo.ForeColor = C.Dim;
            hostsInfo.AutoSize = true;
            hostsInfo.Location = new Point(260, y + 10);
            flow.Controls.Add(hostsInfo);

            btnHosts.Click += (s, e) =>
            {
                bool ok = ApplyHosts();
                hostsInfo.Text = ok ? "применено" : "нужны права администратора";
                hostsInfo.ForeColor = ok ? C.Green : C.Red;
            };
            btnHostsOff.Click += (s, e) =>
            {
                bool ok = RemoveHosts();
                hostsInfo.Text = ok ? "убрано" : "ошибка";
                hostsInfo.ForeColor = ok ? C.Dim : C.Red;
            };
            flow.Controls.Add(btnHosts);
            flow.Controls.Add(btnHostsOff);
            y += 48;

            // ── Сертификаты ──
            AddTitle("СЕРТИФИКАТЫ", ref y);
            AddText("Промежуточные сертификаты Let's Encrypt", ref y);
            y += 6;

            var certInfo = new Label();
            certInfo.Text = CertsStatus();
            certInfo.ForeColor = C.Fg;
            certInfo.AutoSize = true;
            certInfo.Location = new Point(0, y);
            flow.Controls.Add(certInfo);
            y += 26;

            var btnCerts = MakeButton("Установить недостающие", false);
            btnCerts.Width = 180;
            btnCerts.Location = new Point(0, y);
            btnCerts.Click += (s, e) =>
            {
                bool ok = InstallCerts();
                certInfo.Text = CertsStatus();
                if (!ok) certInfo.ForeColor = C.Red;
            };
            flow.Controls.Add(btnCerts);
            y += 48;

        }

        // ─────────────────────────────────────────
        //  Программа: версия, папка, сброс настроек
        // ─────────────────────────────────────────
        void BuildProgram()
        {
            int y = 0;

            // ── Программа ──
            AddTitle("ПРОГРАММА", ref y);
            AddText("EGRESS 1.0", ref y);
            AddText("Папка: " + appDir, ref y);
            y += 10;

            // ── Стандартные настройки ──
            AddTitle("СТАНДАРТНЫЕ НАСТРОЙКИ", ref y);
            AddText("Вернуть engine.json к заводским значениям", ref y);
            y += 8;

            var btnReset = MakeButton("Сбросить настройки", false);
            btnReset.Width = 200;
            btnReset.Location = new Point(0, y);
            flow.Controls.Add(btnReset);

            var resetInfo = new Label();
            resetInfo.Text = "";
            resetInfo.ForeColor = C.Dim;
            resetInfo.AutoSize = true;
            resetInfo.Location = new Point(212, y + 10);
            flow.Controls.Add(resetInfo);

            btnReset.Click += (s, e) =>
            {
                /*
                 * Откат двигателя к стандартным значениям.
                 * Перед этим сохраняем текущий файл как engine.json.bak —
                 * откат должен быть обратимым: если стандарт окажется
                 * хуже подогнанного вручную, вернуть своё.
                 */
                var answer = MessageBox.Show(
                    "Вернуть параметры движка к стандартным?\n\n" +
                    "Текущие значения сохранятся в engine.json.bak,\n" +
                    "их можно будет вернуть.\n\n" +
                    "После сброса перезапустите обход (ВЫКЛ → ВКЛ).",
                    "EGRESS — сброс настроек",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                if (answer != DialogResult.Yes) return;

                if (ResetEngine())
                {
                    resetInfo.ForeColor = C.Green;
                    resetInfo.Text = "сброшено (выберите www.google.com в разделе Обход)";
                }
                else
                {
                    resetInfo.ForeColor = C.Red;
                    resetInfo.Text = "ошибка записи";
                }
            };
        }

        /// <summary>
        /// Возвращает config/engine.json к стандартным значениям.
        /// Старый файл сохраняется как engine.json.bak.
        /// </summary>
        bool ResetEngine()
        {
            try
            {
                string path = EnginePath;

                // резервная копия текущих значений
                if (File.Exists(path))
                {
                    string bak = path + ".bak";
                    try { File.Delete(bak); } catch { }
                    File.Copy(path, bak, true);
                }

                /*
                 * Стандартная конфигурация. Значения совпадают с теми,
                 * что движок использует при отсутствии файла
                 * (см. Config в egrsplitcore.cpp), поэтому сброс
                 * гарантированно даёт рабочее состояние.
                 */
                string json =
@"{
  ""_comment"": ""Настройки движка. Правится через вкладку Настройки в EGRESS."",
  ""tcp"": {
    ""port"": 443,
    ""pattern"": ""patterns/tls_google.bin"",
    ""fake_sni"": ""www.google.com""
  },
  ""fake"": {
    ""ttl"": 8,
    ""repeats"": 6,
    ""autottl"": 2,
    ""cutoff"": 0
  },
  ""udp"": {
    ""enabled"": true,
    ""quic"": true,
    ""quic_pattern"": ""patterns/quic_google.bin"",
    ""repeats"": 6,
    ""autottl"": 2,
    ""cutoff"": 0,
    ""ports"": [
      { ""from"": 19294, ""to"": 19344 },
      { ""from"": 50000, ""to"": 50100 },
      { ""from"": 57000, ""to"": 60100 },
      { ""from"": 27000, ""to"": 27100, ""comment"": ""Photon (матчи Phasmophobia) и Steam-игры"" },
      { ""from"": 3478,  ""to"": 3480,  ""comment"": ""STUN/TURN"" }
    ],
    ""nets"": [
      { ""net"": ""162.159.0.0"", ""bits"": 16 },
      { ""net"": ""162.158.0.0"", ""bits"": 16 }
    ],
    ""exclude_ports"": [
      { ""port"": 123, ""comment"": ""NTP — синхронизация времени"" },
      { ""port"": 53,  ""comment"": ""DNS"" },
      { ""port"": 137, ""comment"": ""NetBIOS"" },
      { ""port"": 138, ""comment"": ""NetBIOS"" }
    ]
  }
}
";
                File.WriteAllText(path, json, new UTF8Encoding(false));
                return true;
            }
            catch { return false; }
        }

        // ─────────────────────────────────────────
        //  Работа с engine.json (простой разбор)
        // ─────────────────────────────────────────
        string EnginePath
        {
            get { return Path.Combine(appDir, "config", "engine.json"); }
        }

        string EngineText
        {
            get
            {
                try { return File.ReadAllText(EnginePath, Encoding.UTF8); }
                catch { return ""; }
            }
        }

        /// <summary>
        /// Читает значение из engine.json.
        /// Ключ имеет вид "tcp.ttl" или "fake.repeats" или "udp.cutoff".
        /// </summary>
        string ReadEngineValue(string key)
        {
            try
            {
                string t = EngineText;
                if (t.Length == 0) return "";

                // разбиваем на секцию и поле
                string section = "";
                string field = key;

                if (key.StartsWith("fake_"))
                {
                    section = "fake";
                    field = key.Substring(5);
                }
                else if (key.StartsWith("udp_"))
                {
                    section = "udp";
                    field = key.Substring(4);
                }
                else if (key.StartsWith("tcp_"))
                {
                    section = "tcp";
                    field = key.Substring(4);
                }

                // ищем секцию
                string scope = t;
                if (section.Length > 0)
                {
                    int si = t.IndexOf("\"" + section + "\"");
                    if (si < 0) return "";

                    int open = t.IndexOf('{', si);
                    if (open < 0) return "";

                    int close = FindMatching(t, open);
                    if (close < 0) return "";

                    scope = t.Substring(open, close - open);
                }

                // ищем поле
                string pat = "\"" + field + "\"\\s*:\\s*(-?\\d+)";
                var m = System.Text.RegularExpressions.Regex.Match(scope, pat);

                if (m.Success) return m.Groups[1].Value;

                return "";
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(appDir, "settings-debug.log"),
                        "ReadEngineValue(" + key + ") ошибка: " + ex.Message + "\n");
                }
                catch { }
                return "";
            }
        }

        static int FindMatching(string s, int open)
        {
            int depth = 0;
            bool str = false;
            for (int i = open; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '"' ) { if (i == 0 || s[i-1] != '\\') str = !str; continue; }
                if (str) continue;
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        string LoadHostsRules()
        {
            try
            {
                string p = Path.Combine(appDir, "config", "hosts-fix.txt");
                if (!File.Exists(p)) return "";

                var sb = new StringBuilder();
                foreach (var l in File.ReadAllLines(p))
                    if (l.Trim().Length > 0 && !l.TrimStart().StartsWith("#"))
                        sb.AppendLine(l.Trim());
                return sb.ToString().Trim();
            }
            catch { return ""; }
        }

        bool HostsApplied()
        {
            try
            {
                string hosts = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "drivers", "etc", "hosts");
                return File.ReadAllText(hosts).Contains("# >>> EGRESS >>>");
            }
            catch { return false; }
        }

        bool ApplyHosts()
        {
            try
            {
                string hosts = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "drivers", "etc", "hosts");

                string rules = LoadHostsRules();
                if (rules.Length == 0) return false;

                string cur = File.ReadAllText(hosts);
                cur = CleanHostsBlock(cur);

                var sb = new StringBuilder(cur.TrimEnd());
                sb.AppendLine();
                sb.AppendLine();
                sb.AppendLine("# >>> EGRESS >>>");
                foreach (var l in rules.Split('\n'))
                    if (l.Trim().Length > 0) sb.AppendLine(l.Trim());
                sb.AppendLine("# <<< EGRESS <<<");

                File.WriteAllText(hosts, sb.ToString());
                FlushDns();
                return true;
            }
            catch { return false; }
        }

        bool RemoveHosts()
        {
            try
            {
                string hosts = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "System32", "drivers", "etc", "hosts");
                string cur = File.ReadAllText(hosts);
                File.WriteAllText(hosts, CleanHostsBlock(cur));
                FlushDns();
                return true;
            }
            catch { return false; }
        }

        static string CleanHostsBlock(string text)
        {
            var sb = new StringBuilder();
            bool inside = false;
            foreach (var l in text.Split('\n'))
            {
                string s = l.Trim();
                if (s == "# >>> EGRESS >>>") { inside = true; continue; }
                if (s == "# <<< EGRESS <<<") { inside = false; continue; }
                if (inside) continue;
                sb.Append(l);
            }
            return sb.ToString();
        }

        void FlushDns()
        {
            try
            {
                var psi = new ProcessStartInfo("ipconfig", "/flushdns");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch { }
        }

        string CertsStatus()
        {
            try
            {
                int n = 0;
                string[] names = { "YE2", "Root YE", "ISRG Root X2" };
                var store = new System.Security.Cryptography.X509Certificates.X509Store(
                    "CA", System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);
                store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadOnly);
                foreach (var nm in names)
                    foreach (var c in store.Certificates)
                        if (c.Subject.Contains(nm)) { n++; break; }
                store.Close();
                return "установлено " + n + " из 3";
            }
            catch { return "не удалось проверить"; }
        }

        bool InstallCerts()
        {
            try
            {
                string dir = Path.Combine(appDir, "certs");
                if (!Directory.Exists(dir)) return false;

                var store = new System.Security.Cryptography.X509Certificates.X509Store(
                    "CA", System.Security.Cryptography.X509Certificates.StoreLocation.LocalMachine);
                store.Open(System.Security.Cryptography.X509Certificates.OpenFlags.ReadWrite);

                foreach (var f in Directory.GetFiles(dir, "*.cer"))
                {
                    var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(f);
                    bool has = false;
                    foreach (var c in store.Certificates)
                        if (c.Thumbprint == cert.Thumbprint) { has = true; break; }
                    if (!has) store.Add(cert);
                }
                store.Close();
                return true;
            }
            catch { return false; }
        }

        // ─────────────────────────────────────────
        //  Автозапуск
        // ─────────────────────────────────────────
        static readonly string TaskName = "EGRESS";

        /// <summary>
        /// Читает команду, которую запускает задача автозапуска.
        /// Пустая строка — задачи нет или прочитать не удалось.
        /// </summary>
        string TaskCommand()
        {
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return "";
                dynamic svc = Activator.CreateInstance(t);
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                dynamic task = root.GetTask(TaskName);
                if (task == null) return "";
                return (string)task.Definition.Actions.Item(1).Path;
            }
            catch { return ""; }
        }

        /// <summary>
        /// Чинит автозапуск, если задача указывает на старый путь.
        ///
        /// Зачем: при переносе папки (или передаче программы другому
        /// человеку) задача остаётся со старым путём и при входе
        /// в Windows запускает несуществующий файл — автозапуск
        /// молча не работает. Пересоздаём задачу на текущий путь.
        /// </summary>
        bool RepairAutostart()
        {
            try
            {
                if (!TaskExists()) return false;

                string want = Path.Combine(appDir, "EGRESS.exe");
                string have = TaskCommand();

                // задачи нет команды — пересоздадим
                if (have.Length == 0)
                    return CreateTask();

                if (string.Equals(Path.GetFullPath(have), Path.GetFullPath(want),
                        StringComparison.OrdinalIgnoreCase))
                    return false;   // путь верный, чинить нечего

                // путь не тот — пересоздаём
                DeleteTask();
                return CreateTask();
            }
            catch { return false; }
        }

        /// <summary>
        /// Чинит службу WinDivert, если её путь указывает на папку,
        /// из которой программу уже перенесли.
        ///
        /// Причина: WinDivert.dll регистрирует службу со своим путём
        /// при первом запуске. Если папку потом переместить или
        /// передать программу другому человеку, служба остаётся
        /// со старым путём, и движок падает с WinDivertOpen failed.
        /// Перерегистрируем службу на текущий файл.
        /// </summary>
        bool RepairWinDivertService()
        {
            try
            {
                string img = ReadServiceImagePath("WinDivert");
                if (img.Length == 0) return false;      // службы нет — WinDivert создаст сам

                string real = img.Trim('"', ' ');
                if (real.StartsWith(@"\??\")) real = real.Substring(4);
                else if (real.StartsWith(@"\DosDevices\")) real = real.Substring(12);

                if (File.Exists(real)) return false;    // путь рабочий

                // ищем наш .sys рядом с движком
                string sys = Path.Combine(appDir, "WinDivert64.sys");
                if (!File.Exists(sys)) sys = Path.Combine(appDir, "WinDivert32.sys");
                if (!File.Exists(sys)) return false;

                // удаляем битую службу и даём WinDivert создать заново
                ExecOk("sc", "stop WinDivert");
                Thread.Sleep(300);
                ExecOk("sc", "delete WinDivert");
                Thread.Sleep(500);

                /*
                 * Принудительно не регистрируем: WinDivert.dll сделает
                 * это сам при следующем WinDivertOpen, уже с нашим путём.
                 * Возвращаем true — движку надо перезапуститься.
                 */
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Самолечение при переносе программы в другую папку.
        ///
        /// Вызывается из MainForm при старте. Ничего не показывает
        /// и не требует от пользователя действий — реестр, задача
        /// и драйвер чинятся молча.
        /// Возвращает число исправлений.
        /// </summary>
        public int SelfHeal()
        {
            int fixedCount = 0;
            try
            {
                if (!IsAdmin()) return 0;

                // 1) служба WinDivert
                try { if (RepairWinDivertService()) fixedCount++; }
                catch { }

                // 2) задача автозапуска
                try { if (RepairAutostart()) fixedCount++; }
                catch { }
            }
            catch { }
            return fixedCount;
        }

        bool TaskExists()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks", "/Query /TN " + TaskName);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                var p = Process.Start(psi);
                p.WaitForExit(3000);
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        bool CreateTask()
        {
            try
            {
                string exe = Path.Combine(appDir, "EGRESS.exe");

                /*
                 * schtasks /Create не умеет выключать «запускать только
                 * от сети». Задача, созданная им, имеет
                 * DisallowStartIfOnBatteries=true и на ноутбуке
                 * не запускается. Поэтому создаём через планировщик
                 * напрямую: свои условия питания + запуск с правами.
                 */
                if (CreateTaskViaXml(exe)) return true;

                // запасной путь — старый schtasks
                string args = "/Create /TN " + TaskName +
                    " /TR \"\\\"" + exe + "\\\" --silent --start\"" +
                    " /SC ONLOGON /RL HIGHEST /F";
                return ExecOk("schtasks", args);
            }
            catch { return false; }
        }

        /// <summary>
        /// Создаёт задачу автозапуска напрямую через ITaskService:
        /// при входе, с правами администратора, без привязки к питанию.
        /// </summary>
        bool CreateTaskViaXml(string exe)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;

                dynamic svc = Activator.CreateInstance(t);
                svc.Connect();
                dynamic root = svc.GetFolder("\\");

                dynamic task = svc.NewTask(0);

                // при входе текущего пользователя
                dynamic trig = task.Triggers.Create(9);   // 9 = LogonTrigger
                trig.UserId = System.Security.Principal.WindowsIdentity
                                  .GetCurrent().Name;
                trig.Enabled = true;

                // действие: EGRESS.exe --silent --start
                dynamic act = task.Actions.Create(0);     // 0 = Exec
                act.Path = exe;
                act.Arguments = "--silent --start";
                act.WorkingDirectory = appDir;

                // условия: не отключаться от питания
                task.Settings.DisallowStartIfOnBatteries = false;
                task.Settings.StopIfGoingOnBatteries = false;
                task.Settings.ExecutionTimeLimit = "PT0S";   // без лимита
                task.Settings.MultipleInstances = 3;         // IgnoreNew
                task.Settings.StartWhenAvailable = true;
                task.Settings.Enabled = true;

                // права администратора без окна UAC
                dynamic principal = task.Principal;
                principal.RunLevel = 1;                      // 1 = Highest
                principal.LogonType = 3;                     // InteractiveToken

                // перезаписываем задачу, если была
                root.RegisterTaskDefinition(
                    TaskName, task, 6, null, null, 3);       // 6 = CreateOrUpdate, 3 = Interactive

                /*
                 * Проверяем по ФАКТУ в самом XML, а не по «задача существует»:
                 * отсутствующее свойство или старый schtasks оставляют
                 * DisallowStartIfOnBatteries=true, и на ноутбуке автозапуск
                 * молчит. Возвращаем true только если питание выключено.
                 */
                return TaskAllowsBattery(TaskName);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Читает XML задачи и проверяет, что запуск разрешён от батареи.
        /// </summary>
        static bool TaskAllowsBattery(string name)
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks",
                    "/Query /TN " + name + " /XML");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                var p = Process.Start(psi);
                string xml = p.StandardOutput.ReadToEnd();
                p.WaitForExit(5000);
                if (string.IsNullOrEmpty(xml)) return false;

                bool noBattery =
                    xml.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>");
                bool noStop =
                    xml.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>");
                bool hasStart = xml.Contains("--start");

                return noBattery && noStop && hasStart;
            }
            catch { return false; }
        }

        /// <summary>Запускает скрытую команду и возвращает true при коде 0.</summary>
        static bool ExecOk(string file, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var p = Process.Start(psi);
                p.WaitForExit(8000);
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        bool DeleteTask()
        {
            try
            {
                // обычный путь не требует прав администратора
                if (ExecOk("schtasks", "/Delete /TN " + TaskName + " /F"))
                    return true;

                // задача с RunLevel=Highest удаляется только из-под админа
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return false;
                dynamic svc = Activator.CreateInstance(t);
                svc.Connect();
                dynamic root = svc.GetFolder("\\");
                root.DeleteTask(TaskName, 0);
                return true;
            }
            catch { return false; }
        }

        // ─────────────────────────────────────────
        //  Сервисы
        // ─────────────────────────────────────────
        // проверка сервисов: состояние для кнопки «Стоп»
        volatile bool servicesRunning = false;
        volatile bool servicesCancel = false;

        void BuildServices()
        {
            int y = 0;

            AddTitle("ПРОВЕРКА СЕРВИСОВ", ref y);            AddText("Что открывается при текущем обходе", ref y);
            y += 8;

            var btn = MakeButton("Проверить всё", true);            btn.Location = new Point(0, y);
            flow.Controls.Add(btn);

            var summary = new Label();
            summary.Text = "";
            summary.ForeColor = C.Dim;
            summary.AutoSize = true;
            summary.Location = new Point(150, y + 10);
            flow.Controls.Add(summary);
            y += 46;

            var grid = MakeGrid();
            grid.Columns.Clear();
            grid.Columns.Add("group", "СЕРВИС");
            grid.Columns.Add("host", "ХОСТ");
            grid.Columns.Add("status", "СТАТУС");
            grid.Columns[0].FillWeight = 22;
            grid.Columns[1].FillWeight = 46;
            grid.Columns[2].FillWeight = 32;

            grid.Location = new Point(0, y);
            grid.Size = new Size(LayoutWidth, FlowHeight - y - 10);
            grid.Anchor = AnchorStyles.Top | AnchorStyles.Left |
                          AnchorStyles.Right | AnchorStyles.Bottom;
            flow.Controls.Add(grid);

            // группы и хосты
            var services = new (string Group, string Host)[] {
                ("YouTube",   "www.youtube.com"),
                ("YouTube",   "redirector.googlevideo.com"),
                ("YouTube",   "i.ytimg.com"),
                ("Discord",   "discord.com"),
                ("Discord",   "gateway.discord.gg"),
                ("Discord",   "eeu.discord.media"),
                ("Аниме",     "animevost.org"),
                ("Кино",      "kinobase.org"),
                ("Торренты",  "rutracker.org"),
                ("Telegram",  "telegram.org"),
                ("Фазма",     "api.kineticgames.com"),
                ("Фазма",     "ns.photonengine.io"),
                ("ИИ",        "chatgpt.com"),
                ("Контроль",  "github.com"),
            };

            grid.Rows.Clear();
            foreach (var s in services)
                grid.Rows.Add(s.Group, s.Host, "—");

            btn.Click += (s, e) =>
            {
                /*
                 * Одна кнопка — два состояния:
                 *   «Проверить всё» → запускает проверку
                 *   «Стоп»          → прерывает её
                 * Раньше кнопка блокировалась до конца цикла, и одно
                 * зависшее соединение оставляло вечное «проверяю...».
                 */
                if (servicesRunning)
                {
                    servicesCancel = true;
                    btn.Text = "останавливаю...";
                    btn.Enabled = false;
                    return;
                }

                servicesRunning = true;
                servicesCancel = false;
                btn.Text = "Стоп";
                summary.Text = "";
                summary.ForeColor = C.Dim;

                for (int i = 0; i < grid.Rows.Count; i++)
                    grid.Rows[i].Cells[2].Value = "…";

                var th = new Thread(() =>
                {
                    int ok = 0, fail = 0, skipped = 0;

                    for (int i = 0; i < services.Length; i++)
                    {
                        int row = i;

                        // остановка по кнопке — сразу выходим
                        if (servicesCancel)
                        {
                            skipped = services.Length - i;
                            break;
                        }

                        string st = CheckHostTls(services[i].Host);

                        if (servicesCancel)
                        {
                            skipped = services.Length - i;
                            break;
                        }

                        string shown;
                        Color col;

                        if (st.StartsWith("OK"))
                        {
                            ok++;
                            shown = st.Replace("OK  ", "");
                            col = C.Green;
                        }
                        else if (st.Contains("таймаут"))
                        {
                            fail++;
                            shown = "таймаут";
                            col = C.Yellow;
                        }
                        else
                        {
                            fail++;
                            shown = "недоступен";
                            col = ColRedOrYellow(st);
                        }

                        try
                        {
                            grid.BeginInvoke(new Action(() =>
                            {
                                if (row < grid.Rows.Count)
                                {
                                    grid.Rows[row].Cells[2].Value = shown;
                                    grid.Rows[row].Cells[2].Style.ForeColor = col;
                                    grid.Rows[row].DefaultCellStyle.ForeColor = C.Fg;
                                }
                            }));
                        }
                        catch { }
                    }

                    bool stopped = servicesCancel;

                    try
                    {
                        grid.BeginInvoke(new Action(() =>
                        {
                            if (stopped)
                            {
                                if (skipped > 0)
                                for (int k = services.Length - skipped; k < services.Length; k++)
                                    if (k < grid.Rows.Count)
                                        grid.Rows[k].Cells[2].Value = "—";

                                summary.Text = "остановлено";
                                summary.ForeColor = C.Yellow;
                            }
                            else
                            {
                                summary.Text = "работает " + ok + " из " +
                                               (ok + fail) +
                                               (fail > 0 ? "  (проблем: " + fail + ")" : "");
                                summary.ForeColor = fail == 0 ? C.Green : C.Yellow;
                            }

                            servicesRunning = false;
                            servicesCancel = false;
                            btn.Enabled = true;
                            btn.Text = "Проверить всё";
                            btn.Invalidate();
                        }));
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };
        }

        /// <summary>Красный для явной ошибки, жёлтый для отказа — визуальная разница.</summary>
        static Color ColRedOrYellow(string st)
        {
            return st.Contains("отказ") || st.Contains("сброс") ? C.Yellow : C.Red;
        }

        DataGridView MakeGrid()
        {
            var g = new DataGridView();
            g.BackgroundColor = C.Bg2;
            g.GridColor = C.Bg2;
            g.BorderStyle = BorderStyle.None;
            g.AllowUserToAddRows = false;
            g.AllowUserToResizeRows = false;
            g.AllowUserToResizeColumns = false;
            g.ReadOnly = true;
            g.RowHeadersVisible = false;
            g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            g.EnableHeadersVisualStyles = false;
            g.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            g.MultiSelect = false;
            g.RowTemplate.Height = 32;
            g.ScrollBars = ScrollBars.Vertical;

            // чередование строк — легче читать
            g.AlternatingRowsDefaultCellStyle.BackColor =
                Color.FromArgb(19, 19, 24);

            g.ColumnHeadersDefaultCellStyle.BackColor = C.Bg;
            g.ColumnHeadersDefaultCellStyle.ForeColor = C.Dim;
            g.ColumnHeadersDefaultCellStyle.SelectionBackColor = C.Bg;
            g.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 8f, FontStyle.Bold);
            g.ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 0, 0, 0);
            g.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            g.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            g.ColumnHeadersHeight = 36;
            g.GridColor = C.Bg3;

            g.DefaultCellStyle.BackColor = C.Bg2;
            g.DefaultCellStyle.ForeColor = C.Fg;
            g.DefaultCellStyle.SelectionBackColor = Color.FromArgb(40, 40, 52);
            g.DefaultCellStyle.SelectionForeColor = C.Fg;
            g.DefaultCellStyle.Font = new Font("Segoe UI", 9f);
            g.DefaultCellStyle.Padding = new Padding(10, 0, 6, 0);

            // сетка без вертикальных линий
            g.AdvancedCellBorderStyle.Left = DataGridViewAdvancedCellBorderStyle.None;
            g.AdvancedCellBorderStyle.Right = DataGridViewAdvancedCellBorderStyle.None;
            g.AdvancedCellBorderStyle.Top = DataGridViewAdvancedCellBorderStyle.None;
            g.AdvancedCellBorderStyle.Bottom =
                DataGridViewAdvancedCellBorderStyle.Single;

            g.Columns.Add("host", "ХОСТ");
            g.Columns.Add("status", "СТАТУС");
            g.Columns.Add("addr", "АДРЕС");
            g.Columns[0].FillWeight = 50;
            g.Columns[1].FillWeight = 30;
            g.Columns[2].FillWeight = 20;
            return g;
        }

        // ─────────────────────────────────────────
        //  Диагностика
        // ─────────────────────────────────────────
        void BuildDiagnostics()
        {
            int y = 0;

            AddTitle("ДИАГНОСТИКА ОКРУЖЕНИЯ", ref y);
            AddText("Что мешает обходу и что можно исправить", ref y);
            y += 8;

            var btn = MakeButton("Проверить", true);
            btn.Location = new Point(0, y);
            flow.Controls.Add(btn);

            // кнопка «Исправить» — рядом, появляется при проблемах
            fixBtn = MakeButton("Исправить", false);
            fixBtn.Width = 120;
            fixBtn.Location = new Point(140, y);
            fixBtn.Visible = false;
            flow.Controls.Add(fixBtn);

            var summary = new Label();
            summary.Text = "";
            summary.ForeColor = C.Dim;
            summary.AutoSize = true;
            summary.Location = new Point(275, y + 10);
            flow.Controls.Add(summary);
            y += 46;

            // контейнер для карточек
            var host = new Panel();
            host.BackColor = C.Bg;
            host.Location = new Point(0, y);
            host.Size = new Size(LayoutWidth, 10);
            flow.Controls.Add(host);



            btn.Click += (s, e) =>
            {
                btn.Enabled = false;
                btn.Text = "проверяю...";
                summary.Text = "";
                host.Controls.Clear();

                var th = new Thread(() =>
                {
                    var results = RunDiagnostics();

                    try
                    {
                        host.BeginInvoke(new Action(() =>
                        {
                            int bad = 0;
                            int warns = 0;
                            int fixable = 0;
                            int py2 = 0;

                            foreach (var r in results)
                            {
                                // карточка проверки
                                var row = new Panel();
                                row.BackColor = C.Bg2;
                                row.Location = new Point(0, py2);
                                row.Size = new Size(LayoutWidth - 24, 52);
                                row.Paint += (ss, ee) =>
                                {
                                    var g = ee.Graphics;
                                    g.SmoothingMode = SmoothingMode.AntiAlias;
                                    var rc = new Rectangle(0, 0, row.Width - 1, row.Height - 1);
                                    using (var path = FlatButton.RR(rc, 8))
                                    using (var b = new SolidBrush(C.Bg2))
                                        g.FillPath(b, path);
                                };

                                // иконка статуса: ✓ / ! / ✗
                                Color stateColor;
                                string stateChar;
                                if (!r.Ok) { stateColor = C.Red; stateChar = "✗"; }
                                else if (r.Warning) { stateColor = C.Yellow; stateChar = "!"; }
                                else { stateColor = C.Green; stateChar = "✓"; }

                                var icon = new Label();
                                icon.Text = stateChar;
                                icon.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
                                icon.ForeColor = stateColor;
                                icon.TextAlign = ContentAlignment.MiddleCenter;
                                icon.Size = new Size(30, 30);
                                icon.Location = new Point(10, 12);
                                icon.BackColor = Color.Transparent;
                                row.Controls.Add(icon);

                                // название
                                var name = new Label();
                                name.Text = r.Name;
                                name.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
                                name.ForeColor = C.Fg;
                                name.AutoSize = true;
                                name.BackColor = Color.Transparent;
                                name.Location = new Point(44, 9);
                                row.Controls.Add(name);

                                bool hasAdvice = r.Advice.Length > 0 && (!r.Ok || r.Warning);

                                // статус
                                var st = new Label();
                                st.Text = r.Status;
                                st.Font = new Font("Segoe UI", 8.5f);
                                st.ForeColor = !r.Ok ? C.Red
                                    : (r.Warning ? C.Yellow : C.Green);
                                st.AutoSize = true;
                                st.BackColor = Color.Transparent;
                                st.Location = new Point(44, 28);
                                row.Controls.Add(st);

                                // совет — отдельной строкой ниже
                                if (hasAdvice)
                                {
                                    row.Height = 72;

                                    var adv = new Label();
                                    adv.Text = "→ " + r.Advice;
                                    adv.Font = new Font("Segoe UI", 8f);
                                    adv.ForeColor = Color.FromArgb(200, 180, 90);
                                    adv.AutoSize = false;
                                    adv.BackColor = Color.Transparent;
                                    adv.Size = new Size(Math.Max(100, row.Width - 60), 16);
                                    adv.Location = new Point(44, 48);
                                    row.Controls.Add(adv);
                                }

                                host.Controls.Add(row);
                                py2 += row.Height + 6;

                                if (!r.Ok) bad++;
                                if (r.Warning) warns++;
                                if (r.Fixable) fixable++;
                            }

                            host.Height = Math.Max(10, py2 + 4);
                            flow.Height = host.Bottom + 30;

                            var parts = new List<string>();
                            if (bad > 0) parts.Add("проблем: " + bad);
                            if (warns > 0) parts.Add("замечаний: " + warns);

                            if (parts.Count == 0)
                            {
                                summary.Text = "всё в порядке";
                                summary.ForeColor = C.Green;
                            }
                            else
                            {
                                summary.Text = string.Join("   ", parts.ToArray());
                                summary.ForeColor = bad > 0 ? C.Red : C.Yellow;
                            }

                            // показываем кнопку рядом с «Проверить»
                            if (fixBtn != null)
                            {
                                fixBtn.Visible = (fixable > 0 && (bad > 0 || warns > 0));

                                if (!fixWired)
                                {
                                    fixBtn.Click += (s2, e2) => RunFixes(fixBtn, summary);
                                    fixWired = true;
                                }
                            }

                            btn.Enabled = true;
                            btn.Text = "Проверить заново";
                            btn.Invalidate();
                            btn.Update();
                        }));
                    }
                    catch { }
                });
                th.IsBackground = true;
                th.Start();
            };
        }

        // ─────────────────────────────────────────
        //  Результат проверки
        // ─────────────────────────────────────────
        class DiagResult
        {
            public string Name;
            public bool Ok;
            public string Status;
            public string Advice = "";
            public bool Warning = false;   // не ошибка, но стоит знать
            public bool Fixable = false;   // можно исправить кнопкой
        }

        List<DiagResult> RunDiagnostics()
        {
            var list = new List<DiagResult>();

            // 1. Base Filtering Engine
            string bfe = CheckService("BFE");
            list.Add(new DiagResult
            {
                Name = "Base Filtering Engine",
                Ok = bfe == "Running",
                Status = bfe == "Running" ? "работает" : bfe,
                Advice = bfe == "Running" ? "" : "Служба обязательна для WinDivert"
            });

            // 2. Драйвер WinDivert
            string wd = CheckService("WinDivert");
            bool wdOk = wd == "Running" || wd == "не найден";
            list.Add(new DiagResult
            {
                Name = "Драйвер WinDivert",
                Ok = wdOk,
                Status = wd == "не найден" ? "не загружен (норма)" : wd,
                Advice = wdOk ? "" : "Остановите зависший драйвер"
                , Fixable = true
            });

            /*
             * 2b. Файлы драйвера.
             *
             * Движок кладёт WinDivert.dll и WinDivert64.sys рядом с
             * egrsplitcore.exe. Если .sys нет или он битый, служба
             * остаётся в состоянии «остановлен», а движок падает
             * с ошибкой WinDivertOpen. Проверяем и версию .dll.
             */
            string wdDll = Path.Combine(appDir, "WinDivert.dll");
            string wdSys = Path.Combine(appDir, "WinDivert64.sys");
            string wdSys32 = Path.Combine(appDir, "WinDivert32.sys");

            bool dllOk = File.Exists(wdDll);
            bool sysOk = File.Exists(wdSys) || File.Exists(wdSys32);

            string wdVer = "—";
            long wdSize = 0;
            try
            {
                if (dllOk)
                {
                    var fvi = System.Diagnostics.FileVersionInfo.GetVersionInfo(wdDll);
                    if (!string.IsNullOrEmpty(fvi.FileVersion))
                        wdVer = fvi.FileVersion;
                    wdSize = new FileInfo(wdDll).Length;
                }
            }
            catch { }

            var wdDetail = new StringBuilder();
            if (dllOk) wdDetail.Append("dll " + (wdSize / 1024) + " КБ");
            else wdDetail.Append("dll НЕТ");
            wdDetail.Append(", ");
            wdDetail.Append(sysOk ? "sys есть" : "sys НЕТ");
            if (wdVer != "—") wdDetail.Append(", v" + wdVer);

            list.Add(new DiagResult
            {
                Name = "Файлы WinDivert",
                Ok = dllOk && sysOk,
                Status = wdDetail.ToString(),
                Advice = (dllOk && sysOk) ? ""
                       : "Не хватает файлов драйвера рядом с egrsplitcore.exe"
            });

            /*
             * 2c. Путь драйвера в реестре.
             *
             * Приём из zapret2 (windivert_common.rs): служба может
             * числиться RUNNING, но указывать на файл, которого уже
             * нет — например папку перенесли. Тогда драйвер работает
             * со старым экземпляром, а новый движок не может открыть
             * WinDivert. Сверяем ImagePath службы с реальным файлом.
             */
            string wdPathStatus = "не проверено";
            bool wdPathOk = true;
            try
            {
                string img = ReadServiceImagePath("WinDivert");
                if (img.Length == 0)
                {
                    wdPathStatus = "служба не зарегистрирована (норма)";
                }
                else
                {
                    /*
                     * Windows пишет путь в форме \??\C:\... —
                     * префикс \??\ (или \DosDevices\) надо убрать,
                     * иначе File.Exists всегда даёт false.
                     */
                    string real = img.Trim('"', ' ');
                    if (real.StartsWith(@"\??\")) real = real.Substring(4);
                    else if (real.StartsWith(@"\DosDevices\")) real = real.Substring(12);

                    bool exists = File.Exists(real);
                    wdPathOk = exists;
                    wdPathStatus = exists
                        ? "указывает на существующий файл"
                        : "путь БИТЫЙ: " + real;
                }
            }
            catch { wdPathStatus = "не удалось прочитать"; }

            list.Add(new DiagResult
            {
                Name = "Путь драйвера",
                Ok = wdPathOk,
                Status = wdPathStatus,
                Advice = wdPathOk ? ""
                       : "Перерегистрируйте драйвер: перезапустите EGRESS от администратора"
            });

            // 3. Системный прокси
            bool proxyOn = IsProxyEnabled();
            list.Add(new DiagResult
            {
                Name = "Системный прокси",
                Ok = !proxyOn,
                Status = proxyOn ? "включён" : "выключен",
                Advice = proxyOn ? "Прокси перехватывает трафик до обхода" : ""
            });

            // 4. TCP timestamps
            bool ts = TCPTimestampsEnabled();
            list.Add(new DiagResult
            {
                Name = "TCP timestamps",
                Ok = ts,
                Status = ts ? "включены" : "выключены",
                Advice = ts ? "" : "Нужны для работы фейков (fooling=ts)"
                , Fixable = true
            });

            // 5. VPN — адаптеры, процессы, службы
            string vpn = FindVpnService();
            string route = CheckDefaultRoute();

            string vpnStatus;
            string vpnAdvice = "";
            bool vpnOk;

            if (vpn.Length == 0 && route.Length == 0)
            {
                vpnOk = true;
                vpnStatus = "не найдены";
            }
            else if (route.Length > 0)
            {
                vpnOk = false;
                vpnStatus = "маршрут через VPN: " + route;
                vpnAdvice = "Весь трафик идёт через туннель, обход не работает";
            }
            else
            {
                vpnOk = true;          // маршрут обычный — не мешает
                vpnStatus = vpn;
                vpnAdvice = "Запущен, но трафик идёт напрямую — обходу не мешает";
            }

            list.Add(new DiagResult
            {
                Name = "VPN",
                Ok = vpnOk,
                Status = vpnStatus,
                Advice = vpnAdvice,
                Warning = (vpn.Length > 0 && route.Length == 0),
                Fixable = (vpn.Length > 0 && route.Length == 0)
            });

            // 6. Конфликты
            string conflict = FindConflict();
            list.Add(new DiagResult
            {
                Name = "Конфликтующие программы",
                Ok = conflict.Length == 0,
                Status = conflict.Length == 0 ? "не найдены" : conflict,
                Advice = conflict.Length == 0 ? "" : "Могут ломать обход, закройте их"
            });

            /*
             * 6b. Другие обходчики.
             *
             * Отдельная проверка: два DPI-обхода одновременно не
             * работают — WinDivert не даёт встать второму обработчику
             * на тот же фильтр. Один из них молча не работает,
             * и это выглядит как «обход включён, а сайты рвутся».
             */
            bool dpiFixable;
            string dpiApps = FindDpiBypassApps(out dpiFixable);
            list.Add(new DiagResult
            {
                Name = "Другие обходчики",
                Ok = dpiApps.Length == 0,
                Status = dpiApps.Length == 0 ? "не найдены" : dpiApps,
                Advice = dpiApps.Length == 0 ? ""
                       : "Работают вместе с EGRESS — один из обходов не действует. Закройте их",
                Fixable = dpiFixable
            });

            // 7. Движок
            string exe = Path.Combine(appDir, "egrsplitcore.exe");
            bool exeOk = File.Exists(exe);
            list.Add(new DiagResult
            {
                Name = "Движок",
                Ok = exeOk,
                Status = exeOk ? "найден" : "ОТСУТСТВУЕТ",
                Advice = exeOk ? "" : "Файл egrsplitcore.exe не найден"
            });

            // 8. Списки
            string listsDir = Path.Combine(appDir, "lists");
            bool listsOk = Directory.Exists(listsDir);
            int nLists = 0;
            if (listsOk)
            {
                try { nLists = Directory.GetFiles(listsDir, "hosts-*.txt").Length; }
                catch { }
            }
            list.Add(new DiagResult
            {
                Name = "Списки доменов",
                Ok = listsOk && nLists > 0,
                Status = listsOk ? nLists + " файлов" : "НЕТ ПАПКИ",
                Advice = (listsOk && nLists > 0) ? "" : "Проверьте папку lists"
            });

            // 9. Стратегии
            string stratDir = Path.Combine(appDir, "config", "strategies");
            bool stratOk = Directory.Exists(stratDir);
            int nStrat = 0;
            if (stratOk)
            {
                try { nStrat = Directory.GetFiles(stratDir, "*.json").Length; }
                catch { }
            }
            list.Add(new DiagResult
            {
                Name = "Стратегии",
                Ok = stratOk && nStrat > 0,
                Status = stratOk ? nStrat + " правил" : "НЕТ ПАПКИ",
                Advice = (stratOk && nStrat > 0) ? "" : "Проверьте config/strategies"
            });

            // 10. Сертификаты
            string cs = CertsStatus();
            bool certsOk = cs.Contains("3 из 3");
            list.Add(new DiagResult
            {
                Name = "Сертификаты",
                Ok = certsOk,
                Status = cs,
                Advice = certsOk ? "" : "Установите на вкладке Основные"
                , Fixable = true
            });

            // 11. hosts
            bool hostsOn = HostsApplied();
            list.Add(new DiagResult
            {
                Name = "Подмена hosts",
                Ok = hostsOn,
                Status = hostsOn ? "применена" : "не применена",
                Advice = hostsOn ? "" : "Нужна для превью YouTube"
                , Fixable = true
            });

            // 12. Права администратора
            bool admin = IsAdmin();
            list.Add(new DiagResult
            {
                Name = "Права администратора",
                Ok = admin,
                Status = admin ? "есть" : "НЕТ",
                Advice = admin ? "" : "Запустите программу от имени администратора"
            });

            // 13. Кеш Discord
            /*
             * Discord держит в кеше старые данные, и после смены
             * конфигурации голосовой канал может не подниматься —
             * клиент берёт устаревший адрес. Zapret чистит Cache,
             * Code Cache и GPUCache через service.bat; повторяем это.
             */
            long cacheMb = 0;
            bool cacheExists = false;
            foreach (var ver in new[] { "discord", "discordptb", "discordcanary" })
            {
                foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
                {
                    string p2 = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        ver, sub);
                    if (!Directory.Exists(p2)) continue;
                    cacheExists = true;
                    try
                    {
                        foreach (var f in new DirectoryInfo(p2).EnumerateFiles("*",
                                     SearchOption.AllDirectories))
                            cacheMb += f.Length;
                    }
                    catch { }
                }
            }
            cacheMb = cacheMb / (1024 * 1024);

            list.Add(new DiagResult
            {
                Name = "Кеш Discord",
                Ok = !cacheExists || cacheMb < 200,
                Status = cacheExists ? (cacheMb + " МБ") : "не найден",
                Advice = cacheMb >= 200 ? "Большой кеш — очистите, если голос не работает"
                       : "",
                Fixable = cacheExists
            });

            return list;
        }

        // ─────────────────────────────────────────
        //  DNS и защита от подмены (DNS-over-HTTPS)
        // ─────────────────────────────────────────
        /*
         * Провайдер перехватывает UDP/53 и подсовывает заглушки
         * (8.47.69.0 / 8.6.112.0): запрос к 1.1.1.1 и 9.9.9.9 тоже
         * возвращает 0 записей. Смена DNS-сервера бесполезна —
         * нужен DNS-over-HTTPS по TCP 443.
         *
         * БЕЗОПАСНОСТЬ: перед любым изменением сохраняем снимок
         * текущих настроек. Если после включения DoH разрешение имён
         * не работает — откатываемся автоматически. Пользователь
         * без интернета не остаётся.
         */

        /// <summary>Снимок DNS-настроек одного интерфейса.</summary>
        class DnsSnapshot
        {
            public int Index;
            public string[] Servers = new string[0];
            public bool WasAutomatic;
        }

        readonly System.Collections.Generic.List<DnsSnapshot> dnsBackup =
            new System.Collections.Generic.List<DnsSnapshot>();

        /// <summary>Читает текущие DNS-серверы активных интерфейсов.</summary>
        System.Collections.Generic.List<DnsSnapshot> ReadDnsState()
        {
            var list = new System.Collections.Generic.List<DnsSnapshot>();
            try
            {
                foreach (var a in System.Net.NetworkInformation.NetworkInterface
                             .GetAllNetworkInterfaces())
                {
                    if (a.OperationalStatus != System.Net.NetworkInformation
                            .OperationalStatus.Up) continue;
                    if (a.NetworkInterfaceType == System.Net.NetworkInformation
                            .NetworkInterfaceType.Loopback) continue;

                    var snap = new DnsSnapshot();
                    snap.Index = a.GetIPProperties() != null
                        ? (int)a.GetIPProperties().GetIPv4Properties().Index : -1;
                    if (snap.Index < 0) continue;

                    var dns = new System.Collections.Generic.List<string>();
                    foreach (var s in a.GetIPProperties().DnsAddresses)
                        if (s.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                            dns.Add(s.ToString());

                    snap.Servers = dns.ToArray();
                    snap.WasAutomatic = dns.Count == 0;
                    list.Add(snap);
                }
            }
            catch { }
            return list;
        }

        /// <summary>Краткое описание текущего DNS для экрана.</summary>
        string DnsSummary()
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var s in ReadDnsState())
            {
                if (s.Servers.Length == 0) continue;
                parts.Add(string.Join(", ", s.Servers));
            }
            return parts.Count == 0 ? "автоматически (DHCP)"
                                    : string.Join("  |  ", parts.ToArray());
        }

        /// <summary>
        /// Проверяет, разрешается ли имя вообще. Нужен для контроля
        /// «не остались ли без интернета».
        /// </summary>
        static bool DnsWorks()
        {
            try
            {
                var addrs = System.Net.Dns.GetHostAddresses("www.google.com");
                return addrs != null && addrs.Length > 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// Прямой DNS-запрос через DoH (HTTPS на 443), МИНУЯ системный
        /// резолвер.
        ///
        /// Зачем: провайдер перехватывает и UDP/53, и TCP/53, поэтому
        /// проверка через system DNS всегда показывает заглушку.
        /// Запрос к DoH-серверу по 443 обход не перехватывает —
        /// и видно, отдаёт ли Cloudflare настоящий адрес.
        ///
        /// Возвращает IPv4-адрес или null, если запрос не удался.
        /// </summary>
        static string DohResolve(string host, string dohServer)
        {
            try
            {
                // ── 1. DNS-запрос в двоичном виде (RFC 1035) ──
                var msg = new System.Collections.Generic.List<byte>();
                msg.Add(0x00); msg.Add(0x00);        // ID
                msg.Add(0x01); msg.Add(0x00);        // flags: standard query
                msg.Add(0x00); msg.Add(0x01);        // QDCOUNT
                msg.Add(0x00); msg.Add(0x00);        // ANCOUNT
                msg.Add(0x00); msg.Add(0x00);        // NSCOUNT
                msg.Add(0x00); msg.Add(0x00);        // ARCOUNT
                foreach (var label in host.Split('.'))
                {
                    msg.Add((byte)label.Length);
                    foreach (char c in label) msg.Add((byte)c);
                }
                msg.Add(0x00);                        // конец имени
                msg.Add(0x00); msg.Add(0x01);        // type A
                msg.Add(0x00); msg.Add(0x01);        // class IN

                // ── 2. HTTPS POST на DoH-сервер ──
                var psi = new ProcessStartInfo("powershell",
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" +
                    "$b=[byte[]]@(" + string.Join(",", msg.ToArray()) + ");" +
                    "try { $r = Invoke-WebRequest -Uri 'https://" + dohServer +
                    "/dns-query' -Method Post -Body $b " +
                    "-ContentType 'application/dns-message' -Headers @{accept='application/dns-message'} " +
                    "-TimeoutSec 8 -UseBasicParsing -ErrorAction Stop;" +
                    "[Convert]::ToBase64String($r.Content) } catch { '' }\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var p = Process.Start(psi);
                string b64 = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(12000);
                if (b64.Length == 0) return null;

                // ── 3. разбор ответа: ищем A-запись ──
                byte[] resp = Convert.FromBase64String(b64);
                int ancount = (resp[6] << 8) | resp[7];
                if (ancount <= 0) return null;

                int idx = 12;
                // пропускаем вопрос
                while (idx < resp.Length && resp[idx] != 0)
                    idx += resp[idx] + 1;
                idx += 5;   // 0x00 + type(2) + class(2)

                for (int a = 0; a < ancount && idx + 12 <= resp.Length; a++)
                {
                    // сжатое имя (2 байта) или полное
                    if ((resp[idx] & 0xC0) == 0xC0) idx += 2;
                    else while (idx < resp.Length && resp[idx] != 0) idx += resp[idx] + 1;

                    if (idx + 10 > resp.Length) break;
                    int type = (resp[idx] << 8) | resp[idx + 1];
                    int rdlen = (resp[idx + 8] << 8) | resp[idx + 9];
                    idx += 10;

                    if (type == 1 && rdlen == 4 && idx + 4 <= resp.Length)
                        return resp[idx] + "." + resp[idx + 1] + "." +
                               resp[idx + 2] + "." + resp[idx + 3];

                    idx += rdlen;
                }
                return null;
            }
            catch { return null; }
        }

        /// <summary>Смотрит, отдаётся ли домену заглушка вместо адреса.</summary>
        static bool IsStubbed(string host)
        {
            try
            {
                var addrs = System.Net.Dns.GetHostAddresses(host);
                foreach (var a in addrs)
                {
                    string ip = a.ToString();
                    if (ip.StartsWith("8.47.69.") || ip.StartsWith("8.6.112."))
                        return true;
                }
                return addrs == null || addrs.Length == 0;
            }
            catch { return true; }
        }

        // ─────────────────────────────────────────
        //  DNS: выбор сервера и проверка на заглушки
        // ─────────────────────────────────────────
        /*
         * Почему не DoH.
         *
         * На этой сети провайдер перехватывает UDP/53 и TCP/53:
         * любой запрос к 1.1.1.1 или 8.8.8.8 возвращает заглушки
         * 8.47.69.0 / 8.6.112.0. При этом 9.9.9.9 (Quad9) отдаёт
         * НАСТОЯЩИЕ адреса по обычному UDP — проверено 5 из 5.
         *
         * Значит DoH не нужен и неудобен (требует прав на реестр,
         * перезапуска службы). Достаточно выбрать сервер,
         * который не перехвачен.
         */

        /*
         * DNS-серверы на выбор.
         *
         * На этой сети провайдер перехватывает UDP/53 по АДРЕСУ
         * назначения: запросы к самым популярным серверам (Cloudflare,
         * Google, AdGuard, Яндекс) до них не доходят — провайдер
         * отвечает сам и подсовывает заглушки 8.47.69.x / 8.6.112.x.
         * Quad9, OpenDNS и менее известные серверы не перехвачены.
         *
         * Проверено прямым опросом: 47.69/8.6.112 не вернули.
         */
        static readonly string[][] DnsChoices = {
            new[] { "9.9.9.9", "149.112.112.112" },          // Quad9
            new[] { "149.112.112.112", "9.9.9.9" },          // Quad9 (обратный)
            new[] { "208.67.222.222", "208.67.220.220" },    // OpenDNS
            new[] { "76.76.2.0", "76.76.10.0" },             // ControlD
            new[] { "45.90.28.0", "45.90.30.0" },            // NextDNS
            new[] { "185.228.168.9", "185.228.169.9" },      // CleanBrowsing
            new[] { "1.1.1.1", "1.0.0.1" },                  // Cloudflare (перехвачен)
            new[] { "8.8.8.8", "8.8.4.4" }                   // Google (перехвачен)
        };

        static readonly string[] DnsChoiceNames = {
            "Quad9 — 9.9.9.9 (рекомендую)",
            "Quad9 — 149.112.112.112",
            "OpenDNS — 208.67.222.222",
            "ControlD — 76.76.2.0",
            "NextDNS — 45.90.28.0",
            "CleanBrowsing — 185.228.168.9",
            "Cloudflare — 1.1.1.1 (перехвачен)",
            "Google — 8.8.8.8 (перехвачен)"
        };

        /// <summary>
        /// Отправляет A-запрос прямо на сервер (UDP/53) в обход
        /// системного резолвера. Возвращает первый IPv4 или null.
        /// </summary>
        static string QueryDnsDirect(string server, string host)
        {
            try
            {
                using (var udp = new System.Net.Sockets.UdpClient())
                {
                    udp.Client.ReceiveTimeout = 4000;

                    var msg = new System.Collections.Generic.List<byte>();
                    msg.Add(0xAB); msg.Add(0xCD);   // ID
                    msg.Add(0x01); msg.Add(0x00);   // flags
                    msg.Add(0x00); msg.Add(0x01);   // QDCOUNT
                    msg.Add(0x00); msg.Add(0x00);
                    msg.Add(0x00); msg.Add(0x00);
                    msg.Add(0x00); msg.Add(0x00);
                    foreach (var label in host.Split('.'))
                    {
                        msg.Add((byte)label.Length);
                        foreach (char c in label) msg.Add((byte)c);
                    }
                    msg.Add(0x00);
                    msg.Add(0x00); msg.Add(0x01);   // type A
                    msg.Add(0x00); msg.Add(0x01);   // class IN

                    byte[] req = msg.ToArray();
                    udp.Send(req, req.Length, server, 53);

                    var ep = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                    byte[] resp = udp.Receive(ref ep);
                    if (resp == null || resp.Length < 12) return null;

                    int ancount = (resp[6] << 8) | resp[7];
                    int idx = 12;
                    while (idx < resp.Length && resp[idx] != 0)
                        idx += resp[idx] + 1;
                    idx += 5;   // 0x00, type(2), class(2)

                    for (int a = 0; a < ancount && idx + 12 <= resp.Length; a++)
                    {
                        if ((resp[idx] & 0xC0) == 0xC0) idx += 2;
                        else while (idx < resp.Length && resp[idx] != 0)
                            idx += resp[idx] + 1;

                        if (idx + 10 > resp.Length) break;
                        int type = (resp[idx] << 8) | resp[idx + 1];
                        int rdlen = (resp[idx + 8] << 8) | resp[idx + 9];
                        idx += 10;

                        if (type == 1 && rdlen == 4 && idx + 4 <= resp.Length)
                            return resp[idx] + "." + resp[idx + 1] + "." +
                                   resp[idx + 2] + "." + resp[idx + 3];

                        idx += rdlen;
                    }
                    return null;
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// Проверяет сервер на доменах, которые провайдер подменяет.
        /// Возвращает «чистых» из «всего» и сам текст для экрана.
        /// </summary>
        static string CheckDnsServer(string[] servers, out int clean, out int total)
        {
            string[] probes = { "itch.io", "frankerfacez.com", "signal.org", "klipy.com" };
            clean = 0;
            total = probes.Length;

            var lines = new StringBuilder();
            foreach (var h in probes)
            {
                string ip = null;
                // пробуем основной, потом второй
                foreach (var s in servers)
                {
                    ip = QueryDnsDirect(s, h);
                    if (ip != null) break;
                }

                bool ok = ip != null && !IsStubIp(ip);
                if (ok) clean++;

                lines.AppendLine("  " + (ok ? "✓" : "✗") + " " + h + " → " + (ip ?? "нет ответа"));
            }
            return lines.ToString().Trim();
        }

        /// <summary>
        /// Ставит выбранные DNS-серверы на активные интерфейсы.
        /// Перед этим проверяет, что сервер не отдаёт заглушки.
        /// </summary>
        string ApplyDnsServer(string[] servers, bool force)
        {
            if (!IsAdmin()) return "нужны права администратора";

            int clean, total;
            string detail = CheckDnsServer(servers, out clean, out total);

            if (clean == 0 && !force)
            {
                /*
                 * Не просто «отдаёт заглушки», а объясняем ПОЧЕМУ
                 * и что делать. Пользователь иначе думает, что
                 * программа сломалась.
                 */
                bool popular = servers[0] == "1.1.1.1" || servers[0] == "1.0.0.1" ||
                               servers[0] == "8.8.8.8" || servers[0] == "8.8.4.4";

                var msg = new StringBuilder();
                msg.AppendLine("✗ Этот сервер перехвачен провайдером (0 из " + total + ").");
                msg.AppendLine(detail);
                msg.AppendLine("");
                if (popular)
                {
                    msg.AppendLine("Запрос до " + servers[0] + " не доходит: провайдер");
                    msg.AppendLine("отвечает сам и подсовывает заглушки. Если поставить");
                    msg.AppendLine("его, адреса будут те же — установка бесполезна.");
                    msg.AppendLine("");
                }
                msg.Append("Работающие серверы: Quad9, OpenDNS, ControlD, "
                         + "NextDNS, CleanBrowsing.");
                return msg.ToString();
            }

            // снимок для отката
            if (dnsBackup.Count == 0) dnsBackup.AddRange(ReadDnsState());

            var sb = new StringBuilder();
            try
            {
                foreach (var s in ReadDnsState())
                {
                    string alias = InterfaceAliasOf(s.Index);
                    if (alias == null) continue;

                    RunPowershell(
                        "Set-DnsClientServerAddress -InterfaceIndex " + s.Index +
                        " -ServerAddresses ('" + string.Join("','", servers) + "')");
                    sb.AppendLine("DNS: " + string.Join(", ", servers) + " на «" + alias + "»");
                }

                RestartDnsClient();
                RunPowershell("Clear-DnsClientCache");
                Thread.Sleep(1500);

                if (!DnsWorks())
                {
                    string restored = RestoreDns();
                    return "Интернет не отвечает — настройки возвращены.\n" + restored;
                }

                sb.AppendLine("Проверка сервера: " + clean + " из " + total + " чистых");
                sb.AppendLine(detail);
                return sb.ToString().Trim();
            }
            catch (Exception ex)
            {
                string restored = RestoreDns();
                return "ошибка: " + ex.Message + "\n" + restored;
            }
        }

        /// <summary>
        /// true, если адрес — заглушка провайдера
        /// (8.47.69.0 и 8.6.112.0 и их соседи по /24).
        /// </summary>
        static bool IsStubIp(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            return ip.StartsWith("8.47.69.") || ip.StartsWith("8.6.112.");
        }

        /// <summary>Первый адрес домена (для отчёта «до/после»).</summary>
        static string FirstIp(string host)
        {
            try
            {
                var addrs = System.Net.Dns.GetHostAddresses(host);
                foreach (var a in addrs)
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        return a.ToString();
                return "—";
            }
            catch { return "—"; }
        }

        /// <summary>
        /// Включает DNS-over-HTTPS.
        /// Возвращает текст для экрана; при неудаче откатывается сам.
        /// </summary>
        string EnableDoh()
        {
            if (!IsAdmin())
                return "нужны права администратора";

            // снимок для отката — только если ещё не снимали
            if (dnsBackup.Count == 0)
                dnsBackup.AddRange(ReadDnsState());

            var sb = new StringBuilder();
            try
            {
                var ifaces = ReadDnsState();
                if (ifaces.Count == 0) return "нет активных интерфейсов";

                foreach (var s in ifaces)
                {
                    string alias = InterfaceAliasOf(s.Index);
                    if (alias == null) continue;

                    RunPowershell(
                        "Set-DnsClientServerAddress -InterfaceIndex " + s.Index +
                        " -ServerAddresses ('1.1.1.1','1.0.0.1')");
                    sb.AppendLine("DNS: 1.1.1.1, 1.0.0.1 на «" + alias + "»");
                }

                // включаем DoH (отключение отката на UDP — важно,
                // иначе Windows снова вернётся к заглушкам).
                // Перехватываем текст ошибки, чтобы показать причину.
                string dohErr = "";
                try
                {
                    var psi = new ProcessStartInfo("powershell",
                        "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" +
                        "$e=''; foreach ($ip in @('1.1.1.1','1.0.0.1','8.8.8.8','8.8.4.4')) { " +
                        "try { Set-DnsClientDohServerAddress -ServerAddress $ip " +
                        "-AutoUpgrade $true -AllowFallbackToUdp $false -ErrorAction Stop } " +
                        "catch { $e = $e + $_.Exception.Message + '; ' } }; Write-Output $e\"");
                    psi.CreateNoWindow = true;
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    var dp = Process.Start(psi);
                    dohErr = dp.StandardOutput.ReadToEnd().Trim();
                    dp.WaitForExit(15000);
                }
                catch { }

                // перезапуск службы: без него Windows не подхватит DoH
                RestartDnsClient();
                RunPowershell("Clear-DnsClientCache");
                Thread.Sleep(1500);

                /*
                 * Проверяем, что DoH РЕАЛЬНО включился.
                 *
                 * Раньше код писал «DoH включён» безусловно, хотя
                 * PowerShell мог отказать (нет прав на Dnscache).
                 * Пользователь видел успех, а AutoUpgrade оставался False
                 * и провайдер по-прежнему отдавал заглушки.
                 */
                if (!DohActuallyEnabled())
                {
                    string restored = RestoreDns();
                    string why = dohErr.Length > 0 ? "Причина: " + dohErr
                                                   : "Причина: Windows не применил настройку.";
                    return "DoH не включился.\n" + why + "\n" + restored;
                }

                // ── контроль: не остались ли без интернета ──
                if (!DnsWorks())
                {
                    string restored = RestoreDns();
                    return "DoH не заработал — настройки возвращены.\n" + restored;
                }

                sb.AppendLine("DoH включён");
                return sb.ToString().Trim();
            }
            catch (Exception ex)
            {
                string restored = RestoreDns();
                return "ошибка: " + ex.Message + "\n" + restored;
            }
        }

        /// <summary>
        /// Проверяет, что DoH действительно включён на уровне системы
        /// (AutoUpgrade = True у наших серверов).
        ///
        /// ВАЖНО: результат PowerShell печатает «True» с большой буквы
        /// и с переводами строк. Раньше искали «true» в нижнем регистре
        /// после ToLower — это работало, но проверка шла ПОСЛЕ
        /// записи, и при отказе прав всё равно показывала успех.
        /// Возвращаем строго: найдено ли True у ЛЮБОГО сервера.
        /// </summary>
        static bool DohActuallyEnabled()
        {
            try
            {
                var psi = new ProcessStartInfo("powershell",
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" +
                    "(Get-DnsClientDohServerAddress | Where-Object { $_.ServerAddress -eq '1.1.1.1' } " +
                    "| Select-Object -First 1).AutoUpgrade\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var p = Process.Start(psi);
                string outp = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(8000);

                // True / $true / TRUE / 1 — всё это «включено»
                string low = outp.ToLowerInvariant();
                return low.Contains("true") || outp.Trim() == "1";
            }
            catch { return false; }
        }

        /// <summary>
        /// Перезапускает службу DNS-клиента: без этого Windows
        /// не подхватывает смену DoH до перелогина. Именно из-за этого
        /// настройка «слетала» при повторном заходе в настройки.
        /// </summary>
        static void RestartDnsClient()
        {
            try
            {
                var psi = new ProcessStartInfo("powershell",
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" +
                    "Restart-Service -Name Dnscache -Force -ErrorAction SilentlyContinue\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var p = Process.Start(psi);
                p.WaitForExit(10000);
            }
            catch { }
        }

        /// <summary>
        /// Возвращает DNS к тому, что было до включения DoH.
        /// Вызывается и вручную, и автоматически при сбое.
        /// </summary>
        string RestoreDns()
        {
            if (!IsAdmin()) return "нужны права администратора";

            // если снимка нет — возвращаем автоматическое получение
            var backup = dnsBackup.Count > 0 ? dnsBackup : ReadDnsState();
            try
            {
                foreach (var s in backup)
                {
                    if (s.WasAutomatic || s.Servers.Length == 0)
                        RunPowershell("Set-DnsClientServerAddress -InterfaceIndex " +
                                      s.Index + " -ResetServerAddresses");
                    else
                        RunPowershell("Set-DnsClientServerAddress -InterfaceIndex " +
                                      s.Index + " -ServerAddresses ('" +
                                      string.Join("','", s.Servers) + "')");
                }

                // автообновление DoH выключаем, иначе останется включённым
                RunPowershell(
                    "foreach ($ip in @('1.1.1.1','1.0.0.1','8.8.8.8','8.8.4.4')) { " +
                    "try { Set-DnsClientDohServerAddress -ServerAddress $ip " +
                    "-AutoUpgrade $false -ErrorAction Stop } catch { } }");

                RunPowershell("Clear-DnsClientCache");
                Thread.Sleep(800);

                dnsBackup.Clear();
                return DnsWorks() ? "DNS восстановлен" : "DNS восстановлен (проверьте сеть)";
            }
            catch (Exception ex) { return "ошибка отката: " + ex.Message; }
        }

        /// <summary>Имя интерфейса по индексу (для сообщений).</summary>
        static string InterfaceAliasOf(int index)
        {
            try
            {
                foreach (var a in System.Net.NetworkInformation.NetworkInterface
                             .GetAllNetworkInterfaces())
                {
                    if (a.OperationalStatus != System.Net.NetworkInformation
                            .OperationalStatus.Up) continue;
                    var props = a.GetIPProperties();
                    if (props == null) continue;
                    var v4 = props.GetIPv4Properties();
                    if (v4 != null && v4.Index == index) return a.Name;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Запускает PowerShell-команду скрыто, ждёт завершения.</summary>
        static void RunPowershell(string command)
        {
            try
            {
                var psi = new ProcessStartInfo("powershell",
                    "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" +
                    command.Replace("\"", "\\\"") + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var p = Process.Start(psi);
                p.WaitForExit(15000);
            }
            catch { }
        }

        bool IsAdmin()
        {
            return Program.IsAdmin();
        }

        // ── кеш Discord ──
        /// <summary>Кеш, который чистит zapret: Cache, Code Cache, GPUCache.</summary>
        static readonly string[] DiscordCacheDirs = { "Cache", "Code Cache", "GPUCache" };

        /// <summary>Версии Discord, у которых может быть кеш.</summary>
        static readonly string[] DiscordFlavors = { "discord", "discordptb", "discordcanary" };

        /// <summary>Размер кеша Discord в мегабайтах.</summary>
        static long DiscordCacheSize()
        {
            long total = 0;
            string ro = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (var ver in DiscordFlavors)
                foreach (var sub in DiscordCacheDirs)
                {
                    string p = Path.Combine(ro, ver, sub);
                    if (!Directory.Exists(p)) continue;
                    try
                    {
                        foreach (var f in new DirectoryInfo(p).EnumerateFiles("*",
                                     SearchOption.AllDirectories))
                        {
                            total += f.Length;
                        }
                    }
                    catch { }
                }
            return total / (1024 * 1024);
        }

        /// <summary>
        /// Закрывает Discord и удаляет кеш.
        /// Аккаунт, сервера и настройки не затрагиваются — только кеш.
        /// </summary>
        static bool ClearDiscordCache()
        {
            bool any = false;

            // закрываем Discord, иначе папки заняты
            foreach (var name in new[] { "Discord", "DiscordPTB", "DiscordCanary" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try { p.Kill(); p.WaitForExit(3000); } catch { }
                    }
                }
                catch { }
            }

            string ro = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            foreach (var ver in DiscordFlavors)
                foreach (var sub in DiscordCacheDirs)
                {
                    string p = Path.Combine(ro, ver, sub);
                    if (!Directory.Exists(p)) continue;
                    try
                    {
                        Directory.Delete(p, true);
                        any = true;
                    }
                    catch
                    {
                        // папка может быть занята — пробуем очистить содержимое
                        try
                        {
                            foreach (var f in Directory.GetFiles(p))
                                try { File.Delete(f); } catch { }
                            any = true;
                        }
                        catch { }
                    }
                }

            return any;
        }

        bool IsProxyEnabled()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (k == null) return false;
                    var v = k.GetValue("ProxyEnable");
                    return v != null && Convert.ToInt32(v) == 1;
                }
            }
            catch { return false; }
        }

        bool TCPTimestampsEnabled()
        {
            try
            {
                var psi = new ProcessStartInfo("netsh",
                    "interface tcp show global");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                var p = Process.Start(psi);
                string outp = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);
                return outp.ToLower().Contains("timestamps") &&
                       outp.ToLower().Contains("enabled");
            }
            catch { return false; }
        }

        /// <summary>
        /// Ищет активные VPN. Проверяет четыре источника:
        /// адаптеры, процессы, службы, маршрут по умолчанию.
        /// </summary>
        string FindVpnService()
        {
            var found = new List<string>();

            // ── 1. Сетевые адаптеры TAP/TUN/WireGuard ──
            try
            {
                var psi = new ProcessStartInfo("powershell",
                    "-NoProfile -Command \"" +
                    "Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and " +
                    "($_.InterfaceDescription -match 'TAP-Windows|WireGuard|Wintun|Tunnel|OpenVPN|NordLynx|Tailscale|ZeroTier') } | " +
                    "Select-Object -ExpandProperty InterfaceDescription\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(4000);

                foreach (var l in o.Split('\n'))
                {
                    string s = l.Trim();
                    if (s.Length > 3 && !found.Contains(s))
                        found.Add(s);
                }
            }
            catch { }

            // ── 2. Процессы VPN-клиентов ──
            try
            {
                string[] procs = {
                    "openvpn", "wireguard", "wg", "nordvpn", "protonvpn",
                    "sing-box", "xray", "v2ray", "clash", "nekoray",
                    "outline", "tailscale", "zerotier", "softether",
                    "amnezia", "warp-svc", "openvpn-gui"
                };

                var psi = new ProcessStartInfo("tasklist");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd().ToLower();
                p.WaitForExit(4000);

                foreach (var pr in procs)
                {
                    if (o.Contains(pr + ".exe"))
                    {
                        string label = pr + ".exe";
                        if (!found.Contains(label)) found.Add(label);
                    }
                }
            }
            catch { }

            // ── 3. Службы: только RUNNING, точные имена ──
            try
            {
                string[] svcs = {
                    "WireGuard", "OpenVPN", "OpenVPNService",
                    "NordVPN", "ProtonVPN", "AmneziaVPN-service",
                    "CloudflareWARP", "Tailscale", "ZeroTierOneService",
                    "sing-box", "softethervpnserver"
                };

                foreach (var sv in svcs)
                {
                    string st = CheckService(sv);
                    if (st == "Running")
                    {
                        string label = sv + " (служба)";
                        if (!found.Contains(label)) found.Add(label);
                    }
                }
            }
            catch { }

            if (found.Count == 0) return "";
            return string.Join(", ", found.ToArray());
        }

        /// <summary>
        /// Проверяет, идёт ли трафик через VPN по маршруту по умолчанию.
        /// Возвращает описание шлюза или пусто.
        /// </summary>
        string CheckDefaultRoute()
        {
            try
            {
                var psi = new ProcessStartInfo("powershell",
                    "-NoProfile -Command \"" +
                    "$r = Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1; " +
                    "if ($r) { $a = Get-NetAdapter -InterfaceIndex $r.ifIndex -ErrorAction SilentlyContinue; " +
                    "Write-Output ($a.InterfaceDescription + ' | ' + $r.NextHop) }\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                var p = Process.Start(psi);
                string o = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(4000);

                if (o.Length == 0) return "";

                string low = o.ToLower();
                if (low.Contains("tap") || low.Contains("wireguard") ||
                    low.Contains("wintun") || low.Contains("tunnel"))
                    return o;

                return "";
            }
            catch { return ""; }
        }

        /// <summary>
        /// Другие DPI-обходчики — их нельзя держать запущенными
        /// одновременно с EGRESS.
        ///
        /// Почему: WinDivert открывает обработчик на фильтр, и второй
        /// процесс на тот же слой не встаёт. Один из обходов просто
        /// не работает, причём молча — интернет «есть», а сайты рвутся.
        /// Список взят из zapret2 (conflicts.rs).
        /// </summary>
        static readonly string[][] DpiBypassApps = {
            new[] { "winws",        "zapret v1 (Flowseal)" },
            new[] { "winws2",       "zapret v2 (winws2)" },
            new[] { "goodbyedpi",   "GoodbyeDPI" },
            new[] { "spoofdpi",     "SpoofDPI" },
            new[] { "byedpi",       "ByeDPI" },
            new[] { "ciadpi",       "ByeDPI (ciadpi)" }
        };

        static readonly string[] DpiBypassServices = {
            "zapret", "GoodbyeDPI", "winws", "winws2"
        };

        /// <summary>
        /// Находит запущенные чужие обходчики.
        /// Возвращает имена найденных или пустую строку.
        /// </summary>
        string FindDpiBypassApps(out bool fixable)
        {
            fixable = false;
            var found = new List<string>();

            // 1) процессы
            foreach (var app in DpiBypassApps)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(app[0]))
                    {
                        found.Add(app[1] + " (PID " + p.Id + ")");
                        fixable = true;
                    }
                }
                catch { }
            }

            // 2) службы
            foreach (var svc in DpiBypassServices)
            {
                try
                {
                    string st = CheckService(svc);
                    if (st == "Running")
                    {
                        found.Add("служба " + svc);
                        fixable = true;
                    }
                }
                catch { }
            }

            return found.Count == 0 ? "" : string.Join(", ", found.ToArray());
        }

        /// <summary>
        /// Читает ImagePath службы из реестра. Пустая строка —
        /// службы нет.
        /// </summary>
        static string ReadServiceImagePath(string name)
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                           @"SYSTEM\CurrentControlSet\Services\" + name))
                {
                    if (key == null) return "";
                    object v = key.GetValue("ImagePath");
                    return v == null ? "" : v.ToString();
                }
            }
            catch { return ""; }
        }

        string FindConflict()
        {
            try
            {
                string[] bad = {
                    "AdguardSvc", "Killer", "SmartByte", "TracSrvWrapper", "EPWD"
                };
                var found = new List<string>();

                foreach (var b in bad)
                {
                    string st = CheckService(b);
                    if (st != "не найден" && st == "Running")
                        found.Add(b);
                }
                return found.Count == 0 ? "" : string.Join(", ", found.ToArray());
            }
            catch { return ""; }
        }

        /// <summary>Проверяет хост: TCP + TLS. Не блокирует UI.</summary>
        /// <summary>
        /// Исправляет то, что можно исправить автоматически.
        /// </summary>
        void RunFixes(FlatButton fix, Label summary)
        {
            fix.Enabled = false;
            fix.Text = "исправляю...";
            summary.Text = "";
            summary.ForeColor = C.Dim;

            var th = new Thread(() =>
            {
                var done = new List<string>();
                var failed = new List<string>();

                // 1. зависший WinDivert
                try
                {
                    string wd = CheckService("WinDivert");
                    if (wd != "не найден" && wd != "Running")
                    {
                        RunHidden("sc", "stop WinDivert");
                        done.Add("драйвер WinDivert остановлен");
                    }
                    else if (wd == "Running")
                    {
                        // работает — нормально, ничего не делаем
                    }
                }
                catch { failed.Add("WinDivert"); }

                // 2. TCP timestamps
                try
                {
                    if (!TCPTimestampsEnabled())
                    {
                        RunHidden("netsh",
                            "interface tcp set global timestamps=enabled");
                        done.Add("TCP timestamps включены");
                    }
                }
                catch { failed.Add("TCP timestamps"); }

                // 3. сертификаты
                try
                {
                    string cs = CertsStatus();
                    if (!cs.Contains("3 из 3"))
                    {
                        if (InstallCerts())
                            done.Add("сертификаты установлены");
                        else
                            failed.Add("сертификаты (нужен админ)");
                    }
                }
                catch { failed.Add("сертификаты"); }

                // 4. hosts
                try
                {
                    if (!HostsApplied())
                    {
                        if (ApplyHosts())
                            done.Add("hosts применены");
                        else
                            failed.Add("hosts (нужен админ)");
                    }
                }
                catch { failed.Add("hosts"); }

                // 5. VPN-службы и процессы
                try
                {
                    string vpn = FindVpnService();
                    if (vpn.Length > 0)
                    {
                        var res = StopAllVpn();
                        if (res.stopped > 0)
                            done.Add("VPN остановлен (" + res.stopped + ")");
                        if (res.failed > 0)
                            failed.Add("VPN не остановился (" + res.failed +
                                       ") — нужны права администратора");
                    }
                }
                catch { failed.Add("VPN"); }

                // 6. права администратора — только предупредить
                if (!IsAdmin())
                    failed.Add("права администратора (запустите от админа)");

                /*
                 * 7. Кеш Discord.
                 *
                 * Чистим ТОЛЬКО после явного согласия: это данные
                 * пользователя, и Discord придётся закрыть.
                 * Спросить надо из UI-потока, поэтому вопрос задаём
                 * здесь до BeginInvoke, а результат потом покажем.
                 */
                bool cacheCleared = false;
                long cacheMb = DiscordCacheSize();
                if (cacheMb > 0)
                {
                    DialogResult answer = DialogResult.No;
                    try
                    {
                        Invoke(new Action(() =>
                        {
                            answer = MessageBox.Show(
                                "Очистить кеш Discord (" + cacheMb + " МБ)?\n\n" +
                                "Discord будет закрыт, кеш удалён.\n" +
                                "Аккаунт, сервера и настройки не затрагиваются.\n\n" +
                                "Помогает, если голос не подключается.",
                                "EGRESS — кеш Discord",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                        }));

                        if (answer == DialogResult.Yes)
                            cacheCleared = ClearDiscordCache();
                    }
                    catch { }
                }

                // показываем результат
                try
                {
                    fix.BeginInvoke(new Action(() =>
                    {
                        if (done.Count == 0 && failed.Count == 0)
                        {
                            summary.Text = "нечего исправлять";
                            summary.ForeColor = C.Green;
                        }                        else
                        {
                            var sb = new StringBuilder();
                            if (done.Count > 0)
                                sb.Append("исправлено: " + string.Join(", ", done.ToArray()));
                            if (cacheCleared)
                                sb.Append((sb.Length > 0 ? "  |  " : "") + "кеш Discord очищен");
                            if (failed.Count > 0)
                            {
                                if (sb.Length > 0) sb.Append("  |  ");
                                sb.Append("требует внимания: " +
                                    string.Join(", ", failed.ToArray()));
                            }
                            summary.Text = sb.ToString();
                            summary.ForeColor = failed.Count > 0 ? C.Red : C.Green;
                        }

                        fix.Enabled = true;
                        fix.Text = "Исправить";
                    }));
                }
                catch { }
            });
            th.IsBackground = true;
            th.Start();
        }

        /// <summary>Известные VPN-службы, которые можно остановить.</summary>
        static readonly string[] VpnServices = {
            "WireGuard", "OpenVPN", "OpenVPNService", "OpenVPNServiceInteractive",
            "NordVPN", "ProtonVPN", "ProtonVPNService",
            "AmneziaVPN-service", "CloudflareWARP",
            "Tailscale", "ZeroTierOneService",
            "sing-box", "SoftEtherVPNServer", "SoftEtherVPNClient"
        };

        /// <summary>Процессы VPN-клиентов.</summary>
        static readonly string[] VpnProcesses = {
            "openvpn", "openvpn-gui", "wireguard", "nordvpn",
            "protonvpn", "sing-box", "xray", "v2ray", "clash",
            "nekoray", "tailscale", "zerotier", "amnezia",
            "warp-svc", "Cloudflare WARP"
        };

        /// <summary>
        /// Останавливает все найденные VPN-службы и процессы.
        /// Возвращает: (остановлено, не удалось).
        /// </summary>
        (int stopped, int failed) StopAllVpn()
        {
            int stopped = 0;
            int failed = 0;

            // 1. службы
            foreach (var sv in VpnServices)
            {
                string st = CheckService(sv);
                if (st == "Running")
                {
                    RunHidden("sc", "stop \"" + sv + "\"");
                    Thread.Sleep(700);

                    string after = CheckService(sv);
                    if (after != "Running") stopped++;
                    else failed++;
                }
            }

            // 2. процессы
            foreach (var pr in VpnProcesses)
            {
                try
                {
                    var psi = new ProcessStartInfo("taskkill",
                        "/IM \"" + pr + ".exe\" /F");
                    psi.CreateNoWindow = true;
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    var p = Process.Start(psi);
                    p.WaitForExit(3000);
                    if (p.ExitCode == 0) stopped++;
                }
                catch { }
            }

            return (stopped, failed);
        }

        /// <summary>Запускает команду без окна.</summary>
        static void RunHidden(string exe, string args)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                var p = Process.Start(psi);
                p.WaitForExit(8000);
            }
            catch { }
        }

        /// <summary>
        /// Проверяет хост: TCP + TLS без валидации сертификата.
        /// Так работают проверки «открывается ли» — важно лишь,
        /// что сервер ответил TLS-приветствием.
        /// </summary>
        /// <summary>
        /// Проверяет хост: TCP + TLS без валидации сертификата.
        /// </summary>
        string CheckHostTls(string host)
        {
            var sw = Stopwatch.StartNew();
            System.Net.Sockets.TcpClient tcp = null;

            try
            {
                tcp = new System.Net.Sockets.TcpClient();
                tcp.SendTimeout = 4000;
                tcp.ReceiveTimeout = 4000;

                var task = tcp.ConnectAsync(host, 443);
                if (!task.Wait(4000))
                    return "таймаут";

                if (!tcp.Connected)
                    return "недоступен";

                // отключаем проверку отзыва и цепочки на уровне процесса
                System.Net.ServicePointManager.CheckCertificateRevocationList = false;
                System.Net.ServicePointManager.SecurityProtocol =
                    System.Net.SecurityProtocolType.Tls12;

                using (var ssl = new System.Net.Security.SslStream(
                    tcp.GetStream(), false, RemoteCertificateValidation))
                {
                    ssl.ReadTimeout = 4000;
                    ssl.WriteTimeout = 4000;

                    /*
                     * AuthenticateAsClient сам по себе не имеет таймаута:
                     * ReadTimeout на SslStream от зависшего рукопожатия
                     * не спасает. На «мёртвом» хосте (iptables DROP)
                     * проверка висела вечно, и кнопка оставалась
                     * в «проверяю...». Отдельный таймаут решает это.
                     */
                    var auth = ssl.AuthenticateAsClientAsync(host, null,
                        System.Security.Authentication.SslProtocols.Tls12, false);
                    if (!auth.Wait(4000))
                        return "таймаут";
                }

                sw.Stop();
                return "OK  " + sw.ElapsedMilliseconds + " мс";
            }
            catch (TimeoutException)
            {
                return "таймаут";
            }
            catch (System.Net.Sockets.SocketException)
            {
                return "недоступен";
            }
            catch (System.Security.Authentication.AuthenticationException)
            {
                // TLS не прошёл, но TCP соединился — хост отвечает
                sw.Stop();
                return "OK  " + sw.ElapsedMilliseconds + " мс";
            }
            catch (AggregateException)
            {
                return "таймаут";
            }
            catch (Exception)
            {
                return "ошибка";
            }
            finally
            {
                if (tcp != null)
                {
                    try { tcp.Close(); } catch { }
                }
            }
        }

        /// <summary>Принимает любой сертификат — проверяем лишь доступность.</summary>
        static bool RemoteCertificateValidation(
            object sender,
            System.Security.Cryptography.X509Certificates.X509Certificate cert,
            System.Security.Cryptography.X509Certificates.X509Chain chain,
            System.Net.Security.SslPolicyErrors errors)
        {
            return true;
        }

        string CheckService(string name)
        {
            try
            {
                var sc = new System.ServiceProcess.ServiceController(name);
                return sc.Status.ToString() == "Running" ? "Running" : sc.Status.ToString();
            }
            catch { return "не найден"; }
        }

        // ─────────────────────────────────────────
        //  Списки
        // ─────────────────────────────────────────
        void BuildLists()
        {
            int y = 0;

            AddTitle("СПИСКИ ДОМЕНОВ", ref y);
            AddText("Файлы в папке lists. Нажмите ✎ для редактирования. "
                  + "Добавленные домены подхватываются сами, перезапуск не нужен.", ref y);
            y += 6;

            /*
             * Поиск домена по всем спискам: в каком файле он лежит.
             * Нужен, чтобы не открывать 20 файлов и не искать вручную.
             * Учитывает поддомены: запрос rbxcdn найдёт rbxcdn.net.
             */
            var findBox = new NiceBox(false);
            findBox.Size = new Size(Math.Min(LayoutWidth - 130, 340), 34);
            findBox.Location = new Point(0, y);
            flow.Controls.Add(findBox);

            var findBtn = MakeButton("Найти", true);
            findBtn.Size = new Size(110, 34);
            findBtn.Location = new Point(findBox.Right + 10, y);
            flow.Controls.Add(findBtn);
            y += 42;

            var findResult = new Label();
            findResult.Text = "";
            findResult.ForeColor = C.Dim;
            findResult.AutoSize = false;
            findResult.Size = new Size(LayoutWidth, 40);
            findResult.Location = new Point(0, y);
            findResult.Font = new Font("Segoe UI", 8.5f);
            flow.Controls.Add(findResult);
            y += 44;

            var grid = MakeGrid();
            grid.Columns.Clear();
            grid.Columns.Add("file", "ФАЙЛ");
            grid.Columns.Add("count", "ДОМЕНОВ");
            grid.Columns.Add("edit", "");
            grid.Columns[0].FillWeight = 62;
            grid.Columns[1].FillWeight = 20;
            grid.Columns[2].FillWeight = 18;

            // колонка с карандашом — свои кнопки
            grid.Columns[2].DefaultCellStyle.Alignment =
                DataGridViewContentAlignment.MiddleCenter;

            grid.Location = new Point(0, y);
            grid.Size = new Size(LayoutWidth, FlowHeight - y - 10);
            grid.Anchor = AnchorStyles.Top | AnchorStyles.Left |
                          AnchorStyles.Right | AnchorStyles.Bottom;
            grid.CellContentClick += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != 2) return;
                string file = grid.Rows[e.RowIndex].Cells[0].Value as string;
                if (string.IsNullOrEmpty(file)) return;
                OpenInSystemEditor(file);
            };

            // двойной клик по любой строке — тоже открыть
            grid.CellDoubleClick += (s, e) =>
            {
                if (e.RowIndex < 0) return;
                string file = grid.Rows[e.RowIndex].Cells[0].Value as string;
                if (string.IsNullOrEmpty(file)) return;
                OpenInSystemEditor(file);
            };
            flow.Controls.Add(grid);

            string lists = Path.Combine(appDir, "lists");
            if (Directory.Exists(lists))
            {
                foreach (var f in Directory.GetFiles(lists, "*.txt"))
                {
                    int n = 0;
                    try
                    {
                        foreach (var l in File.ReadAllLines(f))
                            if (l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")) n++;
                    }
                    catch { }
                    grid.Rows.Add(Path.GetFileName(f), n, "✎");
                }
            }

            /*
             * Поиск по файлам. Находит и точное совпадение, и поддомены:
             * запрос «rbxcdn» покажет файл, где есть rbxcdn.net,
             * запрос «www.youtube.com» — файл с youtube.com.
             */
            Action doFind = () =>
            {
                string q = findBox.Text.Trim().ToLower();
                if (q.Length == 0)
                {
                    findResult.Text = "";
                    return;
                }

                var hits = new List<string>();
                var listsDir = Path.Combine(appDir, "lists");
                if (Directory.Exists(listsDir))
                {
                    foreach (var f in Directory.GetFiles(listsDir, "*.txt"))
                    {
                        try
                        {
                            foreach (var l in File.ReadAllLines(f))
                            {
                                string d = l.Trim();
                                if (d.Length == 0 || d.StartsWith("#")) continue;
                                d = d.ToLower();

                                /*
                                 * Три вида совпадения:
                                 *   1) точное:           youtube.com     -> youtube.com
                                 *   2) запрос — поддомен: www.youtube.com -> youtube.com
                                 *   3) запрос — часть:    rbxcdn          -> rbxcdn.net
                                 */
                                bool match = d == q ||
                                             d.EndsWith("." + q) ||
                                             q.EndsWith("." + d) ||
                                             d.Contains(q);

                                if (match)
                                {
                                    string file = Path.GetFileName(f);
                                    if (!hits.Contains(file))
                                        hits.Add(file);
                                    break;
                                }
                            }
                        }
                        catch { }
                    }
                }

                if (hits.Count == 0)
                {
                    findResult.Text = "«" + q + "» — не найден ни в одном списке";
                    findResult.ForeColor = C.Yellow;
                }
                else
                {
                    findResult.Text = "«" + q + "» — " + string.Join(",  ", hits.ToArray());
                    findResult.ForeColor = C.Green;

                    // подсвечиваем строки таблицы с найденными файлами
                    foreach (DataGridViewRow row in grid.Rows)
                    {
                        string file = row.Cells[0].Value as string;
                        bool hit = file != null && hits.Contains(file);
                        row.DefaultCellStyle.BackColor = hit
                            ? Color.FromArgb(32, 48, 38)
                            : C.Bg2;
                    }
                }
            };

            findBtn.Click += (s, e) => doFind();
            findBox.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; doFind(); }
            };
        }

        /// <summary>Открывает файл в редакторе Windows (Блокнот по умолчанию).</summary>
        void OpenInSystemEditor(string fileName)
        {
            try
            {
                string full = Path.Combine(appDir, "lists", fileName);
                if (!File.Exists(full))
                {
                    MessageBox.Show("Файл не найден:\n" + full, "EGRESS",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                // ассоциация Windows: .txt → Блокнот (или то, что выбрал пользователь)
                var psi = new ProcessStartInfo(full);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось открыть файл:\n" + ex.Message,
                    "EGRESS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>Окно редактирования списка доменов.</summary>
        void OpenListEditor(string fileName)
        {
            string full = Path.Combine(appDir, "lists", fileName);

            var w = new Form();
            w.Text = "EGRESS — " + fileName;
            w.Size = new Size(560, 640);
            w.MinimumSize = new Size(420, 400);
            w.StartPosition = FormStartPosition.CenterParent;
            w.BackColor = C.Bg;
            w.ForeColor = C.Fg;
            w.Font = new Font("Segoe UI", 9f);

            // шапка
            var bar = new Panel();
            bar.Dock = DockStyle.Top;
            bar.Height = 50;
            bar.BackColor = C.Bg2;
            bar.Padding = new Padding(12, 8, 12, 8);
            w.Controls.Add(bar);

            var lblCount = new Label();
            lblCount.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            lblCount.ForeColor = C.Fg;
            lblCount.AutoSize = true;
            lblCount.Location = new Point(12, 15);
            bar.Controls.Add(lblCount);

            // ── низ: кнопки (Dock.Bottom) ──
            var foot = new Panel();
            foot.Dock = DockStyle.Bottom;
            foot.Height = 56;
            foot.BackColor = C.Bg2;
            w.Controls.Add(foot);

            // ── поле в остатке (Dock.Fill) ──
            var box = new NiceBox(true);
            box.Dock = DockStyle.Fill;

            var pad = new Panel();
            pad.Dock = DockStyle.Fill;
            pad.BackColor = C.Bg;
            pad.Padding = new Padding(14, 12, 14, 10);
            pad.Controls.Add(box);
            w.Controls.Add(pad);

            var btnSave = new FlatButton();
            btnSave.Text = "Сохранить";
            btnSave.Primary = true;
            btnSave.Size = new Size(130, 34);
            btnSave.Location = new Point(12, 11);

            var btnCancel = new FlatButton();
            btnCancel.Text = "Отмена";
            btnCancel.Size = new Size(110, 34);
            btnCancel.Location = new Point(152, 11);

            var status = new Label();
            status.Text = "";
            status.ForeColor = C.Green;
            status.AutoSize = true;
            status.Location = new Point(275, 21);
            foot.Controls.Add(status);

            // загрузка
            try
            {
                string[] lines = File.ReadAllLines(full);
                var sb = new StringBuilder();
                foreach (var l in lines)
                {
                    // пропускаем комментарии при показе? нет — показываем всё
                    sb.AppendLine(l);
                }
                box.Text = sb.ToString().TrimEnd();
            }
            catch (Exception ex)
            {
                box.Text = "";
                status.Text = "не прочитать: " + ex.Message;
                status.ForeColor = C.Red;
            }

            Action updateCount = () =>
            {
                int n = 0;
                foreach (var l in box.Text.Split('\n'))
                    if (l.Trim().Length > 0 && !l.TrimStart().StartsWith("#")) n++;
                lblCount.Text = n + " доменов";
            };
            updateCount();
            box.Inner.TextChanged += (s, e) => updateCount();

            btnSave.Click += (s, e) =>
            {
                try
                {
                    // чистим пустые строки в конце
                    string txt = box.Text.Replace("\r\n", "\n").TrimEnd() + "\n";
                    File.WriteAllText(full, txt, new UTF8Encoding(false));
                    status.ForeColor = C.Green;
                    status.Text = "сохранено";
                    w.DialogResult = DialogResult.OK;
                    w.Close();
                }
                catch (Exception ex)
                {
                    status.ForeColor = C.Red;
                    status.Text = "ошибка: " + ex.Message;
                }
            };
            btnCancel.Click += (s, e) => w.Close();

            foot.Controls.Add(btnSave);
            foot.Controls.Add(btnCancel);

            // Ctrl+S
            w.KeyPreview = true;
            w.KeyDown += (s, e) =>
            {
                if (e.Control && e.KeyCode == Keys.S)
                {
                    w.DialogResult = DialogResult.OK;
                    e.Handled = true;
                }
            };

            w.ShowDialog(this);
        }

        // ─────────────────────────────────────────
        //  Подбор
        // ─────────────────────────────────────────
        void BuildPicker()
        {
            int y = 0;

            AddTitle("ПОДБОР СТРАТЕГИИ", ref y);
            AddText("Найдите рабочий приём для проблемного хоста", ref y);
            y += 6;

            var txt = new TextBox();
            txt.BackColor = C.Bg3;
            txt.ForeColor = C.Fg;
            txt.BorderStyle = BorderStyle.FixedSingle;
            txt.Width = 280;
            txt.Font = new Font("Segoe UI", 10f);
            txt.Location = new Point(0, y);
            flow.Controls.Add(txt);

            var btn = MakeButton("Подобрать", true);
            btn.Location = new Point(290, y - 1);
            btn.Click += (s, e) =>
            {
                string host = txt.Text.Trim();
                if (host.Length == 0)
                {
                    MessageBox.Show("Введите имя хоста.", "EGRESS");
                    return;
                }
                try
                {
                    var sw = Stopwatch.StartNew();
                    using (var tcp = new System.Net.Sockets.TcpClient())
                    {
                        var task = tcp.ConnectAsync(host, 443);
                        if (task.Wait(5000))
                            MessageBox.Show("Соединение устанавливается за " +
                                sw.ElapsedMilliseconds + " мс", "EGRESS");
                        else
                            MessageBox.Show("Таймаут соединения", "EGRESS");
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Ошибка: " + ex.Message, "EGRESS");
                }
            };
            flow.Controls.Add(btn);
        }

        // ─────────────────────────────────────────
        //  Стратегии
        // ─────────────────────────────────────────
        /*
         * Редактор config\strategies\*.json.
         *
         * Слева — список стратегий, справа — поля выбранной:
         * приоритет, списки, фейк (SNI + TTL), разрез (позиция + seqovl).
         *
         * Правим ТОЛЬКО поля, которыми действительно управляет
         * стратегия. Числовые параметры движка (TTL по умолчанию,
         * повторы, порты) живут в engine.json и здесь не дублируются.
         */
        // ─────────────────────────────────────────
        //  Стратегии
        // ─────────────────────────────────────────
        /*
         * Редактор config\strategies\*.json.
         *
         * Показывает и правит ВСЕ приёмы стратегии:
         *   - общие: включена, приоритет, список доменов
         *   - фейк:  включён, SNI, TTL, порча TCP timestamp
         *   - разрез: включён, позиция, перекрытие, паттерн
         *   - прочее: обнулять IP ID, не пропускать оригинал
         *
         * ВАЖНО: значения меняются ВО ВСЕХ вариантах автоподбора,
         * а не только в первом. Раньше регулярка ReplaceFirst
         * меняла единственное вхождение, и у 10-youtube-4k
         * из 5 вариантов правился только первый.
         */
        void BuildStrategies()
        {
            int y = 0;

            AddTitle("СТРАТЕГИИ", ref y);
            AddText("Какая стратегия сработает для домена: файлы config\\strategies", ref y);
            y += 6;

            // ── список стратегий ──
            var grid = MakeGrid();
            grid.Columns.Clear();
            grid.Columns.Add("name", "СТРАТЕГИЯ");
            grid.Columns.Add("prio", "ПРИОРИТЕТ");
            grid.Columns.Add("items", "СПИСОК");
            grid.Columns.Add("en", "ВКЛ");
            grid.Columns[0].FillWeight = 34;
            grid.Columns[1].FillWeight = 16;
            grid.Columns[2].FillWeight = 38;
            grid.Columns[3].FillWeight = 12;
            grid.Columns[1].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            grid.Columns[3].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

            grid.Location = new Point(0, y);
            grid.Size = new Size(LayoutWidth, 260);
            grid.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            flow.Controls.Add(grid);
            y += 270;

            // ── поля редактирования ──
            AddTitle("НАСТРОЙКИ СТРАТЕГИИ", ref y);
            y += 4;

            var lblName = new Label();
            lblName.Text = "выберите стратегию";
            lblName.ForeColor = C.Fg;
            lblName.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
            lblName.AutoSize = true;
            lblName.Location = new Point(0, y);
            flow.Controls.Add(lblName);

            var lblVariants = new Label();
            lblVariants.Text = "";
            lblVariants.ForeColor = C.Dim;
            lblVariants.AutoSize = true;
            lblVariants.Font = new Font("Segoe UI", 8f);
            lblVariants.Location = new Point(260, y + 4);
            flow.Controls.Add(lblVariants);
            y += 32;

            int colW = 152;
            int rowH = 56;

            var boxPrio = new NiceBox(false);
            var boxItems = new NiceBox(false);
            var boxSni = new NiceBox(false);
            var boxTtl = new NiceBox(false);
            var boxAt = new NiceBox(false);
            var boxOvl = new NiceBox(false);
            var boxPattern = new NiceBox(false);

            Action<string, NiceBox, int, int, int> field = (label, box, x, yy, w) =>
            {
                var l = new Label();
                l.Text = label;
                l.ForeColor = C.Dim;
                l.Font = new Font("Segoe UI", 8.5f);
                l.AutoSize = true;
                l.Location = new Point(x, yy);
                flow.Controls.Add(l);
                box.Size = new Size(w, 34);
                box.Location = new Point(x, yy + 18);
                flow.Controls.Add(box);
            };

            field("Приоритет", boxPrio, 0, y, 132);
            field("Список доменов", boxItems, colW, y, 220);
            y += rowH;

            field("Фейковый SNI", boxSni, 0, y, 172);
            field("TTL фейка", boxTtl, colW + 40, y, 100);
            y += rowH;

            /*
             * Три поля в строку. Раньше «Паттерн» начинался на
             * colW*2 = 304 и уходил до 476 — за правый край окна,
             * из-за чего текст обрезался («patterns/tls_google.bi»).
             * Теперь раскладка симметричная и помещается.
             */
            field("Позиция разреза", boxAt, 0, y, 132);
            field("Перекрытие", boxOvl, colW, y, 140);
            field("Паттерн", boxPattern, colW + 148, y, 200);
            y += rowH + 6;

            /*
             * Галочки приёмов.
             *
             * Ширина подбирается под текст: раньше у всех стояло
             * 260 px, а флажки стоят через 180 px — рамки наезжали
             * друг на друга и получалась мазня. Теперь ширина
             * считается по длине подписи, а колонки разнесены.
             */
            Func<string, int, int, CheckBox> mkChk = (text, x, yy) =>
            {
                var c = new DarkCheck();
                c.Text = text;
                c.AutoSize = false;
                int w = 28 + TextRenderer.MeasureText(text, c.Font).Width;
                c.Width = w;
                c.Location = new Point(x, yy);
                flow.Controls.Add(c);
                return c;
            };

            var chkEnabled = mkChk("стратегия включена", 0, y);
            var chkFake = mkChk("фейк", 200, y);
            var chkFool = mkChk("портить timestamp", 290, y);
            y += 30;

            var chkSplit = mkChk("разрез", 0, y);
            var chkIpid = mkChk("обнулять IP ID", 200, y);
            var chkDrop = mkChk("не пропускать оригинал", 290, y);
            y += 32;

            /*
             * Подсказка переносится по словам в пределах раздела —
             * раньше стояло AutoSize=true, и длинная строка обрезалась
             * правым краем окна на полуслове.
             */
            var hint = new Label();
            hint.Text = "Позиция: midsld — середина домена, sni — начало, "
                      + "число — байты. Изменения применяются ко всем "
                      + "вариантам автоподбора.";
            hint.ForeColor = C.Dim;
            hint.AutoSize = false;
            hint.Font = new Font("Segoe UI", 8f);
            hint.Location = new Point(0, y);
            hint.Size = new Size(LayoutWidth, 34);
            flow.Controls.Add(hint);
            y += 38;

            var btnSave = MakeButton("Сохранить", true);
            btnSave.Location = new Point(0, y);
            var btnOpen = MakeButton("Открыть файл", false);
            btnOpen.Location = new Point(130, y);
            var saveInfo = new Label();
            saveInfo.Text = "";
            saveInfo.ForeColor = C.Green;
            saveInfo.AutoSize = true;
            saveInfo.Location = new Point(268, y + 10);
            flow.Controls.Add(saveInfo);
            flow.Controls.Add(btnSave);
            flow.Controls.Add(btnOpen);

            string currentFile = null;
            string currentText = null;

            // ── заполнение полей из выбранного файла ──
            Action loadFields = () =>
            {
                if (currentText == null) return;

                boxPrio.Text = Match(currentText, "\"priority\"\\s*:\\s*(\\d+)", "10");
                boxItems.Text = Match(currentText, "\"items\"\\s*:\\s*\"([^\"]+)\"", "");

                // приёмы
                bool hasFake = currentText.Contains("\"action\": \"fake\"")
                            || currentText.Contains("\"action\":\"fake\"");
                bool hasSplit = currentText.Contains("\"action\": \"split\"")
                             || currentText.Contains("\"action\":\"split\"");
                bool hasDrop = currentText.Contains("\"action\": \"drop\"")
                            || currentText.Contains("\"action\":\"drop\"");
                bool hasIpid = currentText.Contains("\"action\": \"ipid\"")
                            || currentText.Contains("\"action\":\"ipid\"");

                chkFake.Checked = hasFake;
                chkSplit.Checked = hasSplit;
                chkDrop.Checked = hasDrop;
                chkIpid.Checked = hasIpid;
                chkEnabled.Checked = !(currentText.Contains("\"enabled\": false")
                                    || currentText.Contains("\"enabled\":false"));

                boxSni.Text = Match(currentText, "\"sni\"\\s*:\\s*\"([^\"]+)\"", "");
                boxTtl.Text = Match(currentText, "\"ttl\"\\s*:\\s*(\\d+)", "");
                boxAt.Text = Match(currentText, "\"at\"\\s*:\\s*\"([^\"]+)\"", "");
                boxOvl.Text = Match(currentText, "\"seqovl\"\\s*:\\s*(\\d+)", "");
                boxPattern.Text = Match(currentText, "\"pattern\"\\s*:\\s*\"([^\"]+)\"", "");
                chkFool.Checked = currentText.Contains("\"fooling\": \"ts\"")
                               || currentText.Contains("\"fooling\":\"ts\"");

                int nvar = System.Text.RegularExpressions.Regex.Matches(
                    currentText, "\"steps\"\\s*:").Count - 1;
                lblVariants.Text = nvar > 0 ? ("вариантов автоподбора: " + nvar) : "";
            };

            // ── список стратегий ──
            Action reload = () =>
            {
                grid.Rows.Clear();
                string dir = Path.Combine(appDir, "config", "strategies");
                if (!Directory.Exists(dir)) return;
                foreach (var f2 in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        string c2 = File.ReadAllText(f2, Encoding.UTF8);
                        string nm = Match(c2, "\"name\"\\s*:\\s*\"([^\"]+)\"",
                                          Path.GetFileNameWithoutExtension(f2));
                        string pr = Match(c2, "\"priority\"\\s*:\\s*(\\d+)", "");
                        string it = Match(c2, "\"items\"\\s*:\\s*\"([^\"]+)\"", "все домены");
                        string en = (c2.Contains("\"enabled\": false") ||
                                     c2.Contains("\"enabled\":false")) ? "нет" : "да";
                        grid.Rows.Add(nm, pr, it, en);
                    }
                    catch { }
                }
                grid.Sort(grid.Columns[1], System.ComponentModel.ListSortDirection.Descending);
            };

            reload();

            grid.SelectionChanged += (s, e) =>
            {
                if (grid.SelectedRows.Count == 0) return;
                string nm = grid.SelectedRows[0].Cells[0].Value as string;
                if (string.IsNullOrEmpty(nm)) return;

                string dir = Path.Combine(appDir, "config", "strategies");
                currentFile = null;
                foreach (var f2 in Directory.GetFiles(dir, "*.json"))
                {
                    string c2 = File.ReadAllText(f2, Encoding.UTF8);
                    if (Match(c2, "\"name\"\\s*:\\s*\"([^\"]+)\"", "") == nm)
                    {
                        currentFile = f2;
                        currentText = c2;
                        break;
                    }
                }
                if (currentFile == null) return;

                lblName.Text = nm;
                loadFields();
                saveInfo.Text = "";
            };

            btnSave.Click += (s, e) =>
            {
                if (currentFile == null || currentText == null)
                {
                    saveInfo.ForeColor = C.Yellow;
                    saveInfo.Text = "сначала выберите стратегию";
                    return;
                }

                try
                {
                    string t = currentText;

                    // ── общие поля ──
                    t = ReplaceAll(t, "\"priority\"\\s*:\\s*\\d+",
                                   "\"priority\": " + NumOr(boxPrio.Text, "10"));
                    t = ReplaceAll(t, "\"enabled\"\\s*:\\s*(true|false)",
                                   "\"enabled\": " + (chkEnabled.Checked ? "true" : "false"));
                    if (boxItems.Text.Trim().Length > 0)
                        t = ReplaceAll(t, "\"items\"\\s*:\\s*\"[^\"]*\"",
                                       "\"items\": \"" + boxItems.Text.Trim() + "\"");

                    // ── фейк: меняем ВО ВСЕХ вариантах ──
                    if (chkFake.Checked)
                    {
                        if (boxSni.Text.Trim().Length > 0)
                            t = ReplaceAll(t, "\"sni\"\\s*:\\s*\"[^\"]*\"",
                                           "\"sni\": \"" + boxSni.Text.Trim() + "\"");
                        if (boxTtl.Text.Trim().Length > 0)
                            t = ReplaceAll(t, "\"ttl\"\\s*:\\s*\\d+",
                                           "\"ttl\": " + NumOr(boxTtl.Text, "8"));

                        bool hasFool = t.Contains("\"fooling\": \"ts\"") || t.Contains("\"fooling\":\"ts\"");
                        if (chkFool.Checked && !hasFool)
                            t = ReplaceAll(t, "(\"action\"\\s*:\\s*\"fake\"\\s*,\\s*\"sni\"\\s*:\\s*\"[^\"]*\")",
                                           "$1, \"fooling\": \"ts\"");
                        else if (!chkFool.Checked && hasFool)
                            t = ReplaceAll(t, ",\\s*\"fooling\"\\s*:\\s*\"ts\"", "");
                    }

                    // ── разрез: тоже во всех вариантах ──
                    if (chkSplit.Checked)
                    {
                        if (boxAt.Text.Trim().Length > 0)
                            t = ReplaceAll(t, "\"at\"\\s*:\\s*\"[^\"]*\"",
                                           "\"at\": \"" + boxAt.Text.Trim() + "\"");
                        if (boxOvl.Text.Trim().Length > 0)
                            t = ReplaceAll(t, "\"seqovl\"\\s*:\\s*\\d+",
                                           "\"seqovl\": " + NumOr(boxOvl.Text, "568"));
                        if (boxPattern.Text.Trim().Length > 0)
                            t = ReplaceAll(t, "\"pattern\"\\s*:\\s*\"[^\"]*\"",
                                           "\"pattern\": \"" + boxPattern.Text.Trim() + "\"");
                    }

                    // ── включение/выключение шагов ──
                    if (!chkFake.Checked)
                        t = RemoveSteps(t, "fake");
                    if (!chkSplit.Checked)
                        t = RemoveSteps(t, "split");
                    if (chkDrop.Checked && !t.Contains("\"action\": \"drop\""))
                        t = AddStep(t, "{ \"action\": \"drop\" }");
                    if (!chkDrop.Checked)
                        t = RemoveSteps(t, "drop");
                    if (chkIpid.Checked && !t.Contains("\"action\": \"ipid\""))
                        t = AddStep(t, "{ \"action\": \"ipid\", \"mode\": \"zero\" }");
                    if (!chkIpid.Checked)
                        t = RemoveSteps(t, "ipid");

                    // резервная копия
                    string bak = currentFile + ".bak";
                    try { File.Delete(bak); } catch { }
                    File.Copy(currentFile, bak, true);

                    File.WriteAllText(currentFile, t, new UTF8Encoding(false));
                    currentText = t;

                    saveInfo.ForeColor = C.Green;
                    saveInfo.Text = "сохранено (ВЫКЛ → ВКЛ)";
                    reload();
                }
                catch (Exception ex)
                {
                    saveInfo.ForeColor = C.Red;
                    saveInfo.Text = "ошибка: " + ex.Message;
                }
            };

            btnOpen.Click += (s, e) =>
            {
                if (currentFile == null) { saveInfo.ForeColor = C.Yellow; saveInfo.Text = "выберите стратегию"; return; }
                try { System.Diagnostics.Process.Start(currentFile); } catch { }
            };
        }

        /// <summary>Все совпадения регулярки или def (группа 1).</summary>
        static string Match(string text, string pattern, string def)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
            return m.Success ? m.Groups[1].Value : def;
        }

        /// <summary>
        /// Заменяет ВСЕ совпадения целиком (включая имя поля).
        /// Ключевое отличие от прежнего ReplaceFirst: у стратегий
        /// с вариантами поле встречается несколько раз, и править
        /// надо каждый — иначе конфиг становится противоречивым.
        /// </summary>
        static string ReplaceAll(string text, string pattern, string repl)
        {
            return System.Text.RegularExpressions.Regex.Replace(text, pattern, repl);
        }

        /// <summary>Удаляет шаг с указанным действием из всех наборов.</summary>
        static string RemoveSteps(string text, string action)
        {
            // { "action": "X", ... }  или  { "action": "X" }
            string pat = "\\{\\s*\"action\"\\s*:\\s*\"" + action +
                         "\"[^{}]*(\\{[^{}]*\\}[^{}]*)?\\}\\s*,?";
            string t = System.Text.RegularExpressions.Regex.Replace(text, pat, "");

            // убираем висящие запятые перед закрывающей скобкой массива
            t = System.Text.RegularExpressions.Regex.Replace(t, ",\\s*\\]", "]");
            return t;
        }

        /// <summary>Добавляет шаг в конец массива steps каждого набора.</summary>
        static string AddStep(string text, string step)
        {
            // вставляем перед последней ] внутри "steps": [ ... ]
            var re = new System.Text.RegularExpressions.Regex("\"steps\"\\s*:\\s*\\[");
            var ms = re.Matches(text);
            if (ms.Count == 0) return text;

            var sb = new StringBuilder(text);
            // с конца, чтобы индексы не съезжали
            for (int i = ms.Count - 1; i >= 0; i--)
            {
                int open = ms[i].Index + ms[i].Length;
                int depth = 1;
                int pos = open;
                while (pos < sb.Length && depth > 0)
                {
                    if (sb[pos] == '[') depth++;
                    else if (sb[pos] == ']') depth--;
                    if (depth == 0) break;
                    pos++;
                }
                if (pos >= sb.Length) continue;
                sb.Insert(pos, ",\n    " + step + "\n  ");
            }
            return sb.ToString();
        }

        /// <summary>Число из строки, иначе def.</summary>
        static string NumOr(string s, string def)
        {
            int v;
            return int.TryParse(s.Trim(), out v) ? v.ToString() : def;
        }

        // ─────────────────────────────────────────
        //  О программе
        // ─────────────────────────────────────────
        void BuildAbout()
        {
            int y = 10;

            var logo = new Label();
            logo.Text = "E";
            logo.Font = new Font("Segoe UI", 26f, FontStyle.Bold);
            logo.ForeColor = Color.White;
            logo.BackColor = C.Red;
            logo.TextAlign = ContentAlignment.MiddleCenter;
            logo.Size = new Size(72, 72);
            logo.Location = new Point((LayoutWidth - 72) / 2, y);
            flow.Controls.Add(logo);
            y += 84;

            var name = new Label();
            name.Text = "EGRESS";
            name.Font = new Font("Segoe UI", 17f, FontStyle.Bold);
            name.ForeColor = C.Fg;
            name.AutoSize = true;
            name.Location = new Point((LayoutWidth - 100) / 2, y);
            flow.Controls.Add(name);
            y += 32;

            var ver = new Label();
            ver.Text = "версия 1.0";
            ver.ForeColor = C.Dim;
            ver.AutoSize = true;
            ver.Location = new Point((LayoutWidth - 70) / 2, y);
            flow.Controls.Add(ver);
            y += 36;

            var info = new Panel();
            info.BackColor = C.Bg2;
            info.Size = new Size(LayoutWidth, 110);
            info.Location = new Point(0, y);
            flow.Controls.Add(info);

            var t = new Label();
            t.Text = "Движок:      egrsplitcore.exe\n" +
                     "Драйвер:     WinDivert 2.2.2\n" +
                     "Стратегий:   14 файлов\n" +
                     "Папка:       " + appDir;
            t.ForeColor = C.Dim;
            t.Font = new Font("Segoe UI", 9f);
            t.AutoSize = false;
            t.Size = new Size(LayoutWidth - 24, 90);
            t.Location = new Point(12, 12);
            info.Controls.Add(t);
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Левое меню настроек
    // ══════════════════════════════════════════════════════════
    class NavPanel : Panel
    {
        public string[] Sections = new string[0];
        public int Selected = 0;
        public event Action<int> SelectionChanged;

        int hover = -1;
        const int ItemH = 38;
        const int TopPad = 12;

        public NavPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            BackColor = C.Bg2;
            Cursor = Cursors.Hand;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var b = new SolidBrush(BackColor))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // правая граница
            using (var pen = new Pen(C.Line, 1f))
                g.DrawLine(pen, Width - 1, 0, Width - 1, Height);

            // заголовок
            using (var f = new Font("Segoe UI", 8f, FontStyle.Bold))
            using (var b = new SolidBrush(C.Dim))
                g.DrawString("НАСТРОЙКИ", f, b,
                    new RectangleF(16, 14, Width - 20, 16));

            for (int i = 0; i < Sections.Length; i++)
            {
                int y = TopPad + 24 + i * ItemH;
                var rc = new Rectangle(8, y, Width - 16, ItemH - 2);

                bool sel = (i == Selected);
                bool hov = (i == hover);

                if (sel || hov)
                {
                    using (var path = RoundRect(rc, 7))
                    {
                        using (var b = new SolidBrush(sel ? C.Bg4 : C.Bg3))
                            g.FillPath(b, path);
                    }
                }

                if (sel)
                {
                    // красная полоска слева
                    using (var b = new SolidBrush(C.Red))
                        g.FillRectangle(b, 8, y + 8, 3, ItemH - 18);
                }

                using (var f = new Font("Segoe UI", 9.5f, sel ? FontStyle.Bold : FontStyle.Regular))
                using (var b = new SolidBrush(sel ? C.Fg : (hov ? C.Fg : C.Dim)))
                    g.DrawString(Sections[i], f, b,
                        new RectangleF(22, y + 9, Width - 30, 20));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = (e.Y - TopPad - 24) / ItemH;
            if (idx < 0 || idx >= Sections.Length) idx = -1;
            if (idx != hover) { hover = idx; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != -1) { hover = -1; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            int idx = (e.Y - TopPad - 24) / ItemH;
            if (idx >= 0 && idx < Sections.Length && idx != Selected)
            {
                Selected = idx;
                Invalidate();
                if (SelectionChanged != null) SelectionChanged(idx);
            }
        }

        static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ══════════════════════════════════════════════════════════
    //  Точка входа
    // ══════════════════════════════════════════════════════════
    /// <summary>
    /// Job Object Windows — группа процессов, которую ядро убивает
    /// целиком, когда закрывается её описатель.
    ///
    /// Нужен для движка: если EGRESS аварийно завершится,
    /// egrsplitcore.exe иначе останется работать и держать WinDivert
    /// открытым. После этого обход не включается до перезагрузки.
    ///
    /// Приём взят из zapret2 (platform/*/job_object.rs).
    /// </summary>
    static class JobObject
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll")]
        static extern bool SetInformationJobObject(IntPtr hJob, int infoClass,
            IntPtr lpInfo, uint cbInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        const int JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        static IntPtr handle = IntPtr.Zero;

        /// <summary>
        /// Создаёт (один раз) Job Object с автоубийством при закрытии
        /// и привязывает к нему процесс.
        /// </summary>
        public static bool Assign(Process p)
        {
            if (p == null) return false;
            try
            {
                if (handle == IntPtr.Zero)
                {
                    handle = CreateJobObject(IntPtr.Zero, null);
                    if (handle == IntPtr.Zero) return false;

                    /*
                     * JOBOBJECT_EXTENDED_LIMIT_INFORMATION:
                     *   BasicLimitInformation (64 байта)
                     *   IoInfo (48), ProcessMemoryLimit (IntPtr),
                     *   JobMemoryLimit (IntPtr), PeakProcessMemoryUsed,
                     *   PeakJobMemoryUsed
                     * LimitFlags лежит по смещению 16.
                     */
                    int size = IntPtr.Size == 8 ? 144 : 112;
                    IntPtr info = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
                    try
                    {
                        for (int i = 0; i < size; i++)
                            System.Runtime.InteropServices.Marshal.WriteByte(info, i, 0);

                        System.Runtime.InteropServices.Marshal.WriteInt32(
                            info, 16, (int)JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);

                        if (!SetInformationJobObject(handle,
                                JobObjectExtendedLimitInformation, info, (uint)size))
                            return false;
                    }
                    finally
                    {
                        System.Runtime.InteropServices.Marshal.FreeHGlobal(info);
                    }
                }

                return AssignProcessToJobObject(handle, p.Handle);
            }
            catch { return false; }
        }

        /// <summary>Закрывает группу — все привязанные процессы завершатся.</summary>
        public static void Release()
        {
            try
            {
                if (handle != IntPtr.Zero)
                {
                    CloseHandle(handle);
                    handle = IntPtr.Zero;
                }
            }
            catch { }
        }
    }

    static class Program
    {
        /*
         * Без прав администратора драйвер WinDivert не открывается,
         * и обход не работает. Поэтому при старте:
         *   - если прав нет — сразу перезапускаемся через UAC (runas);
         *   - если пользователь отказался — показываем причину и работаем
         *     в режиме просмотра (кнопка честно скажет, чего не хватает).
         *
         * Манифест requireAdministrator намеренно не ставим: UAC-запрос
         * нужен один раз и с объяснением, а не при каждом двойном клике.
         */
        const string AdminMarker = "--elevated";

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // режимы запуска: их ставит автозапуск и ярлык «в трей»
            bool silent = HasArg(args, "--silent") || HasArg(args, "--tray");
            bool autoStart = HasArg(args, "--start");
            bool elevated = HasArg(args, AdminMarker);

            /*
             * Проверка дубля — ДО UAC: иначе повторный запуск
             * сначала спрашивал бы права и только потом будил окно.
             */
            if (AlreadyRunning(silent, autoStart)) return;

            /*
             * Страховка: при завершении процесса (в том числе аварийном)
             * отпускаем замок, иначе программа перестанет открываться.
             */
            AppDomain.CurrentDomain.ProcessExit += (s, e) => ReleaseSingle();
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReleaseSingle();

            if (!IsAdmin())
            {
                /*
                 * КРИТИЧНО: перед перезапуском через UAC мьютекс надо
                 * освободить. Иначе старый процесс умирает с захваченным
                 * мьютексом, а новый видит «уже запущен» и молча выходит.
                 * Именно из-за этого программа «не открывается».
                 */
                ReleaseSingle();
                if (TryElevate(args)) return;      // уже перезапустились

                /*
                 * Отказались от UAC. При обычном запуске — объясняем.
                 * При автозапуске молчим: окно посреди рабочего стола
                 * на каждом входе в Windows никому не нужно.
                 */
                if (!silent && !autoStart)
                {
                    MessageBox.Show(
                        "EGRESS запущен без прав администратора.\n\n" +
                        "Обход не сможет включиться: драйвер WinDivert требует " +
                        "повышенных прав и вернёт «отказано в доступе».\n\n" +
                        "Закройте программу и запустите её командой " +
                        "«Запуск от имени администратора».",
                        "EGRESS — нужны права администратора",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }

            Application.Run(new MainForm(silent || autoStart, autoStart));

            /*
             * Нормальный выход по «Выход» в трее: отпускаем замок,
             * чтобы следующий запуск точно открылся.
             */
            ReleaseSingle();
        }

        // ── защита от повторного запуска ──
        static Mutex single;

        /*
         * Отпускаем мьютекс перед выходом или перед перезапуском.
         *
         * Причина существования: Mutex, захваченный из .NET, держится,
         * пока процесс жив. Если процесс завершился, не отдав его,
         * следующий запуск считает «программа уже работает» и выходит.
         * При перезапуске через UAC это гарантированный отказ.
         */
        internal static void ReleaseSingle()
        {
            try
            {
                if (single == null) return;
                single.ReleaseMutex();
                single.Dispose();
                single = null;
            }
            catch { }
        }

        /*
         * Не даёт открыть второе окно: два экземпляра дерутся за один
         * драйвер WinDivert, и второй движок глушит лог первого.
         *
         * Если мьютекс занят, но процесса EGRESS в системе НЕТ —
         * значит он остался от зависшего/убитого экземпляра.
         * Такой замок снимаем и запускаемся, иначе программа
         * переставала открываться навсегда.
         */
        static bool AlreadyRunning(bool silent, bool autoStart)
        {
            /*
             * Простая и надёжная схема: мьютекс создаётся БЕЗ владения
             * (initiallyOwned=false) и живёт до конца процесса —
             * владение не нужно, важен сам факт существования объекта.
             * Как только программа завершилась, объект исчезает
             * и следующий запуск свободен.
             */
            bool created;
            using (var probe = new Mutex(false, @"Global\EGRESS-single-instance",
                                          out created))
            {
                if (!created)
                {
                    /*
                     * Объект уже существует — значит другой экземпляр
                     * давно захватил замок. Проверяем, жив ли он.
                     */
                    if (!AnotherInstanceAlive())
                    {
                        /*
                         * Процесса нет: замок остался от зависшего или
                         * убитого экземпляра. Такой замок объективно
                         * бесхозный — просто запускаемся, не пытаясь
                         * им управлять (управление чужим мьютексом
                         * и было причиной падений).
                         */
                        return false;
                    }

                    MainForm.PassToRunning(silent || autoStart);
                    return true;
                }
            }

            /*
             * Объекта не было — создаём постоянный.
             * Мы его создали, поэтому можем им владеть и отпускать.
             */
            single = new Mutex(true, @"Global\EGRESS-single-instance",
                               out created);
            if (!created)
            {
                /*
                 * Гонка: между пробой и созданием кто-то успел первым.
                 * Ведём себя как при занятом замке.
                 */
                ReleaseSingle();
                if (AnotherInstanceAlive())
                {
                    MainForm.PassToRunning(silent || autoStart);
                    return true;
                }
                return false;
            }
            return false;
        }

        /// <summary>Есть ли в системе другой живой процесс EGRESS.</summary>
        static bool AnotherInstanceAlive()
        {
            try
            {
                int myPid = Process.GetCurrentProcess().Id;
                foreach (var p in Process.GetProcessesByName("EGRESS"))
                {
                    try
                    {
                        if (p.Id != myPid && !p.HasExited) return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        static bool HasArg(string[] args, string name)
        {
            if (args == null) return false;
            foreach (var a in args)
                if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        internal static bool IsAdmin()
        {
            try
            {
                var id = System.Security.Principal.WindowsIdentity.GetCurrent();
                var pr = new System.Security.Principal.WindowsPrincipal(id);
                return pr.IsInRole(
                    System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        /*
         * Перезапуск того же exe через runas.
         * Возвращает true, если новый процесс стартовал (текущий можно закрыть).
         *
         * Аргументы исходного запуска переносятся — иначе после подъёма
         * терялись бы --silent/--start, и автозапуск показывал бы окно
         * вместо сворачивания в трей (и зацикливался по UAC).
         */
        static bool TryElevate(string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = Application.ExecutablePath;
                var keep = new List<string>();
                if (args != null)
                    foreach (var a in args)
                        if (!string.Equals(a, AdminMarker, StringComparison.OrdinalIgnoreCase))
                            keep.Add(a);
                psi.Arguments = keep.Count > 0 ? string.Join(" ", keep.ToArray()) : "";
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process.Start(psi);
                return true;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;   // 1223 — пользователь нажал «Нет» в UAC
            }
            catch
            {
                return false;
            }
        }
    }
}
