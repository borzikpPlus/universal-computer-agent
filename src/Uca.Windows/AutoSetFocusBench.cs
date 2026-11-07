using System.Runtime.InteropServices;
using System.Text;
using Interop.UIAutomationClient;

namespace Uca.Windows;

/// <summary>
/// `uca dev autosetfocus` (spike S22): do background pattern calls steal the foreground less with
/// IUIAutomation6.AutoSetFocus = FALSE, and does the setting belong to each UI Automation instance? A fixture window (Win32
/// controls) sits behind a "user" window; each trial puts the user window in front, makes one pattern call on the
/// fixture and checks 300 ms later who is in front (a steal) and whether the call did its job (a failure otherwise).
/// Phase 1: one instance, the default (TRUE). Phase 2: a second instance set to FALSE exists; calls through the first
/// one again, then through the second. Windows show: run it only while the user is away.
/// </summary>
public static class AutoSetFocusBench
{
    const int UIA_NamePropertyId = 30005, UIA_AutomationIdPropertyId = 30011, UIA_ValueValuePropertyId = 30045, UIA_ToggleToggleStatePropertyId = 30086;
    const int Pat_Invoke = 10000, Pat_Value = 10002, Pat_Toggle = 10015;
    static readonly string[] Actions = ["set_value", "invoke", "toggle"];

    public static string Run(WindowService windows, InputService input, nint target, nint front, int trials)
    {
        var sb = new StringBuilder();
        var a = new CUIAutomation8();
        sb.Append($"AutoSetFocus of a new instance: {Setting(a)}\n");
        var phase1 = Phase(windows, input, a, target, front, trials);
        sb.Append(Line("phase 1, one instance (default)", phase1));
        var b = new CUIAutomation8();
        if (b is IUIAutomation6 b6) b6.AutoSetFocus = 0;
        sb.Append($"second instance set to {Setting(b)}; the first still reads {Setting(a)}\n");
        var phase2a = Phase(windows, input, a, target, front, trials);
        sb.Append(Line("phase 2, the default instance", phase2a));
        var phase2b = Phase(windows, input, b, target, front, trials);
        sb.Append(Line("phase 2, the FALSE instance", phase2b));
        int stealsOn = phase1.Sum(r => r.Steals), stealsOff = phase2b.Sum(r => r.Steals), failsOff = phase2b.Sum(r => r.Fails);
        bool perInstance = phase2a.Sum(r => r.Steals) * 2 >= stealsOn && stealsOn > 0;
        sb.Append($"steals with the default {stealsOn}, with FALSE {stealsOff}; failures with FALSE {failsOff}" +
                  (stealsOn == 0 ? "; the default stole nothing here: no verdict on this fixture\n"
                   : $"; the setting is {(perInstance ? "per instance" : "shared (FALSE also changed the default instance)")}\n"));
        sb.Append("verdict: ").Append(stealsOn == 0 ? "no steals to cut on this fixture"
            : stealsOff * 2 <= stealsOn && failsOff == 0 ? "GO (>=50% fewer steals, no failures)" : "NO-GO").Append('\n');
        return sb.ToString();
    }

    static string Setting(IUIAutomation u) => u is IUIAutomation6 u6 ? (u6.AutoSetFocus != 0 ? "TRUE" : "FALSE") : "n/a (no IUIAutomation6)";

    readonly record struct Result(string Action, int Trials, int Steals, int Fails, int Skipped);

    static string Line(string what, List<Result> rs) =>
        $"{what}: " + string.Join("; ", rs.Select(r => $"{r.Action} steals {r.Steals}/{r.Trials}, fails {r.Fails}" + (r.Skipped > 0 ? $" (skipped {r.Skipped})" : ""))) + "\n";

    static List<Result> Phase(WindowService windows, InputService input, IUIAutomation u, nint target, nint front, int trials)
    {
        var list = new List<Result>();
        foreach (var action in Actions)
        {
            int steals = 0, fails = 0, skipped = 0, done = 0;
            for (int i = 0; i < trials; i++)
            {
                // The user's window in front first; a trial that cannot set that up says nothing.
                try { windows.Activate(front, input); } catch (Uca.Core.UcaException) { }
                Thread.Sleep(150);
                if (WindowService.Foreground() != front) { skipped++; continue; }
                done++;
                bool ok;
                try { ok = Call(u, target, action, i); }
                catch (COMException) { ok = false; }
                Thread.Sleep(300);
                if (WindowService.Foreground() == target) steals++;
                if (!ok) fails++;
            }
            list.Add(new Result(action, done, steals, fails, skipped));
        }
        return list;
    }

    /// <summary>One pattern call on the fixture, and whether it did its job (read back through the same instance).</summary>
    static bool Call(IUIAutomation u, nint target, string action, int i)
    {
        var root = u.ElementFromHandle(target);
        IUIAutomationElement Find(string name, int property = UIA_NamePropertyId) =>
            root.FindFirst(TreeScope.TreeScope_Descendants, u.CreatePropertyCondition(property, name))
            ?? throw new COMException($"{name} not found");
        switch (action)
        {
            case "set_value":
            {
                var text = Find("S22 text");
                string value = $"s22 {i} {Environment.TickCount64 % 1000}";
                ((IUIAutomationValuePattern)text.GetCurrentPattern(Pat_Value)).SetValue(value);
                return text.GetCurrentPropertyValue(UIA_ValueValuePropertyId) as string == value;
            }
            case "invoke":
            {
                var clicks = Find("S22clicks", UIA_AutomationIdPropertyId); // its name is its text: "clicks N"
                string before = clicks.CurrentName;
                ((IUIAutomationInvokePattern)Find("S22 button").GetCurrentPattern(Pat_Invoke)).Invoke();
                for (int k = 0; k < 10 && clicks.CurrentName == before; k++) Thread.Sleep(30);
                return clicks.CurrentName != before;
            }
            default:
            {
                var check = Find("S22 check");
                var before = check.GetCurrentPropertyValue(UIA_ToggleToggleStatePropertyId);
                ((IUIAutomationTogglePattern)check.GetCurrentPattern(Pat_Toggle)).Toggle();
                return !Equals(check.GetCurrentPropertyValue(UIA_ToggleToggleStatePropertyId), before);
            }
        }
    }
}
