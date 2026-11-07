using System.Diagnostics;
using System.Drawing;
using System.Media;
using System.Windows.Forms;
using Uca.Core;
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
    ToolStripMenuItem? _toggleItem, _statusItem, _recentItem;
    Icon? _iconActive, _iconBusy, _iconOff;
    int _busy;
    volatile string? _current; // what the tooltip names while the agent drives input (P2.T17)

    /// <summary>The last 50 actions, for the tray menu (P2.T17).</summary>
    public RecentActions Recent { get; } = new(50);

    // Delegates must stay referenced while hooks are installed.
    LowLevelProc? _mouseProc, _kbdProc;
    WinEventProc? _winEventProc;
    nint _mouseHook, _kbdHook;
    readonly List<nint> _winHooks = [];
    int _lastX = int.MinValue, _lastY;

    public event Action<uint, nint>? WinEvent;
    /// <summary>A window was destroyed (any window: once gone, its handle no longer tells whether it was top-level).</summary>
    public event Action<nint>? WindowDestroyed;
    public event Action? ExitRequested;
    /// <summary>WM_DISPLAYCHANGE: a monitor was added or removed, or a resolution changed. Raised on the UI thread.</summary>
    public event Action? DisplayChanged;
    public volatile bool ControlDisabled;
    public (int X, int Y) LastPhysicalClick { get; private set; }
    /// <summary>Set when a hook or the kill-switch hotkey could not be installed (the host logs it).</summary>
    public string? SetupError { get; private set; }
    /// <summary>The startup self-check of this thread's QoS and priority (the host logs it).</summary>
    public string? QosState { get; private set; }
    int _flashes;
    /// <summary>Taskbar flashes seen so far (any window's): a refused focus request shows as one. Read as a difference.</summary>
    public int Flashes => Volatile.Read(ref _flashes);
    readonly nint[] _flashed = new nint[32]; // the window of each recent flash, slot = its number % 32
    readonly Lock _flashLock = new();

    void OnFlash(nint hwnd)
    {
        lock (_flashLock) _flashed[_flashes++ % _flashed.Length] = hwnd;
    }

    /// <summary>
    /// <see cref="Flashes"/> now, and the windows that flashed since it was <paramref name="since"/> (the last 32 at most),
    /// read together.
    /// </summary>
    public (int Now, List<nint> Windows) FlashedSince(int since)
    {
        lock (_flashLock)
        {
            var list = new List<nint>();
            for (int i = Math.Max(since, _flashes - _flashed.Length); i < _flashes; i++) list.Add(_flashed[i % _flashed.Length]);
            return (_flashes, list);
        }
    }

    // Callback counters for the resource sampler. Written only by this thread (plain increments keep the hooks cheap),
    // read from the sampler's thread: a value one callback behind is fine.
    long _mouseCalls, _kbdCalls;
    readonly long[] _winEventCalls = new long[WinEventKinds.Count];
    /// <summary>Low-level hook callbacks so far (every call, also the ones UCA ignores).</summary>
    public (long Mouse, long Keyboard) HookCalls => (Volatile.Read(ref _mouseCalls), Volatile.Read(ref _kbdCalls));
    /// <summary>WinEvent callbacks so far per <see cref="WinEventKinds"/> slot, before any filtering.</summary>
    public long[] WinEventCalls()
    {
        var a = new long[_winEventCalls.Length];
        for (int i = 0; i < a.Length; i++) a[i] = Volatile.Read(ref _winEventCalls[i]);
        return a;
    }

    /// <summary>Hook callback duration, pump latency and (fixture mode) end-to-end delivery, written on this thread only.</summary>
    public LatencyMeters Latency { get; } = new(Stopwatch.Frequency);
    nint _hostHandle;
    long _pingSent; // QPC stamp of the ping in flight, 0 when none
    volatile bool _fixture;
    System.Threading.Timer? _pingTimer;
    static readonly int InputSize = System.Runtime.InteropServices.Marshal.SizeOf<INPUT>();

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
        // The hook owner must answer every input event within the hook timeout even when UCA is a background process
        // on battery: a demoted thread here lags the user's own mouse and keyboard.
        QosState = ThreadTuning.ApplyToCurrent(Uca.Core.ThreadRole.InputHooks);
        Application.EnableVisualStyles();
        _host = new HostForm(() => DisplayChanged?.Invoke(), OnFlash, OnPing) { ShellMsg = (int)RegisterWindowMessageW("SHELLHOOK"), ShowInTaskbar = false, WindowState = FormWindowState.Minimized, FormBorderStyle = FormBorderStyle.FixedToolWindow, Opacity = 0 };
        _hostHandle = _host.Handle; // create the window without showing it
        // Shell notifications, only to count taskbar flashes for the disturbance ledger (passive: changes nothing).
        RegisterShellHookWindow(_host.Handle);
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
        _recentItem = new ToolStripMenuItem("Последние действия");
        _recentItem.DropDownItems.Add(new ToolStripMenuItem("(пока нет)") { Enabled = false }); // keeps the submenu arrow
        _recentItem.DropDownOpening += (_, _) => FillRecent();
        menu.Items.Add(_recentItem);
        menu.Items.Add("Живой журнал", null, (_, _) => Process.Start(Environment.ProcessPath!, "log"));
        menu.Items.Add("Отчёт об ошибках", null, (_, _) => Process.Start(Environment.ProcessPath!, "report"));
        menu.Items.Add("Папка журнала", null, (_, _) => Process.Start(new ProcessStartInfo(_journalDir) { UseShellExecute = true }));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitRequested?.Invoke());
        _tray = new NotifyIcon { ContextMenuStrip = menu, Visible = true };
        UpdateTray();

        // UCA's own windows are never the user's (the hooks skip them, so the tracker could not move on from one).
        var fgAtStart = GetAncestor(GetForegroundWindow(), GA_ROOT);
        Focus.Reset(WindowService.IsOwn(fgAtStart) || IsIconic(fgAtStart) ? 0 : fgAtStart); // a minimized window is nobody's
        _mouseProc = MouseHook;
        _kbdProc = KeyboardHook;
        if (HookThreadSwitch)
        {
            // P2.T3 (on by default since the 2026-11-07 run; UCA_HOOKTHREAD=0 turns it off): the low-level hooks on a thread of their own with a bare message
            // loop, so the tray, the dialogs and the shell messages of this thread never delay the user's input.
            _inputThread = new Thread(RunInputHooks) { IsBackground = true, Name = "uca-input" };
            _inputThread.Start();
            _inputReady.Wait(TimeSpan.FromSeconds(5));
        }
        else
        {
            var mod = GetModuleHandleW(null);
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, mod, 0);
            _kbdHook = SetWindowsHookExW(WH_KEYBOARD_LL, _kbdProc, mod, 0);
        }
        // Without them UCA cannot tell the user's input from its own: no pause on user activity, no physical-click check.
        if (_mouseHook == 0 || _kbdHook == 0) SetupError = "low-level input hooks not installed: confirmations cannot be approved";

        _eventsThread = new Thread(RunEvents) { IsBackground = true, Name = "uca-events" };
        _eventsThread.Start();
        _eventsReady.Wait(TimeSpan.FromSeconds(5));

        // Kill switch: Ctrl+Alt+Esc toggles "control disabled".
        if (!RegisterHotKey(_host.Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x1B))
            SetupError = (SetupError is null ? "" : SetupError + "; ") + "Ctrl+Alt+Esc is taken by another app: use the tray menu to disable control";
        Application.AddMessageFilter(new HotkeyFilter(() => SetDisabled(!ControlDisabled)));

        _ready.Set();
        Application.Run();

        if (_eventsThreadId != 0) PostThreadMessageW(_eventsThreadId, WM_QUIT, 0, 0);
        _eventsThread?.Join(1000);
        if (_inputThreadId != 0) PostThreadMessageW(_inputThreadId, WM_QUIT, 0, 0); // it unhooks on its own thread
        _inputThread?.Join(1000);
        DeregisterShellHookWindow(_host.Handle);
        if (_inputThread is null)
        {
            UnhookWindowsHookEx(_mouseHook);
            UnhookWindowsHookEx(_kbdHook);
        }
        _tray.Visible = false;
        _tray.Dispose();
    }

    Thread? _eventsThread;
    volatile uint _eventsThreadId;
    readonly ManualResetEventSlim _eventsReady = new();

    /// <summary>
    /// The input hooks on their own thread (P2.T3), unless UCA_HOOKTHREAD=0. Measured on 2026-11-07 against the day before
    /// on the UI thread: pump p99 3.4 → 0.73 ms, worst pump 40 → 5 ms, callback worst 10.5 → 0.55 ms (on the UI thread a
    /// callback waiting in CallNextHookEx also ran the messages sent to that thread).
    /// </summary>
    static readonly bool HookThreadSwitch = Environment.GetEnvironmentVariable("UCA_HOOKTHREAD") != "0";
    Thread? _inputThread;
    volatile uint _inputThreadId;
    readonly ManualResetEventSlim _inputReady = new();

    /// <summary>Where the hooks run: "ui" (with the tray) or "input" (their own thread).</summary>
    public string HookThread => _inputThread is null ? "ui" : "input";

    /// <summary>
    /// The uca-input thread: owns both low-level hooks and nothing else. Its loop handles only the latency ping (so the
    /// latency meters keep one writer: this thread) and WM_QUIT; the callbacks themselves arrive through GetMessage.
    /// </summary>
    void RunInputHooks()
    {
        QosState = ThreadTuning.ApplyToCurrent(Uca.Core.ThreadRole.InputHooks);
        _inputThreadId = GetCurrentThreadId();
        var mod = GetModuleHandleW(null);
        _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc!, mod, 0);
        _kbdHook = SetWindowsHookExW(WH_KEYBOARD_LL, _kbdProc!, mod, 0);
        _inputReady.Set();
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            if (msg.hwnd == 0 && msg.message == WM_UCA_PING) { OnPing(msg.wParam); continue; }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        UnhookWindowsHookEx(_mouseHook);
        UnhookWindowsHookEx(_kbdHook);
    }

    /// <summary>
    /// WinEvent hooks on a thread of their own (P1.T19). A foreground change looks the process up (elevation), judges
    /// the user's window and may wake waiters: on the input-hook thread that work delayed the user's keys and mouse, and a
    /// low-level hook that misses its timeout is removed by Windows without a word. Out-of-context WinEvents arrive
    /// through this thread's own message loop.
    /// </summary>
    void RunEvents()
    {
        _eventsThreadId = GetCurrentThreadId();
        _winEventProc = OnWinEvent;
        foreach (var (min, max) in new[]
                 {
                     (EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND), (EVENT_SYSTEM_MENUPOPUPSTART, EVENT_SYSTEM_MENUPOPUPEND),
                     (EVENT_SYSTEM_DIALOGSTART, EVENT_SYSTEM_DIALOGEND), (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
                     (EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE), (EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_NAMECHANGE),
                     (EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED), (EVENT_SYSTEM_DESKTOPSWITCH, EVENT_SYSTEM_DESKTOPSWITCH),
                 })
            _winHooks.Add(SetWinEventHook(min, max, 0, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS));
        _elementProc = OnElementEvent;
        var timer = SetTimer(0, 0, 1000, 0); // element watch housekeeping: idle TTL, the end of a storm pause
        _eventsReady.Set();
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            // Thread messages (no window): the element hooks are installed and removed here, on the thread that owns them.
            if (msg.hwnd == 0 && msg.message is WM_UCA_WATCH or WM_UCA_UNWATCH or WM_TIMER)
            {
                try { ElementMessage(msg.message, (int)msg.wParam); }
                catch (Exception) { /* a hook that would not install: that process just settles on the fixed wait */ }
                continue;
            }
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
        KillTimer(0, timer);
        foreach (var h in _winHooks) UnhookWinEvent(h);
        foreach (var pid in _elementHooks.Keys.ToList()) UnhookElements(pid);
    }

    // ---- Element WinEvents (P1.T19), all on the events thread ----------------------------------------------------

    /// <summary>Which Chromium/Firefox processes raise element events to UCA, and when their elements last changed.</summary>
    public ElementWatch Elements { get; } = new();

    WinEventProc? _elementProc;
    readonly Dictionary<int, nint[]> _elementHooks = [];
    readonly Dictionary<nint, int> _hookPid = [];
    static readonly uint[] ElementEvents =
        [EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_VALUECHANGE, EVENT_OBJECT_REORDER, EVENT_OBJECT_STATECHANGE, EVENT_OBJECT_LIVEREGIONCHANGED];

    /// <summary>
    /// UCA acts on a window of this process: if its framework raises element events (Chromium, Electron, Firefox), they
    /// are watched for a while, so the action's effects settle on them (P1.T7). Any thread.
    /// </summary>
    public void WatchElements(WindowInfo? w)
    {
        if (w is null || _eventsThreadId == 0 || !AppClasses.HasElementSignals(AppClasses.Classify(w.App, w.ClassName))) return;
        PostThreadMessageW(_eventsThreadId, WM_UCA_WATCH, w.Pid, 0);
    }

    void ElementMessage(uint message, int pid)
    {
        if (message == WM_UCA_WATCH)
        {
            var (verdict, evict) = Elements.Use(pid);
            if (evict != 0) UnhookElements(evict);
            if (verdict == WatchVerdict.Hook) HookElements(pid);
        }
        else if (message == WM_UCA_UNWATCH) UnhookElements(pid);
        else
        {
            var (unhook, hook) = Elements.Tick();
            foreach (var p in unhook) UnhookElements(p);
            foreach (var p in hook) HookElements(p);
        }
    }

    void HookElements(int pid)
    {
        if (_elementHooks.ContainsKey(pid)) return;
        // One hook per event: a range would also bring LOCATIONCHANGE (every caret and cursor move) and the selection storm.
        var hooks = ElementEvents.Select(ev => SetWinEventHook(ev, ev, 0, _elementProc!, (uint)pid, 0, WINEVENT_OUTOFCONTEXT)).ToArray();
        _elementHooks[pid] = hooks;
        foreach (var h in hooks) if (h != 0) _hookPid[h] = pid;
    }

    void UnhookElements(int pid)
    {
        if (!_elementHooks.Remove(pid, out var hooks)) return;
        foreach (var h in hooks)
            if (h != 0)
            {
                UnhookWinEvent(h);
                _hookPid.Remove(h);
            }
    }

    /// <summary>Per element event: record it and nothing more (out of context, on the events thread).</summary>
    void OnElementEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        _winEventCalls[WinEventKinds.Element]++;
        // Chromium and Firefox raise their accessibility objects' events on the client object (idChild = the element).
        if (idObject != OBJID_CLIENT || !_hookPid.TryGetValue(hook, out var pid)) return;
        // Per top-level window: a process runs many (VS Code, a browser), and each settles on its own.
        nint root = hwnd == 0 ? 0 : GetAncestor(hwnd, GA_ROOT);
        // A flood: its hooks come off for a while (removed by a message: not from inside their own callback).
        if (Elements.OnEvent(pid, root) == WatchVerdict.Unhook) PostThreadMessageW(_eventsThreadId, WM_UCA_UNWATCH, pid, 0);
    }

    /// <summary>
    /// The hidden top-level window: it receives the WM_DISPLAYCHANGE broadcast (a sent message, so a message filter never
    /// sees it). Handled here instead of SystemEvents, which would start its own window thread.
    /// </summary>
    sealed class HostForm(Action onDisplayChange, Action<nint> onFlash, Action<nint> onPing) : Form
    {
        public int ShellMsg = -1;

        // Never the foreground: a tool window that does not activate (live 2026-11-06: restored and activated as if it
        // were the user's window, it sat invisible in front and took their keys).
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DISPLAYCHANGE) onDisplayChange();
            else if (m.Msg == WM_UCA_PING) { onPing(m.WParam); return; }
            else if (m.Msg == ShellMsg && ShellMsg > 0 && (int)m.WParam == HSHELL_FLASH) onFlash(m.LParam);
            base.WndProc(ref m);
        }
    }

    // ---- Hook latency ------------------------------------------------------------------------------------------
    // The hooks' own timestamps tick in 15.6 ms steps; QPC is needed to check a 1 ms p99. Three meters: the callback's
    // duration, a ping through this thread's pump every 2 s, and in fixture mode a stamped SendInput probe.

    /// <summary>
    /// Starts the pump ping (the daemon only). <paramref name="fixture"/> also sends the end-to-end probe: a zero-length
    /// mouse move tagged with <see cref="TestMarker"/>, swallowed by the hook. Fixture mode is for a consented run only:
    /// injected input resets the system idle timer, so it never runs by default.
    /// </summary>
    public void StartLatencyPings(bool fixture)
    {
        _fixture = fixture;
        _pingTimer ??= new System.Threading.Timer(_ => Ping(), null, 2000, 2000);
    }

    void Ping()
    {
        if (_hostHandle == 0) return;
        // One ping at a time: a stalled pump is measured to its end, not hidden by newer pings.
        long now = Stopwatch.GetTimestamp();
        // A ping unanswered for 30 s was dropped (a full queue), not slow: start over rather than stop pinging for good.
        long prev = Interlocked.Read(ref _pingSent);
        if (prev != 0 && now - prev > 30 * Stopwatch.Frequency) Interlocked.CompareExchange(ref _pingSent, 0, prev);
        // Through the pump of the thread that owns the hooks: theirs is the latency the user feels.
        if (Interlocked.CompareExchange(ref _pingSent, now, 0) == 0
            && !(_inputThreadId != 0 ? PostThreadMessageW(_inputThreadId, WM_UCA_PING, (nint)now, 0) : PostMessageW(_hostHandle, WM_UCA_PING, (nint)now, 0)))
            Interlocked.Exchange(ref _pingSent, 0);
        if (!_fixture) return;
        var probe = new INPUT
        {
            type = INPUT_MOUSE,
            u = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_MOVE, dwExtraInfo = (nint)TestMarker.Encode(Stopwatch.GetTimestamp()) } },
        };
        SendInput(1, [probe], InputSize);
        InputService.NoteOwn();
    }

    void OnPing(nint stamp)
    {
        long now = Stopwatch.GetTimestamp();
        // Only the ping UCA posted counts: another process posting this message id cannot feed the meter.
        if (stamp == 0 || Interlocked.CompareExchange(ref _pingSent, 0, stamp) != stamp) return;
        Latency.Note(LatencyMeter.Pump, stamp, now);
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
    // colliding with ours, then replayed where they were working. ShieldState decides; the hooks below only act on it.

    // UCA_SHIELD_FOREIGN (default off) also holds unmarked injected input: flipped only after a consented OSK check.
    readonly ShieldState _shield = new() { HoldForeign = ShieldState.ForeignFromEnv(Environment.GetEnvironmentVariable("UCA_SHIELD_FOREIGN")) };

    /// <param name="leaseMs">Held this long without a heartbeat (see <see cref="ShieldState.Heartbeat"/>).</param>
    /// <param name="kind">Where the user's Esc goes (<see cref="ShieldKind"/>).</param>
    public void ShieldBegin(int leaseMs, ShieldMode mode, ShieldKind kind) => _shield.Begin(leaseMs, mode, kind);

    /// <summary>The burst made progress: extends the shield (capped); the ms left, long.MaxValue without one.</summary>
    public long ShieldHeartbeat() => _shield.Heartbeat();

    /// <summary>Holds more from now on (a keyboard burst needs the real mouse); true if the mode changed.</summary>
    public bool ShieldEscalate(ShieldMode mode) => _shield.Escalate(mode);

    /// <summary>The user's own mouse input went through live during the current shield.</summary>
    public bool ShieldUserMovedMouse => _shield.UserMovedMouse;

    /// <summary>Ends the shield: the user's held-back input (to replay), whether they pressed Esc, what overflowed.</summary>
    public ShieldResult ShieldEnd() => _shield.End();

    /// <summary>Ends the focus guard's shield <paramref name="gen"/>; null when a burst took it over (it replays then).</summary>
    public ShieldResult? ShieldEndIf(int gen) => _shield.EndIf(gen);

    /// <summary>The focus guard's shield <paramref name="gen"/> is still open and its own.</summary>
    public bool ShieldIsCurrent(int gen) => _shield.IsCurrent(gen);

    // ---- Focus guard: a late steal by a window of a process UCA acted on ----------------------------------------

    /// <summary>How long the focus guard holds the user's keys while their window is handed back (give-back caps at 1.5 s).</summary>
    public const int GuardLeaseMs = 2000;

    /// <summary>
    /// A window of a process UCA just acted on came to the front by itself after the action (a Save As dialog opening a
    /// moment late, an app activating itself): (stealer, the user's window, the guard shield's generation). The user's
    /// keys are held from here on; the handler gives their window back and replays them. Raised on the UI thread.
    /// </summary>
    public event Action<nint, nint, int>? FocusStolen;

    void GuardFocus(nint root, int pid)
    {
        if (ControlDisabled || FocusStolen is not { } stolen) return;
        var user = (nint)Focus.UserWindow;
        if (user == 0 || user == root) return;
        // A dialog of the user's own window is theirs to see; a hidden, minimized or hung window cannot take the focus back.
        if (!IsWindowVisible(user) || IsIconic(user) || IsHungAppWindow(user) || OwnedBy(root, user)) return;
        GetWindowThreadProcessId(user, out uint userPid);
        bool ownDialog = false;
        if (GetWindow(root, GW_OWNER) is var owner and not 0)
        {
            GetWindowThreadProcessId(owner, out uint ownerPid);
            ownDialog = ownerPid == (uint)pid && userPid != (uint)pid;
        }
        if (!Focus.Stolen(root, pid, ownDialog)) return;
        if (!_shield.TryBeginGuard(GuardLeaseMs, out int gen)) return; // a burst or background action holds its own
        stolen(root, user, gen);
    }

    /// <summary>
    /// A burst or background action ended: a steal during its wrap-up (after its give-back, before it ended) raised its
    /// foreground event while the guard had to stay out, and no other will come. Judged again on the UI thread.
    /// </summary>
    public void RecheckSteal() => Post(() =>
    {
        var fg = GetAncestor(GetForegroundWindow(), GA_ROOT);
        if (fg == 0 || fg == (nint)Focus.UserWindow) return;
        GetWindowThreadProcessId(fg, out uint pid);
        GuardFocus(fg, (int)pid);
    });

    static bool OwnedBy(nint w, nint owner)
    {
        for (int i = 0; i < 8 && (w = GetWindow(w, GW_OWNER)) != 0; i++)
            if (w == owner) return true;
        return false;
    }

    static InputOrigin OriginOf(bool injected, nint extraInfo) =>
        !injected ? InputOrigin.Physical : extraInfo == UcaInputMarker ? InputOrigin.UcaMarked : InputOrigin.ForeignInjected;

    /// <summary>
    /// Unmarked input during UCA's own pattern call is the provider's (in-process UIA/MSAA proxies): never held as the
    /// user's, even with UCA_SHIELD_FOREIGN, or it would be replayed into the user's window.
    /// </summary>
    static InputOrigin ShieldOrigin(InputOrigin origin, InputActivity activity) =>
        activity == InputActivity.Unattributed ? InputOrigin.UcaMarked : origin;

    // ---- Presence: what the user holds, which window is theirs, whose injected input it is ---------------------

    /// <summary>What the user holds down (fed by the hooks; reconciled and reset by the agent before a burst).</summary>
    public HeldInputs Held { get; } = new();
    /// <summary>The user's own window, decided in the hooks as clicks, switch gestures and foreground changes arrive.</summary>
    public UserFocusTracker Focus { get; } = new();
    /// <summary>Process owner of a window is elevated (set by the host; asked when the foreground changes).</summary>
    public Func<uint, bool>? IsElevatedPid { get; set; }
    int _patternCalls, _unattributed;
    volatile bool _fgElevated;

    /// <summary>An elevated window is in front: the hooks do not see the input going to it.</summary>
    public bool ForegroundElevated => _fgElevated;

    /// <summary>
    /// UCA's own UI Automation pattern call runs: in-process UIA/MSAA proxies may inject unmarked input meanwhile, which
    /// is then journaled as unattributed instead of counting as the user.
    /// </summary>
    public void PatternCallBegin() => Interlocked.Increment(ref _patternCalls);
    public void PatternCallEnd() => Interlocked.Decrement(ref _patternCalls);
    /// <summary>Unattributed injected events since the last call (and resets the count).</summary>
    public int TakeUnattributed() => Interlocked.Exchange(ref _unattributed, 0);

    InputActivity ActivityOf(InputOrigin origin)
    {
        var a = Presence.Attribute(origin, Volatile.Read(ref _patternCalls) > 0);
        if (a == InputActivity.Unattributed) Interlocked.Increment(ref _unattributed);
        return a;
    }

    /// <summary>Before the shield decides: a press it holds back is still physically down.</summary>
    unsafe void NoteHeldMouse(int msg, MSLLHOOKSTRUCT* s)
    {
        var (b, down) = ShieldState.ButtonOf((uint)msg, s->mouseData);
        if (b < 0) Held.OnEvent();
        else Held.OnButton(b, down);
    }

    /// <summary>
    /// After the shield let it through: a click it holds back has not happened yet (its replay is UCA's input, and the
    /// window it would have picked may be covered by the target by then).
    /// </summary>
    unsafe void NoteUserClick(MSLLHOOKSTRUCT* s)
    {
        var root = GetAncestor(WindowFromPoint(s->pt), GA_ROOT);
        char* cls = stackalloc char[64];
        int n = root == 0 ? 0 : GetClassNameW(root, cls, 64);
        Focus.OnClick(root, UserFocusTracker.IsShellSurface(new ReadOnlySpan<char>(cls, Math.Max(0, n))));
    }

    // Entry to exit by QPC, around everything the hook does (CallNextHookEx included: Windows waits for all of it), and
    // UCA's own part alone: the hooks installed before UCA's run inside CallNextHookEx.
    nint MouseHook(int code, nint wParam, nint lParam)
    {
        long t0 = Stopwatch.GetTimestamp();
        return Chain(MouseHookCore(code, wParam, lParam, t0), t0, code, wParam, lParam);
    }

    nint KeyboardHook(int code, nint wParam, nint lParam)
    {
        long t0 = Stopwatch.GetTimestamp();
        return Chain(KeyboardHookCore(code, wParam, lParam), t0, code, wParam, lParam);
    }

    /// <param name="own">The hook's own answer (held or swallowed), or null: pass the event on.</param>
    nint Chain(nint? own, long t0, int code, nint wParam, nint lParam)
    {
        long t1 = Stopwatch.GetTimestamp();
        Latency.Note(LatencyMeter.Own, t0, t1);
        var r = own ?? CallNextHookEx(0, code, wParam, lParam);
        Latency.Note(LatencyMeter.Callback, t0, Stopwatch.GetTimestamp());
        return r;
    }

    /// <returns>1 when held or swallowed; null to pass the event on.</returns>
    unsafe nint? MouseHookCore(int code, nint wParam, nint lParam, long entry)
    {
        _mouseCalls++;
        if (code >= 0)
        {
            _monitor.MarkSeen(); // any event, filtered or held ones too (Presence.UserLastInput)
            var s = (MSLLHOOKSTRUCT*)lParam;
            int msg = (int)wParam;
            bool injected = (s->flags & LLMHF_INJECTED) != 0;
            // The fixture's stamped probe: measured and swallowed, never shown to the shield, the monitor or any app.
            if (TestMarker.IsProbe(_fixture, injected, s->dwExtraInfo))
            {
                Latency.Note(LatencyMeter.EndToEnd, entry - TestMarker.Elapsed(s->dwExtraInfo, entry), entry);
                return 1;
            }
            var origin = OriginOf(injected, s->dwExtraInfo);
            var activity = ActivityOf(origin);
            if (activity == InputActivity.User) NoteHeldMouse(msg, s);
            var decision = _shield.OnMouse(ShieldOrigin(origin, activity), (uint)msg, s->pt.X, s->pt.Y, s->mouseData);
            if (decision is ShieldDecision.Hold or ShieldDecision.Swallow) return 1;
            if (activity == InputActivity.User)
            {
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN) NoteUserClick(s);
                if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                {
                    // Only a physical click can ever approve a confirmation: injected ones count as activity, nothing more.
                    if (origin == InputOrigin.Physical)
                    {
                        LastPhysicalClick = (s->pt.X, s->pt.Y);
                        _monitor.MarkClick();
                    }
                    else _monitor.MarkInput();
                }
                else if (msg is WM_MOUSEWHEEL or WM_MOUSEHWHEEL or WM_XBUTTONDOWN) _monitor.MarkInput();
                else if (msg == WM_MOUSEMOVE)
                {
                    // Ignore sensor jitter: only a real movement counts as the user taking over. Under a live-cursor
                    // shield it is the user's own cursor: they are around, but the keyboard burst goes on.
                    if (_lastX != int.MinValue && Math.Abs(s->pt.X - _lastX) + Math.Abs(s->pt.Y - _lastY) > 6)
                    {
                        if (decision == ShieldDecision.Live) _monitor.MarkPresence();
                        else _monitor.MarkInput();
                    }
                    _lastX = s->pt.X; _lastY = s->pt.Y;
                }
            }
        }
        return null;
    }

    unsafe nint? KeyboardHookCore(int code, nint wParam, nint lParam)
    {
        _kbdCalls++;
        if (code >= 0)
        {
            _monitor.MarkSeen();
            var s = (KBDLLHOOKSTRUCT*)lParam;
            int m = (int)wParam;
            var origin = OriginOf((s->flags & LLKHF_INJECTED) != 0, s->dwExtraInfo);
            var activity = ActivityOf(origin);
            bool down = m is WM_KEYDOWN or WM_SYSKEYDOWN;
            if (activity == InputActivity.User) Held.OnKey(s->vkCode, down); // a key the shield holds back is still down
            switch (_shield.OnKey(ShieldOrigin(origin, activity), (uint)m, s->vkCode, s->scanCode, s->flags))
            {
                case ShieldDecision.Hold or ShieldDecision.Swallow:
                    // Keys the focus guard holds are the user typing: a burst must still wait for them to pause.
                    if (activity == InputActivity.User && down && _shield.FocusGuardOpen) _monitor.MarkKey();
                    return 1;
                case ShieldDecision.Abort:
                    _monitor.MarkInput();
                    return null;
                case ShieldDecision.AbortSwallowed: // a burst's Esc stops UCA only: neither the target nor the user's window sees it
                    _monitor.MarkInput();
                    return 1;
                case ShieldDecision.KillSwitch:
                    _monitor.MarkInput();
                    Post(() => { if (!ControlDisabled) SetDisabled(true); });
                    return 1;
            }
            if (activity == InputActivity.User)
            {
                // Only keys that reached the system: an Alt+Tab held back by the shield switched nothing (yet).
                Focus.OnKey(s->vkCode, down);
                if (down) _monitor.MarkKey();
            }
        }
        return null;
    }
    void OnWinEvent(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        _winEventCalls[WinEventKinds.Slot(ev)]++;
        if (ev == EVENT_SYSTEM_DESKTOPSWITCH)
        {
            // Lock, UAC, Ctrl+Alt+Del: releases made there never reach the hooks.
            Held.Reset();
            Focus.ResetModifiers();
            return;
        }
        if (ev == EVENT_SYSTEM_FOREGROUND && hwnd != 0) OnForeground(GetAncestor(hwnd, GA_ROOT));
        if (ev >= EVENT_OBJECT_CREATE)
        {
            if (idObject != 0 || idChild != 0 || hwnd == 0) return; // window objects only
            if (ev == EVENT_OBJECT_DESTROY) WindowDestroyed?.Invoke(hwnd);
            if (GetAncestor(hwnd, GA_ROOT) != hwnd) return; // top-level only
        }
        WinEvent?.Invoke(ev, hwnd);
    }

    void OnForeground(nint root)
    {
        GetWindowThreadProcessId(root, out uint pid);
        bool elevated = IsElevatedPid?.Invoke(pid) == true;
        // Input to an elevated window is invisible to the hooks: back from one, what they saw held means nothing.
        if (_fgElevated && !elevated)
        {
            Held.Reset();
            Focus.ResetModifiers();
        }
        _fgElevated = elevated;
        if (Focus.OnForeground(root, (int)pid) == FocusAdoption.NotAdopted) GuardFocus(root, (int)pid);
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

    /// <summary>One tray notification (no window, no focus change).</summary>
    public void Notify(string title, string text) => Post(() => _tray?.ShowBalloonTip(10000, title, text, ToolTipIcon.Warning));

    /// <summary>Orange icon while the agent drives input.</summary>
    public void SetBusy(bool busy)
    {
        if (Interlocked.Add(ref _busy, busy ? 1 : -1) == 0) _current = null;
        Post(UpdateTray);
    }

    /// <summary>The action the tooltip names until the agent goes idle (P2.T17).</summary>
    public void SetCurrent(string action, string? app)
    {
        _current = TrayText.Current(action, app);
        Post(UpdateTray);
    }

    void FillRecent()
    {
        var items = _recentItem!.DropDownItems;
        items.Clear();
        var recent = Recent.Snapshot();
        if (recent.Length == 0) items.Add(new ToolStripMenuItem("(пока нет)") { Enabled = false });
        foreach (var e in recent) items.Add(new ToolStripMenuItem(TrayText.MenuLine(e)));
    }

    void UpdateTray()
    {
        if (_tray is null) return;
        bool busy = Volatile.Read(ref _busy) > 0;
        _tray.Icon = ControlDisabled ? _iconOff : busy ? _iconBusy : _iconActive;
        _tray.Text = TrayText.Tooltip(ControlDisabled, busy, _current);
        _statusItem!.Text = _tray.Text.Replace("&", "&&");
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
            // Shown without taking focus: what the user is typing keeps going to their own window, not into the dialog.
            dlg.Show();
            if (!IsWindowVisible(dlg.Handle)) ShowWindow(dlg.Handle, SW_SHOWNOACTIVATE); // never let a start-hidden hint swallow it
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
        public bool? Result { get; private set; }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle = (int)ConfirmGate.ExStyle(cp.ExStyle);
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            // Clicking "Разрешить" must not pull focus from the user's window either: the click is delivered, no activation.
            if (m.Msg == ConfirmGate.WmMouseActivate) { m.Result = ConfirmGate.MaNoActivate; return; }
            base.WndProc(ref m);
        }

        public ConfirmForm(string headline, string details, TimeSpan timeout, UiThread ui, PhysicalInputMonitor monitor)
        {
            _headline = headline; _details = details; _ui = ui; _monitor = monitor;
            _deadline = DateTime.UtcNow + timeout;
            Text = "UCA — подтвердите действие";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = true; // topmost: see CreateParams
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
            if (!ConfirmGate.IsPhysicalApproval(Environment.TickCount64, _monitor.LastClickTick, _shownTick, RectangleToScreen(_allow).Contains(px, py))) return;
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
        _pingTimer?.Dispose();
        Post(Application.ExitThread);
        _thread?.Join(2000);
    }
}
