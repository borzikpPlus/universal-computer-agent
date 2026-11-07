using System.Diagnostics;
using System.Text;
using System.Windows.Forms;
using Interop.UIAutomationClient;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>
/// `uca dev giveback` (spike S18): how to hand the foreground back to the user's window after a target took it, while
/// the user's own typing is the last input (then Windows refuses a plain SetForegroundWindow and flashes). The steal is
/// UCA's real one: a UI Automation SetValue on a Win32 edit of the target fixture activates it. Each method is timed
/// until the user's window is in front (500 ms at most); taskbar flashes (shell hook), menu mode in the user's window
/// and an Alt left down are counted. Trials wait for a key the user typed within 300 ms, so the user must keep typing
/// in the "UCA S18 user" window for the whole run. GO for a fast path: >=95% success, p95 <= 50 ms, 0 flashes, 0 menu
/// mode, in 100 trials.
/// </summary>
public static class GiveBackBench
{
    const int UIA_NamePropertyId = 30005, Pat_Value = 10002;
    static readonly string[] Methods = ["plain", "zero-move", "masked-alt", "attach"];

    readonly record struct Trial(bool Ok, long Ms, int Flashes, bool MenuMode, bool AltDown);

    public static string Run(InputService input, nint user, nint target, int trials, int waitForTypingSec = 600)
    {
        var flashes = new FlashCounter();
        var uia = new CUIAutomation8();
        var sb = new StringBuilder();
        try
        {
            var edit = uia.ElementFromHandle(target).FindFirst(TreeScope.TreeScope_Descendants, uia.CreatePropertyCondition(UIA_NamePropertyId, "S22 text"))
                       ?? throw new InvalidOperationException("the target fixture's text box was not found");
            var value = (IUIAutomationValuePattern)edit.GetCurrentPattern(Pat_Value);
            foreach (var method in Methods)
            {
                var rs = new List<Trial>();
                int noSteal = 0, noTyping = 0;
                while (rs.Count < trials)
                {
                    if (!UserTypedWithin(300, waitForTypingSec * 1000L)) { noTyping++; break; }
                    if (WindowService.Foreground() != user) { Thread.Sleep(100); continue; } // the user is elsewhere: wait for them
                    try { value.SetValue($"s18 {Environment.TickCount64 % 100000}"); } catch (System.Runtime.InteropServices.COMException) { }
                    if (!WaitFor(target, 300)) { noSteal++; if (noSteal > trials * 3) break; continue; }
                    int f0 = flashes.Count;
                    var sw = Stopwatch.StartNew();
                    GiveBack(input, method, user);
                    bool ok = WaitFor(user, 500);
                    long ms = sw.ElapsedMilliseconds;
                    Thread.Sleep(150); // late flashes and menu mode show a moment after
                    rs.Add(new Trial(ok, ms, flashes.Count - f0, InMenuMode(user), InputService.IsDown(0x12)));
                    if (!ok) { try { new WindowService().Activate(user, input); } catch (Uca.Core.UcaException) { } }
                }
                sb.Append(Summary(method, rs, noSteal, noTyping > 0));
            }
        }
        finally { flashes.Dispose(); }
        return sb.ToString();
    }

    static void GiveBack(InputService input, string method, nint user)
    {
        switch (method)
        {
            case "plain":
                SetForegroundWindow(user);
                break;
            case "zero-move":
                input.ZeroMove(); // UCA's input is the last one now: the foreground right is UCA's
                SetForegroundWindow(user);
                break;
            case "masked-alt":
                input.KeyDownUp(0x12, down: true);
                try
                {
                    input.KeyDownUp(0xE8, down: true); input.KeyDownUp(0xE8, down: false);
                    SetForegroundWindow(user);
                    BringWindowToTop(user);
                    input.KeyDownUp(0xE8, down: true); input.KeyDownUp(0xE8, down: false);
                }
                finally { input.KeyDownUp(0x12, down: false); }
                break;
            default:
                uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out _), me = GetCurrentThreadId();
                if (AttachThreadInput(me, fg, true))
                    try { BringWindowToTop(user); SetForegroundWindow(user); }
                    finally { AttachThreadInput(me, fg, false); }
                break;
        }
    }

    /// <summary>Waits (up to <paramref name="maxWaitMs"/>) until someone other than UCA gave input within the last <paramref name="withinMs"/>.</summary>
    static bool UserTypedWithin(int withinMs, long maxWaitMs)
    {
        for (long until = Environment.TickCount64 + maxWaitMs; Environment.TickCount64 < until; Thread.Sleep(20))
        {
            long sys = WindowService.LastInputTick(), now = Environment.TickCount64;
            if (now - sys <= withinMs && sys > InputService.LastOwnInputTick + 100) return true;
        }
        return false;
    }

    static bool WaitFor(nint h, int ms)
    {
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < ms; Thread.Sleep(2))
            if (WindowService.Foreground() == h) return true;
        return WindowService.Foreground() == h;
    }

    static bool InMenuMode(nint h)
    {
        var info = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
        return GetGUIThreadInfo(GetWindowThreadProcessId(h, out _), ref info) && (info.flags & GUI_INMENUMODE) != 0;
    }

    static string Summary(string method, List<Trial> rs, int noSteal, bool typingStopped)
    {
        if (rs.Count == 0) return $"{method}: no trials ({(typingStopped ? "nobody typed" : $"the target never took the focus, {noSteal} tries")})\n";
        var ok = rs.Where(r => r.Ok).Select(r => r.Ms).Order().ToList();
        long p50 = ok.Count > 0 ? ok[ok.Count / 2] : -1, p95 = ok.Count > 0 ? ok[Math.Min(ok.Count - 1, (int)(ok.Count * 0.95))] : -1;
        int flash = rs.Sum(r => r.Flashes), menu = rs.Count(r => r.MenuMode), alt = rs.Count(r => r.AltDown);
        bool go = rs.Count >= 100 && ok.Count * 100 >= 95 * rs.Count && p95 <= 50 && flash == 0 && menu == 0;
        return $"{method}: {ok.Count}/{rs.Count} back (p50 {p50} ms, p95 {p95} ms), flashes {flash}, menu mode {menu}, Alt left down {alt}" +
               (noSteal > 0 ? $", {noSteal} tries without a steal" : "") + (typingStopped ? ", the typing stopped" : "") +
               (rs.Count >= 100 ? (go ? " -> GO" : " -> NO-GO") : " (fewer than 100 trials: no verdict)") + "\n";
    }

    /// <summary>Taskbar flashes of any window (HSHELL_FLASH), on a hidden window of a thread of its own.</summary>
    sealed class FlashCounter : IDisposable
    {
        int _count;
        Form? _form;
        readonly Thread _thread;
        readonly ManualResetEventSlim _ready = new();
        public int Count => Volatile.Read(ref _count);

        public FlashCounter()
        {
            _thread = new Thread(() =>
            {
                _form = new ShellForm(() => Interlocked.Increment(ref _count)) { ShowInTaskbar = false, Opacity = 0, FormBorderStyle = FormBorderStyle.FixedToolWindow };
                var h = _form.Handle;
                RegisterShellHookWindow(h);
                _ready.Set();
                Application.Run();
            }) { IsBackground = true, Name = "s18-shellhook" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(5000);
        }

        public void Dispose()
        {
            try { _form?.BeginInvoke(() => { _form.Dispose(); Application.ExitThread(); }); } catch (InvalidOperationException) { }
            _thread.Join(2000);
        }

        sealed class ShellForm(Action onFlash) : Form
        {
            readonly int _shellMsg = (int)RegisterWindowMessageW("SHELLHOOK");
            protected override bool ShowWithoutActivation => true;
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == _shellMsg && (int)m.WParam == HSHELL_FLASH) onFlash();
                base.WndProc(ref m);
            }
        }
    }
}
