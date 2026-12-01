// 트레이 상주형 "클릭 후 캡처" 반복 프로그램 (C# 5 / .NET Framework 4.x)
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("ClickCapture")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace ClickCapture
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool created;
            using (new Mutex(true, "ClickCapture_SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("이미 실행 중입니다. 트레이 아이콘을 확인하세요.", "클릭 캡처");
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                // /start : 실행하자마자 시작 창을 연다
                bool openNow = Array.IndexOf(args, "/start") >= 0;
                Application.Run(new TrayContext(openNow));
            }
        }
    }

    /// <summary>캡처 대상. 클릭 위치는 본문 왼쪽 위 기준이라 창이 움직여도 따라간다.</summary>
    class Target
    {
        public IntPtr Root;   // 최상위 창
        public IntPtr Body;   // 본문으로 취급할 창 (일반 앱은 Root와 같음)
        public Point Offset;

        public static Target FromScreenPoint(Point pt)
        {
            IntPtr hit = Native.WindowFromPoint(pt);
            if (hit == IntPtr.Zero) return null;
            IntPtr root = Native.GetAncestor(hit, Native.GA_ROOT);
            if (root == IntPtr.Zero) return null;
            IntPtr body = FindBody(root, pt);
            Rectangle r;
            if (!TryGetClientRect(body, out r)) return null;
            return new Target { Root = root, Body = body, Offset = new Point(pt.X - r.X, pt.Y - r.Y) };
        }

        // 브라우저/Electron/UWP는 탭·주소창까지 클라이언트 영역이므로, 실제 내용을 그리는 자식 창을 찾는다.
        static IntPtr FindBody(IntPtr root, Point pt)
        {
            IntPtr best = IntPtr.Zero;
            bool bestHit = false;
            long bestArea = 0;
            Native.EnumChildWindows(root, delegate(IntPtr h, IntPtr l)
            {
                var sb = new StringBuilder(128);
                Native.GetClassName(h, sb, sb.Capacity);
                string cls = sb.ToString();
                if (cls != "Chrome_RenderWidgetHostHWND" && cls != "Windows.UI.Core.CoreWindow") return true;
                Rectangle r;
                if (!Native.IsWindowVisible(h) || !TryGetClientRect(h, out r)) return true;
                bool hit = r.Contains(pt);
                long area = (long)r.Width * r.Height;
                // 클릭 위치를 포함하는 것 우선, 그다음 큰 것
                if ((hit && !bestHit) || (hit == bestHit && area > bestArea))
                {
                    best = h; bestHit = hit; bestArea = area;
                }
                return true;
            }, IntPtr.Zero);
            return best != IntPtr.Zero ? best : root;
        }

        public static bool TryGetClientRect(IntPtr h, out Rectangle rect)
        {
            rect = Rectangle.Empty;
            Native.RECT rc;
            if (!Native.IsWindow(h) || !Native.GetClientRect(h, out rc)) return false;
            var p = new Point(0, 0);
            if (!Native.ClientToScreen(h, ref p)) return false;
            rect = new Rectangle(p.X, p.Y, rc.Right, rc.Bottom);
            return rect.Width > 0 && rect.Height > 0;
        }

        /// <summary>본문의 현재 화면 좌표. 브라우저가 내용 창을 새로 만들었으면 다시 찾는다.</summary>
        public Rectangle GetBodyRect()
        {
            if (!Native.IsWindow(Root)) throw new CaptureException("대상 창이 닫혔습니다.");
            Rectangle r;
            if (TryGetClientRect(Body, out r) && (Body == Root || Native.IsWindowVisible(Body))) return r;
            if (TryGetClientRect(Root, out r))
            {
                Body = FindBody(Root, new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
                if (TryGetClientRect(Body, out r)) return r;
            }
            throw new CaptureException("대상 창의 본문 영역을 찾을 수 없습니다.");
        }

        /// <summary>대상 창, 또는 본문과 겹치는 같은 프로그램의 창에 캡처 차단이 걸려 있는지 확인.</summary>
        public bool IsProtected()
        {
            uint aff;
            if (Native.GetWindowDisplayAffinity(Root, out aff) && aff != 0) return true;
            Rectangle body = GetBodyRect();
            uint pid;
            Native.GetWindowThreadProcessId(Root, out pid);
            bool found = false;
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint p, a;
                Rectangle r;
                Native.GetWindowThreadProcessId(h, out p);
                if (p == pid && Native.IsWindowVisible(h) && !Native.IsIconic(h)
                    && Native.GetWindowDisplayAffinity(h, out a) && a != 0
                    && TryGetClientRect(h, out r) && r.IntersectsWith(body))
                    found = true;
                return !found;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>그 화면 위치에 실제로 대상 창(또는 같은 프로그램의 팝업)이 있는지 확인.</summary>
        public bool OwnsPoint(Point pt)
        {
            IntPtr root = Native.GetAncestor(Native.WindowFromPoint(pt), Native.GA_ROOT);
            if (root == Root) return true;
            uint a, b;
            Native.GetWindowThreadProcessId(root, out a);
            Native.GetWindowThreadProcessId(Root, out b);
            return a != 0 && a == b;
        }
    }

    class CaptureException : Exception
    {
        public CaptureException(string m) : base(m) { }
    }

    class TrayContext : ApplicationContext
    {
        const string RegKey = @"HKEY_CURRENT_USER\Software\ClickCapture";

        readonly NotifyIcon tray = new NotifyIcon();
        readonly ToolStripMenuItem miStart, miStop;
        readonly Icon idleIcon, runIcon;
        readonly HotkeyWindow hotkey;
        StartDialog dialog;
        CancellationTokenSource running;
        int lastCount = 10;
        int lastInterval = LoadInterval();
        bool lastFirst;
        string lastFolder;

        static string BaseFolder
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ClickCapture");
            }
        }

        // 주기(ms)는 다음 실행 때도 유지되도록 레지스트리에 저장. 기본 2초.
        static int LoadInterval()
        {
            object v = Microsoft.Win32.Registry.GetValue(RegKey, "IntervalMs", null);
            int ms = v is int ? (int)v : 2000;
            return Math.Max(StartDialog.MinIntervalMs, Math.Min(StartDialog.MaxIntervalMs, ms));
        }

        static void SaveInterval(int ms)
        {
            try { Microsoft.Win32.Registry.SetValue(RegKey, "IntervalMs", ms); }
            catch (Exception) { }   // 저장 실패는 캡처에 영향 없음
        }

        public TrayContext(bool openNow)
        {
            idleIcon = MakeIcon(Color.FromArgb(40, 110, 220));
            runIcon = MakeIcon(Color.FromArgb(220, 50, 50));

            var menu = new ContextMenuStrip();
            miStart = new ToolStripMenuItem("시작(&S)...", null, delegate { OpenDialog(); });
            miStart.Font = new Font(miStart.Font, FontStyle.Bold);
            miStop = new ToolStripMenuItem("중지(&T)\tEsc", null, delegate { Stop(); });
            miStop.Enabled = false;
            menu.Items.Add(miStart);
            menu.Items.Add(miStop);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("저장 폴더 열기(&O)", null, delegate { OpenFolder(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("종료(&X)", null, delegate { Quit(); });

            tray.Icon = idleIcon;
            tray.Text = "클릭 캡처";
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { OpenDialog(); };
            tray.BalloonTipClicked += delegate { OpenFolder(); };
            tray.Visible = true;

            hotkey = new HotkeyWindow(Stop);

            if (openNow)
            {
                var t = new System.Windows.Forms.Timer { Interval = 50 };
                t.Tick += delegate { t.Dispose(); OpenDialog(); };
                t.Start();
            }
        }

        void OpenDialog()
        {
            if (running != null) return;
            if (dialog != null) { dialog.Activate(); return; }
            dialog = new StartDialog(lastCount, lastInterval, lastFirst);
            dialog.FormClosed += delegate
            {
                StartDialog d = dialog;
                dialog = null;
                if (d.Picked == null) return;
                lastCount = d.Count;
                lastInterval = d.IntervalMs;
                SaveInterval(lastInterval);
                lastFirst = d.CaptureFirst;
                Run(d.Picked, d.Count, d.IntervalMs, d.CaptureFirst);
            };
            dialog.Show();
            dialog.Activate();
        }

        async void Run(Target target, int count, int intervalMs, bool captureFirst)
        {
            running = new CancellationTokenSource();
            CancellationToken ct = running.Token;
            miStart.Enabled = false;
            miStop.Enabled = true;
            tray.Icon = runIcon;
            hotkey.Register();

            int saved = 0;
            string error = null;
            bool cancelled = false;
            try
            {
                lastFolder = NewFolder();

                // 다이얼로그가 사라지고 Alt 키가 떨어질 때까지 대기
                do await Task.Delay(300, ct); while (Native.KeyDown(Native.VK_MENU));

                if (captureFirst)
                {
                    await EnsureFront(target, ct);
                    Capture(target, 0);
                    saved++;
                }
                Stopwatch clock = Stopwatch.StartNew();
                long next = 0;
                for (int i = 1; i <= count; i++)
                {
                    tray.Text = "클릭 캡처 - " + i + " / " + count;
                    await Click(target, ct);
                    // 클릭→캡처 한 바퀴를 설정한 주기에 맞춘다. 밀렸더라도 화면이 바뀔 시간은 확보한다.
                    next = Math.Max(next + intervalMs, clock.ElapsedMilliseconds + intervalMs * 7 / 10);
                    await Task.Delay((int)(next - clock.ElapsedMilliseconds), ct);
                    if (!Native.IsWindow(target.Root)) throw new CaptureException("대상 창이 닫혔습니다.");
                    await EnsureFront(target, ct);
                    Capture(target, i);
                    saved++;
                }
            }
            catch (OperationCanceledException) { cancelled = true; }
            catch (Exception ex) { error = ex.Message; }

            hotkey.Unregister();
            running.Dispose();
            running = null;
            miStart.Enabled = true;
            miStop.Enabled = false;
            tray.Icon = idleIcon;
            tray.Text = "클릭 캡처";

            string head = error != null ? "오류로 중단: " + error : cancelled ? "중지했습니다." : "완료했습니다.";
            tray.ShowBalloonTip(4000, "클릭 캡처", head + "\n" + saved + "장 저장 (눌러서 폴더 열기)",
                error != null ? ToolTipIcon.Error : ToolTipIcon.Info);
        }

        static string NewFolder()
        {
            string p = Path.Combine(BaseFolder, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            Directory.CreateDirectory(p);
            return p;
        }

        static Point ClickPoint(Target t)
        {
            Rectangle r = t.GetBodyRect();
            return new Point(r.X + t.Offset.X, r.Y + t.Offset.Y);
        }

        // 대상 창이 가려졌거나 최소화됐으면 앞으로 가져온다. 실패하면 엉뚱한 창을 누르지 않도록 중단.
        static async Task EnsureFront(Target t, CancellationToken ct)
        {
            if (!Native.IsWindow(t.Root)) throw new CaptureException("대상 창이 닫혔습니다.");
            if (Native.IsIconic(t.Root))
            {
                Native.ShowWindow(t.Root, Native.SW_RESTORE);
                await Task.Delay(400, ct);
            }
            if (Native.GetForegroundWindow() != t.Root && !t.OwnsForeground())
            {
                Native.ForceForeground(t.Root);
                await Task.Delay(150, ct);
            }
            if (t.IsProtected()) throw new CaptureException("캡처가 차단된 창입니다.");
            if (!t.OwnsPoint(ClickPoint(t)))
                throw new CaptureException("클릭 위치가 다른 창에 가려져 있거나 대상 창 밖입니다.");
        }

        static async Task Click(Target t, CancellationToken ct)
        {
            await EnsureFront(t, ct);
            Point pt = ClickPoint(t);
            Point old = Cursor.Position;
            Native.SetCursorPos(pt.X, pt.Y);
            await Task.Delay(30, ct);
            bool swapped = SystemInformation.MouseButtonsSwapped;
            Native.SetCursorPos(pt.X, pt.Y);   // 대기 중 마우스가 움직였을 수 있으므로 누르기 직전에 다시 맞춤
            Native.mouse_event(swapped ? 0x0008u : 0x0002u, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(40);   // 누른 상태로 취소되지 않도록 토큰 없이 대기
            Native.SetCursorPos(pt.X, pt.Y);
            Native.mouse_event(swapped ? 0x0010u : 0x0004u, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(60);
            // 사용자가 그사이 마우스를 움직이지 않았으면 원위치 (호버 효과가 찍히지 않도록)
            if (Cursor.Position == pt) Native.SetCursorPos(old.X, old.Y);
        }

        void Capture(Target t, int index)
        {
            Rectangle r = t.GetBodyRect();
            using (var bmp = new Bitmap(r.Width, r.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(r.Location, Point.Empty, r.Size, CopyPixelOperation.SourceCopy);
                bmp.Save(Path.Combine(lastFolder, index.ToString("0000") + ".png"), ImageFormat.Png);
            }
        }

        void Stop()
        {
            if (running != null) running.Cancel();
        }

        void OpenFolder()
        {
            string p = lastFolder ?? BaseFolder;
            Directory.CreateDirectory(p);
            Process.Start("explorer.exe", "\"" + p + "\"");
        }

        void Quit()
        {
            Stop();
            hotkey.Unregister();
            tray.Visible = false;
            ExitThread();
        }

        static Icon MakeIcon(Color c)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var b = new SolidBrush(c))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillRectangle(b, 10, 4, 12, 6);
                    g.FillRectangle(b, 1, 8, 30, 20);
                    g.FillEllipse(Brushes.White, 8, 10, 16, 16);
                    g.FillEllipse(b, 12, 14, 8, 8);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
    }

    static class TargetExtensions
    {
        public static bool OwnsForeground(this Target t)
        {
            uint a, b;
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out a);
            Native.GetWindowThreadProcessId(t.Root, out b);
            // 같은 프로그램의 대화상자/팝업이 떠 있는 경우는 그대로 둔다
            return a != 0 && a == b && Native.GetAncestor(Native.GetForegroundWindow(), Native.GA_ROOTOWNER)
                == Native.GetAncestor(t.Root, Native.GA_ROOTOWNER);
        }
    }

    /// <summary>반복 횟수를 입력받고 Alt+클릭을 기다리는 창.</summary>
    class StartDialog : Form
    {
        readonly NumericUpDown num = new NumericUpDown();
        public const int MinIntervalMs = 500, MaxIntervalMs = 3600000;
        readonly NumericUpDown sec = new NumericUpDown();
        readonly CheckBox first = new CheckBox();
        readonly Label status = new Label();
        readonly Native.HookProc proc;
        IntPtr hook;
        bool swallowUp;

        public Target Picked { get; private set; }
        public int Count { get; private set; }
        public int IntervalMs { get; private set; }
        public bool CaptureFirst { get { return first.Checked; } }

        public StartDialog(int count, int intervalMs, bool captureFirst)
        {
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("맑은 고딕", 9F);
            Text = "클릭 캡처 시작";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ClientSize = new Size(340, 212);

            var l1 = new Label { Text = "반복 횟수:", Location = new Point(16, 19), AutoSize = true };
            num.Location = new Point(100, 16);
            num.Size = new Size(100, 25);
            num.Minimum = 1;
            num.Maximum = 99999;
            num.Value = count;
            var l2 = new Label { Text = "주기(초):", Location = new Point(16, 53), AutoSize = true };
            sec.Location = new Point(100, 50);
            sec.Size = new Size(100, 25);
            sec.DecimalPlaces = 1;
            sec.Increment = 0.5M;
            sec.Minimum = MinIntervalMs / 1000M;
            sec.Maximum = MaxIntervalMs / 1000M;
            sec.Value = intervalMs / 1000M;
            // 포커스를 받으면 전체 선택해서 바로 덮어쓸 수 있게 한다
            num.Enter += delegate { num.Select(0, num.Text.Length); };
            sec.Enter += delegate { sec.Select(0, sec.Text.Length); };
            first.Text = "첫 클릭 전 현재 화면도 캡처 (+1장)";
            first.Location = new Point(18, 84);
            first.AutoSize = true;
            first.Checked = captureFirst;
            status.Text = "대상 창에서 클릭할 위치를 Alt + 클릭하세요.\n바로 시작됩니다. (실행 중 Esc = 중지)";
            status.Location = new Point(16, 116);
            status.Size = new Size(310, 44);
            status.ForeColor = Color.FromArgb(0, 80, 180);
            var cancel = new Button { Text = "취소", Location = new Point(240, 170), Size = new Size(85, 28) };
            cancel.Click += delegate { Close(); };
            CancelButton = cancel;
            Controls.AddRange(new Control[] { l1, num, l2, sec, first, status, cancel });
            ResumeLayout(false);
            PerformLayout();

            proc = OnMouse;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            num.Focus();
            num.Select(0, num.Text.Length);
            hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
            {
                status.ForeColor = Color.Red;
                status.Text = "마우스 감지를 시작하지 못했습니다.";
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
            base.OnFormClosed(e);
        }

        IntPtr OnMouse(int code, IntPtr wp, IntPtr lp)
        {
            if (code >= 0)
            {
                int msg = wp.ToInt32();
                if (msg == Native.WM_LBUTTONDOWN && Native.KeyDown(Native.VK_MENU))
                {
                    var pt = (Point)Marshal.PtrToStructure(lp, typeof(Point)); // MSLLHOOKSTRUCT의 첫 필드
                    if (!Bounds.Contains(pt))
                    {
                        swallowUp = true;
                        BeginInvoke((Action)delegate { Pick(pt); });
                        return (IntPtr)1;
                    }
                }
                else if (msg == Native.WM_LBUTTONUP && swallowUp)
                {
                    swallowUp = false;
                    if (Picked != null) BeginInvoke((Action)Close);
                    return (IntPtr)1;
                }
            }
            return Native.CallNextHookEx(hook, code, wp, lp);
        }

        void Pick(Point pt)
        {
            // Alt를 떼는 순간 메뉴가 활성화되지 않도록 더미 키 입력
            Native.keybd_event(0xE8, 0, 0, UIntPtr.Zero);
            Native.keybd_event(0xE8, 0, 2, UIntPtr.Zero);

            Target t = Target.FromScreenPoint(pt);
            if (t == null)
            {
                status.ForeColor = Color.Red;
                status.Text = "창을 찾지 못했습니다. 다른 위치를 Alt + 클릭하세요.";
                return;
            }
            if (t.IsProtected())
            {
                status.ForeColor = Color.Red;
                status.Text = "캡처가 차단된 창이라 시작하지 않습니다.\n다른 창을 Alt + 클릭하거나 취소하세요.";
                System.Media.SystemSounds.Exclamation.Play();
                return;
            }
            Count = (int)num.Value;
            IntervalMs = (int)(sec.Value * 1000);
            Picked = t;
            if (!swallowUp) Close();   // 버튼을 이미 뗀 경우
        }
    }

    /// <summary>실행 중에만 Esc를 전역 단축키로 등록한다.</summary>
    class HotkeyWindow : NativeWindow
    {
        readonly Action action;
        public HotkeyWindow(Action a) { action = a; CreateHandle(new CreateParams()); }
        public void Register() { Native.RegisterHotKey(Handle, 1, 0x4000, 0x1B); }
        public void Unregister() { Native.UnregisterHotKey(Handle, 1); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312) action();
            base.WndProc(ref m);
        }
    }

    static class Native
    {
        public const int WH_MOUSE_LL = 14, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202;
        public const int VK_MENU = 0x12, SW_RESTORE = 9;
        public const uint GA_ROOT = 2, GA_ROOTOWNER = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        public delegate IntPtr HookProc(int code, IntPtr wp, IntPtr lp);
        public delegate bool EnumProc(IntPtr h, IntPtr l);

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc p, IntPtr mod, uint tid);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int c, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string n);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint f);
        [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr h, ref Point p);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern bool GetWindowDisplayAffinity(IntPtr h, out uint a);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool f);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
        [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte sc, uint f, UIntPtr e);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);

        public static bool KeyDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        public static void ForceForeground(IntPtr h)
        {
            uint pid;
            uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            uint me = GetCurrentThreadId();
            bool att = fg != 0 && fg != me && AttachThreadInput(me, fg, true);
            BringWindowToTop(h);
            SetForegroundWindow(h);
            if (att) AttachThreadInput(me, fg, false);
        }
    }
}
