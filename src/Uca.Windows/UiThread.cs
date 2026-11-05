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
    /// <summary>WM_DISPLAYCHANGE: a monitor was added or removed, or a resolution changed. Raised on the UI thread.</summary>
    public event Action? DisplayChanged;
    public volatile bool ControlDisabled;
    public (int X, int Y) LastPhysicalClick { get; private set; }
    /// <summary>Set when a hook or the kill-switch hotkey could not be installed (the host logs it).</summary>
    public string? SetupError { get; private set; }

    // What the user physically holds down right now (keys by VK, mouse buttons by their down message), as the hooks saw it.
    readonly bool[] _keyDown = new bool[256];
    readonly HashSet<uint> _buttonDown = [];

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
        _host = new HostForm(() => DisplayChanged?.Invoke()) { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, FormBorderStyle = FormBorderStyle.FixedToolWindow, Opacity = 0 };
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
        // Without them UCA cannot tell the user's input from its own: no pause on user activity, no physical-click check.
        if (_mouseHook == 0 || _kbdHook == 0) SetupError = "low-level input hooks not installed: confirmations cannot be approved";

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
        if (!RegisterHotKey(_host.Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x1B))
            SetupError = (SetupError is null ? "" : SetupError + "; ") + "Ctrl+Alt+Esc is taken by another app: use the tray menu to disable control";
        Application.AddMessageFilter(new HotkeyFilter(() => SetDisabled(!ControlDisabled)));

        _ready.Set();
        Application.Run();

        foreach (var h in _winHooks) UnhookWinEvent(h);
        UnhookWindowsHookEx(_mouseHook);
        UnhookWindowsHookEx(_kbdHook);
        _tray.Visible = false;
        _tray.Dispose();
    }

    /// <summary>
    /// The hidden top-level window: it receives the WM_DISPLAYCHANGE broadcast (a sent message, so a message filter never
    /// sees it). Handled here instead of SystemEvents, which would start its own window thread.
    /// </summary>
    sealed class HostForm(Action onDisplayChange) : Form
    {
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DISPLAYCHANGE) onDisplayChange();
            base.WndProc(ref m);
        }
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
    bool _shieldAborted, _shieldKeysOnly, _shieldOpen;
    readonly Lock _shieldLock = new();
    readonly List<RawInput> _shieldBuf = [];

    bool Shielding => Environment.TickCount64 < Volatile.Read(ref _shieldUntil);

    /// <param name="keysOnly">Hold only the keyboard (background actions: the cursor is not ours, keys might land in the wrong window).</param>
    public void ShieldBegin(int maxMs, bool keysOnly = false)
    {
        lock (_shieldLock) { _shieldBuf.Clear(); _shieldAborted = false; _shieldKeysOnly = keysOnly; _shieldOpen = true; }
        Volatile.Write(ref _shieldUntil, Environment.TickCount64 + maxMs);
    }

    /// <summary>
    /// Ends the shield; returns the user's held-back input (to replay) and whether they pressed Esc. A key or button
    /// pressed while held but released after the shield expired (its release went through live) gets its release
    /// appended, so replaying the press can never leave Ctrl/Alt/a mouse button stuck down.
    /// </summary>
    public (List<RawInput> Held, bool Aborted) ShieldEnd()
    {
        Volatile.Write(ref _shieldUntil, 0);
        lock (_shieldLock)
        {
            _shieldOpen = false;
            var held = new List<RawInput>(_shieldBuf);
            _shieldBuf.Clear();
            var openKeys = new Dictionary<uint, RawInput>();
            var openButtons = new Dictionary<uint, RawInput>();
            foreach (var e in held)
            {
                if (e.Keyboard)
                {
                    if (e.IsRelease) openKeys.Remove(e.Vk);
                    else openKeys[e.Vk] = e;
                }
                else if (ButtonUpOf(e.Msg) is { } up) openButtons[up] = e;
                else if (e.IsRelease) openButtons.Remove(e.Msg);
            }
            foreach (var (vk, down) in openKeys)
                if (!_keyDown[vk & 0xFF])
                    held.Add(down with { Msg = down.Msg == WM_SYSKEYDOWN ? (uint)WM_SYSKEYUP : WM_KEYUP });
            foreach (var (up, down) in openButtons)
            {
                bool stillDown;
                lock (_buttonDown) stillDown = _buttonDown.Contains(down.Msg);
                if (!stillDown) held.Add(down with { Msg = up });
            }
            return (held, _shieldAborted);
        }
    }

    static uint? ButtonUpOf(uint msg) => msg switch
    {
        WM_LBUTTONDOWN => WM_LBUTTONUP, WM_RBUTTONDOWN => WM_RBUTTONUP, WM_MBUTTONDOWN => WM_MBUTTONUP, _ => null,
    };

    /// <summary>Holds the event if the shield is still open; false = let it through (ShieldEnd already took the buffer).</summary>
    bool Hold(RawInput e)
    {
        lock (_shieldLock)
        {
            if (!_shieldOpen || !Shielding) return false;
            if (_shieldBuf.Count < 2000) _shieldBuf.Add(e);
            return true;
        }
    }

    unsafe nint MouseHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0)
        {
            var s = (MSLLHOOKSTRUCT*)lParam;
            int msg = (int)wParam;
            if ((s->flags & LLMHF_INJECTED) == 0)
            {
                lock (_buttonDown)
                {
                    if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN) _buttonDown.Add((uint)msg);
                    else if (msg is WM_LBUTTONUP or WM_RBUTTONUP or WM_MBUTTONUP) _buttonDown.Remove((uint)msg - 1);
                }
            }
            if ((s->flags & LLMHF_INJECTED) == 0 && Shielding && !_shieldKeysOnly)
            {
                if (msg == WM_MOUSEMOVE) return 1; // moves are dropped: the cursor goes back to where the user left it anyway
                if (Hold(new RawInput(false, (uint)msg, 0, 0, 0, s->pt.X, s->pt.Y, s->mouseData))) return 1;
            }
            if ((s->flags & LLMHF_INJECTED) == 0)
            {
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
            if (physical) _keyDown[s->vkCode & 0xFF] = m is WM_KEYDOWN or WM_SYSKEYDOWN;
            if (physical && Shielding)
            {
                if (s->vkCode == 0x1B) // Esc: the user wants their machine back now
                {
                    Volatile.Write(ref _shieldUntil, 0);
                    lock (_shieldLock) _shieldAborted = true;
                    _monitor.MarkInput();
                    // Ctrl and Alt were held back, so the system never sees the kill-switch hotkey: honour it here.
                    if (m is WM_KEYDOWN or WM_SYSKEYDOWN && IsDown(0x11, 0xA2, 0xA3) && IsDown(0x12, 0xA4, 0xA5))
                    {
                        Post(() => { if (!ControlDisabled) SetDisabled(true); });
                        return 1;
                    }
                    return CallNextHookEx(0, code, wParam, lParam);
                }
                if (Hold(new RawInput(true, (uint)m, s->vkCode, s->scanCode, s->flags, 0, 0, 0))) return 1;
            }
            if (physical && m is WM_KEYDOWN or WM_SYSKEYDOWN) _monitor.MarkInput();
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    bool IsDown(params uint[] vks) => vks.Any(vk => _keyDown[vk]);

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

    bool Post(Action a)
    {
        var h = _host;
        if (h is not { IsHandleCreated: true, IsDisposed: false }) return false;
        try { h.BeginInvoke(a); return true; }
        catch (InvalidOperationException) { return false; } // window destroyed meanwhile
    }

    // ---- Confirmation ------------------------------------------------------------------------------------------

    /// <summary>
    /// Shows the R3 confirmation. Only a physical mouse click on "Разрешить" counts: injected input and
    /// window messages from other processes are ignored, and the window has no actionable UIA elements.
    /// Returns true/false, or null on timeout.
    /// </summary>
    public Task<bool?> ConfirmAsync(string headline, string details, TimeSpan timeout, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // No UI thread, no dialog: refuse at once instead of leaving the caller (and UCA's action lease) waiting forever.
        if (!Post(() =>
        {
            var dlg = new ConfirmForm(headline, details, timeout, this, _monitor);
            // The call was cancelled (client gave up): the question is void, close it as a refusal.
            var reg = ct.Register(() => Post(() => { if (!dlg.IsDisposed) dlg.Cancel(); }));
            dlg.FormClosed += (_, _) => { reg.Dispose(); tcs.TrySetResult(dlg.Result); };
            dlg.Show();
            if (!IsWindowVisible(dlg.Handle)) ShowWindow(dlg.Handle, SW_SHOW); // never let a start-hidden hint swallow it
            dlg.Activate();
            // The user may be looking elsewhere (or away): sound, flashing taskbar button and a tray notification.
            SystemSounds.Exclamation.Play();
            Flash(dlg.Handle);
            _tray?.ShowBalloonTip(10000, "UCA ждёт вашего подтверждения", headline, ToolTipIcon.Warning);
        })) tcs.TrySetResult(false);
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
        int _detailsHeight;
        long _shownTick = long.MaxValue;
        // A click already on its way when the dialog popped up under the cursor must not approve it.
        const int ArmMs = 700;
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
            // Tall enough for everything the user is approving (long code, multi-line text), within the screen.
            int width = Scale(620);
            using (var bf = new Font("Segoe UI", 10f))
                _detailsHeight = TextRenderer.MeasureText(details, bf, new Size(width - 2 * Scale(18), int.MaxValue), TextFormatFlags.WordBreak).Height;
            int maxDetails = Math.Max(Scale(150), (Screen.PrimaryScreen?.WorkingArea.Height ?? Scale(800)) * 8 / 10 - Scale(170));
            _detailsHeight = Math.Clamp(_detailsHeight + Scale(6), Scale(150), maxDetails);
            ClientSize = new Size(width, Scale(150) + _detailsHeight);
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
            TextRenderer.DrawText(g, _details, bf, new Rectangle(pad, pad + Scale(56), ClientSize.Width - 2 * pad, _detailsHeight), Color.Black,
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

        public void Cancel()
        {
            Result = false;
            Close();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _shownTick = Environment.TickCount64;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_deny.Contains(e.Location)) { Result = false; Close(); return; }
            if (!_allow.Contains(e.Location)) return;
            // Physical click only: the LL hook must have seen a non-injected button press on this very spot, pressed
            // after the dialog had been on screen for a moment (not a click the user had already started elsewhere).
            var (px, py) = _ui.LastPhysicalClick;
            var screenAllow = RectangleToScreen(_allow);
            long pressed = _monitor.LastClickTick;
            bool physical = Environment.TickCount64 - pressed < 1500 && pressed - _shownTick >= ArmMs && screenAllow.Contains(px, py);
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
