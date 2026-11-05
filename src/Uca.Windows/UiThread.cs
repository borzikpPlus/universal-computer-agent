using System.Diagnostics;
using System.Drawing;
using System.Media;
using System.Windows.Forms;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>
/// The daemon's single STA thread: tray icon, kill-switch hotkey, low-level input hooks (physical input
/// detection), WinEvent hooks (window changes) and the protected confirmation dialog. Hook callbacks only
/// record and signal; no UI Automation or heavy work ever runs here.
/// </summary>
public sealed class UiThread : IDisposable
{
    readonly PhysicalInputMonitor _monitor;
    readonly string _stateFile;
    readonly string _journalDir;
    readonly ManualResetEventSlim _ready = new();
    Thread? _thread;
    Form? _host;
    NotifyIcon? _tray;
    ToolStripMenuItem? _toggleItem, _statusItem;
    Icon? _iconActive, _iconBusy, _iconOff;
    int _busy;

    // Delegates must stay referenced while hooks are installed.
    LowLevelProc? _mouseProc, _kbdProc;
    WinEventProc? _winEventProc;
    nint _mouseHook, _kbdHook;
    readonly List<nint> _winHooks = [];
    int _lastX = int.MinValue, _lastY;

    public event Action<uint, nint>? WinEvent;
    public event Action? ExitRequested;
    public volatile bool ControlDisabled;
    public (int X, int Y) LastPhysicalClick { get; private set; }

    public UiThread(PhysicalInputMonitor monitor, string stateDir, string journalDir)
    {
        _monitor = monitor;
        _stateFile = Path.Combine(stateDir, "disabled.flag");
        _journalDir = journalDir;
        ControlDisabled = File.Exists(_stateFile);
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "uca-ui" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(10));
    }

    void Run()
    {
        Application.EnableVisualStyles();
        _host = new Form { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, FormBorderStyle = FormBorderStyle.FixedToolWindow, Opacity = 0 };
        _ = _host.Handle; // create the window without showing it
        // Consume the launcher's "start hidden" hint on this invisible window, not on the first real dialog.
        ShowWindow(_host.Handle, 0);
        _iconActive = MakeIcon(Color.FromArgb(46, 160, 67));
        _iconBusy = MakeIcon(Color.FromArgb(230, 140, 20));
        _iconOff = MakeIcon(Color.Gray);

        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem { Enabled = false };
        _toggleItem = new ToolStripMenuItem("", null, (_, _) => SetDisabled(!ControlDisabled));
        menu.Items.Add(_statusItem);
        menu.Items.Add(_toggleItem);
        menu.Items.Add("Живой журнал", null, (_, _) => Process.Start(Environment.ProcessPath!, "log"));
        menu.Items.Add("Отчёт об ошибках", null, (_, _) => Process.Start(Environment.ProcessPath!, "report"));
        menu.Items.Add("Папка журнала", null, (_, _) => Process.Start(new ProcessStartInfo(_journalDir) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitRequested?.Invoke());
        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        UpdateTray();

        _mouseProc = MouseHook;
        _kbdProc = KeyboardHook;
        var mod = GetModuleHandleW(null);
        _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, mod, 0);
        _kbdHook = SetWindowsHookExW(WH_KEYBOARD_LL, _kbdProc, mod, 0);

        _winEventProc = OnWinEvent;
        foreach (var (min, max) in new[]
                 {
                     (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND), (EVENT_SYSTEM_MENUPOPUPSTART, EVENT_SYSTEM_MENUPOPUPEND),
                     (EVENT_SYSTEM_DIALOGSTART, EVENT_SYSTEM_DIALOGEND), (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
                     (EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE), (EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE),
                     (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED),
                 })
            _winHooks.Add(SetWinEventHook(min, max, 0, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS));

        // Kill switch: Ctrl+Alt+Esc toggles "control disabled".
        RegisterHotKey(_host.Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x1B);
        Application.AddMessageFilter(new HotkeyFilter(() => SetDisabled(!ControlDisabled)));

        _ready.Set();
        Application.Run();

        foreach (var h in _winHooks) UnhookWinEvent(h);
        UnhookWindowsHookEx(_mouseHook);
        UnhookWindowsHookEx(_kbdHook);
        _tray.Visible = false;
        _tray.Dispose();
    }

    sealed class HotkeyFilter(Action onHotkey) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_HOTKEY) return false;
            onHotkey();
            return true;
        }
    }

    // ---- Input shield ------------------------------------------------------------------------------------------
    // While the agent needs the real cursor/keyboard for a moment, the user's physical input is held back instead of
    // colliding with ours, then replayed where they were working. The deadline is checked inside the hook itself, so
    // the shield expires on its own even if the agent hangs; Esc ends it at once and aborts the agent's action.

    long _shieldUntil;
    bool _shieldAborted, _shieldKeysOnly;
    readonly Lock _shieldLock = new();
    readonly List<RawInput> _shieldBuf = [];

    bool Shielding => Environment.TickCount64 < Volatile.Read(ref _shieldUntil);

    /// <param name="keysOnly">Hold only the keyboard (background actions: the cursor is not ours, keys might land in the wrong window).</param>
    public void ShieldBegin(int maxMs, bool keysOnly = false)
    {
        lock (_shieldLock) { _shieldBuf.Clear(); _shieldAborted = false; _shieldKeysOnly = keysOnly; }
        Volatile.Write(ref _shieldUntil, Environment.TickCount64 + maxMs);
    }

    /// <summary>Ends the shield; returns the user's held-back input (to replay) and whether they pressed Esc.</summary>
    public (List<RawInput> Held, bool Aborted) ShieldEnd()
    {
        Volatile.Write(ref _shieldUntil, 0);
        lock (_shieldLock)
        {
            var held = new List<RawInput>(_shieldBuf);
            _shieldBuf.Clear();
            return (held, _shieldAborted);
        }
    }

    void Hold(RawInput e)
    {
        lock (_shieldLock) if (_shieldBuf.Count < 2000) _shieldBuf.Add(e);
    }

    unsafe nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var s = (MSLLHOOKSTRUCT*)lParam;
            if ((s->flags & LLMHF_INJECTED) == 0 && Shielding && !_shieldKeysOnly)
            {
                int m = (int)wParam;
                if (m != WM_MOUSEMOVE) Hold(new RawInput(false, (uint)m, 0, 0, 0, s->pt.X, s->pt.Y, s->mouseData));
                return 1; // moves are dropped: the cursor goes back to where the user left it anyway
            }
            if ((s->flags & LLMHF_INJECTED) == 0)
            {
                int msg = (int)wParam;
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                {
                    LastPhysicalClick = (s->pt.X, s->pt.Y);
                    _monitor.MarkClick();
                }
                else if (msg == WM_MOUSEWHEEL) _monitor.MarkInput();
                else if (msg == WM_MOUSEMOVE)
                {
                    // Ignore sensor jitter: only a real movement counts as the user taking over.
                    if (_lastX != int.MinValue && Math.Abs(s->pt.X - _lastX) + Math.Abs(s->pt.Y - _lastY) > 6) _monitor.MarkInput();
                    _lastX = s->pt.X; _lastY = s->pt.Y;
                }
            }
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    unsafe nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var s = (KBDLLHOOKSTRUCT*)lParam;
            int m = (int)wParam;
            bool physical = (s->flags & LLKHF_INJECTED) == 0;
            if (physical && Shielding)
            {
                if (s->vkCode == 0x1B) // Esc: the user wants their machine back now
                {
                    Volatile.Write(ref _shieldUntil, 0);
                    lock (_shieldLock) _shieldAborted = true;
                    _monitor.MarkInput();
                    return CallNextHookEx(0, code, wParam, lParam);
                }
                Hold(new RawInput(true, (uint)m, s->vkCode, s->scanCode, s->flags, 0, 0, 0));
                return 1;
            }
            if (physical && m is WM_KEYDOWN or WM_SYSKEYDOWN) _monitor.MarkInput();
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    void OnWinEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (ev >= EVENT_OBJECT_CREATE)
        {
            if (idObject != 0 || idChild != 0 || hwnd == 0) return; // window objects only
            if (GetAncestor(hwnd, GA_ROOT) != hwnd) return; // top-level only
        }
        WinEvent?.Invoke(ev, hwnd);
    }

    // ---- Tray --------------------------------------------------------------------------------------------------

    void SetDisabled(bool disabled)
    {
        ControlDisabled = disabled;
        try
        {
            if (disabled) File.WriteAllText(_stateFile, DateTime.Now.ToString("O"));
            else File.Delete(_stateFile);
        }
        catch (IOException) { }
        UpdateTray();
        _tray?.ShowBalloonTip(2000, "UCA", disabled ? "Управление компьютером отключено" : "Управление компьютером включено", ToolTipIcon.Info);
    }

    /// <summary>Orange icon while the agent drives input.</summary>
    public void SetBusy(bool busy)
    {
        Interlocked.Add(ref _busy, busy ? 1 : -1);
        Post(UpdateTray);
    }

    void UpdateTray()
    {
        if (_tray is null) return;
        bool busy = Volatile.Read(ref _busy) > 0;
        _tray.Icon = ControlDisabled ? _iconOff : busy ? _iconBusy : _iconActive;
        _tray.Text = ControlDisabled ? "UCA: управление отключено" : busy ? "UCA: агент работает" : "UCA: готов";
        _statusItem!.Text = _tray.Text;
        _toggleItem!.Text = ControlDisabled ? "Включить управление (Ctrl+Alt+Esc)" : "Отключить управление (Ctrl+Alt+Esc)";
    }

    static Icon MakeIcon(Color c)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var b = new SolidBrush(c);
            g.FillEllipse(b, 1, 1, 30, 30);
            using var f = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
            TextRenderer.DrawText(g, "U", f, new Rectangle(0, 0, 32, 32), Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    void Post(Action a)
    {
        var h = _host;
        if (h is { IsHandleCreated: true, IsDisposed: false }) h.BeginInvoke(a);
    }

    // ---- Confirmation ------------------------------------------------------------------------------------------

    /// <summary>
    /// Shows the R3 confirmation. Only a physical mouse click on "Разрешить" counts: injected input and
    /// window messages from other processes are ignored, and the window has no actionable UIA elements.
    /// Returns true/false, or null on timeout.
    /// </summary>
    public Task<bool?> ConfirmAsync(string headline, string details, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            var dlg = new ConfirmForm(headline, details, timeout, this, _monitor);
            dlg.FormClosed += (_, _) => tcs.TrySetResult(dlg.Result);
            dlg.Show();
            if (!IsWindowVisible(dlg.Handle)) ShowWindow(dlg.Handle, SW_SHOW); // never let a start-hidden hint swallow it
            dlg.Activate();
            // The user may be looking elsewhere (or away): sound, flashing taskbar button and a tray notification.
            SystemSounds.Exclamation.Play();
            Flash(dlg.Handle);
            _tray?.ShowBalloonTip(10000, "UCA ждёт вашего подтверждения", headline, ToolTipIcon.Warning);
        });
        return tcs.Task;
    }

    sealed class ConfirmForm : Form
    {
        readonly string _headline, _details;
        readonly DateTime _deadline;
        readonly UiThread _ui;
        readonly PhysicalInputMonitor _monitor;
        readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
        Rectangle _allow, _deny;
        public bool? Result { get; private set; }

        public ConfirmForm(string headline, string details, TimeSpan timeout, UiThread ui, PhysicalInputMonitor monitor)
        {
            _headline = headline; _details = details; _ui = ui; _monitor = monitor;
            _deadline = DateTime.UtcNow + timeout;
            Text = "UCA — подтвердите действие";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            TopMost = true;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None; // sizes are scaled by hand from DeviceDpi
            ClientSize = new Size(Scale(560), Scale(300));
            BackColor = Color.White;
            DoubleBuffered = true;
            int ticks = 0;
            _timer.Tick += (_, _) =>
            {
                if (DateTime.UtcNow >= _deadline) { Result = null; Close(); return; }
                if (++ticks % 40 == 0) // every 20 s while unanswered
                {
                    SystemSounds.Exclamation.Play();
                    Flash(Handle);
                }
                Invalidate();
            };
            _timer.Start();
        }

        int Scale(int v) => (int)(v * DeviceDpi / 96.0);

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int pad = Scale(18);
            using var hf = new Font("Segoe UI Semibold", 12.5f);
            using var bf = new Font("Segoe UI", 10f);
            using var btnf = new Font("Segoe UI Semibold", 10.5f);
            TextRenderer.DrawText(g, _headline, hf, new Rectangle(pad, pad, ClientSize.Width - 2 * pad, Scale(52)), Color.FromArgb(160, 30, 30),
                TextFormatFlags.WordBreak);
            TextRenderer.DrawText(g, _details, bf, new Rectangle(pad, pad + Scale(56), ClientSize.Width - 2 * pad, Scale(150)), Color.Black,
                TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
            int bw = Scale(170), bh = Scale(40), by = ClientSize.Height - bh - pad;
            _allow = new Rectangle(ClientSize.Width - pad - bw, by, bw, bh);
            _deny = new Rectangle(_allow.Left - Scale(12) - bw, by, bw, bh);
            using (var ab = new SolidBrush(Color.FromArgb(46, 160, 67))) g.FillRectangle(ab, _allow);
            using (var db = new SolidBrush(Color.FromArgb(225, 225, 225))) g.FillRectangle(db, _deny);
            TextRenderer.DrawText(g, "Разрешить", btnf, _allow, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, "Запретить", btnf, _deny, Color.Black, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            var left = _deadline - DateTime.UtcNow;
            TextRenderer.DrawText(g, $"Нажмите мышью. Авто-отказ через {(int)left.TotalMinutes}:{left.Seconds:00}", bf,
                new Point(pad, by + Scale(10)), Color.Gray);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_deny.Contains(e.Location)) { Result = false; Close(); return; }
            if (!_allow.Contains(e.Location)) return;
            // Physical click only: the LL hook must have seen a non-injected button press on this very spot.
            var (px, py) = _ui.LastPhysicalClick;
            var screenAllow = RectangleToScreen(_allow);
            bool physical = Environment.TickCount64 - _monitor.LastClickTick < 1500 && screenAllow.Contains(px, py);
            if (!physical) return;
            Result = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing by any other means (X button, WM_CLOSE from elsewhere) is a refusal, not a timeout.
            if (Result is null && DateTime.UtcNow < _deadline) Result = false;
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }

    public void Dispose()
    {
        Post(Application.ExitThread);
        _thread?.Join(2000);
    }
}
