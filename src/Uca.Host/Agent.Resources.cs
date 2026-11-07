using System.Diagnostics;
using System.Diagnostics.Tracing;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// The resource sampler: UCA's own cost every 5 minutes (journal kind "res"), split by whether the user was working
/// while UCA sat idle, and what UCA's first read cost each app (kind "app_probe"). Numbers and process names only.
/// Its own time is measured and journaled with it (sampler_us / sampler_pct; the budget is 0.05% of a core).
/// The same ticks journal hook latency (kind "hook_lat"): QPC histograms and slow samples matched to GC pauses.
/// </summary>
public sealed partial class Agent
{
    int _callsInFlight;
    long _lastCallEnd = long.MinValue;
    ResourceSampler? _sampler;
    HookLatencyLedger? _latency;
    System.Threading.Timer? _sampleTimer;
    GcPauseListener? _gcListener;
    readonly CancellationTokenSource _samplerStop = new();
    readonly AppProbes _probes = new();
    long _selfTicks; // Stopwatch ticks of sampler work not yet reported
    int _sampling;

    /// <summary>A tool call started / ended: minutes with a call are "busy", not the user's.</summary>
    public void CallStarted()
    {
        Interlocked.Increment(ref _callStarts); // P0.T3b: a call that overlapped another cannot claim its changes
        Interlocked.Increment(ref _callsInFlight);
    }

    long _callStarts;

    public void CallEnded()
    {
        Volatile.Write(ref _lastCallEnd, Environment.TickCount64);
        Interlocked.Decrement(ref _callsInFlight);
    }

    /// <summary>Starts the minute ticks, the GC pause listener and the first-contact probes (the daemon only).</summary>
    public void StartSampler()
    {
        if (_sampler is not null) return;
        _sampler = new ResourceSampler(ReadResources());
        // Fixture mode (end-to-end SendInput probes) only when the consented fixture run starts the daemon with it.
        bool fixture = Environment.GetEnvironmentVariable("UCA_HOOK_PROBE") == "1";
        var lat = Ui.Latency;
        _latency = new HookLatencyLedger(lat.Read(), lat.ToUs(Stopwatch.GetTimestamp()), fixture);
        // GC event timestamps are UTC built from QPC at the session's start: one calibration pair puts them on the QPC
        // timeline the hook samples use, and the receipt times correct what that pair gets wrong (GcPauseTracker.OffsetUs).
        long qpc0 = Stopwatch.GetTimestamp(), utc0 = DateTime.UtcNow.Ticks;
        _gcListener = new GcPauseListener(_sampler.Gc, t => Interlocked.Add(ref _selfTicks, t), lat.ToUs, lat.ToUs(qpc0) * 10, utc0);
        Ui.StartLatencyPings(fixture);
        if (fixture) Host.Log.Write("hook latency: fixture mode (end-to-end probes every 2 s)");
        Uia.Touching = ProbeFirstContact;
        _sampleTimer = new System.Threading.Timer(_ => SampleTick(), null, ResourceSampler.MinuteMs, ResourceSampler.MinuteMs);
        _hookTimer = new System.Threading.Timer(_ => HookTick(), null, 1000, 1000);
    }

    readonly HookWatch _hookWatch = new();
    (int X, int Y) _watchCursor;
    long _watchSys = long.MinValue;
    System.Threading.Timer? _hookTimer;

    /// <summary>
    /// 1 Hz: input the system took that the hooks did not see, sample after sample, means a hook is gone (stage 1 of
    /// P2.T4: journaled only, nothing refused or reinstalled yet).
    /// </summary>
    int _hookTicks;

    void HookTick()
    {
        try
        {
            // Every 30 s: idle windows give their UI Automation element handles back (P2.T15).
            if (++_hookTicks % 30 == 0) { Uia.ReleaseIdle(); CaptureService.ReleaseIdle(); } // and the OCR frame buffer (P1.T10)
            // Every 10 s: battery saver halves the poll budgets and turns automatic OCR off (P2.T16).
            if (_hookTicks % 10 == 1 && WindowService.BatterySaver() is var saver && saver != Uia.Budget.Saver)
            {
                Uia.Budget.Saver = saver;
                Host.Log.Write(saver ? "battery saver on: poll budgets halved, automatic OCR off" : "battery saver off");
            }
            var (mouse, keys) = Ui.HookCalls;
            bool blind = Ui.ForegroundElevated || !WindowService.OnInputDesktop();
            var cursor = WindowService.CursorPos();
            bool moved = cursor != _watchCursor;
            _watchCursor = cursor;
            long sys = WindowService.LastInputTick();
            bool keyDown = sys != _watchSys && InputService.AnyKeyDown(); // the key scan only when the system took input
            _watchSys = sys;
            var before = _hookWatch.Which;
            if (_hookWatch.Sample(sys, mouse, keys, blind, moved, keyDown) is { } change)
            {
                var which = _hookWatch.Which ?? before;
                Journal.Write(new() { ["kind"] = "hooks", ["state"] = change, ["which"] = which, ["mouse"] = mouse, ["kbd"] = keys });
                Host.Log.Write($"hooks {change}: input the system saw did not reach UCA's {which} hook" + (change == "recovered" ? " (it sees it again)" : ""));
            }
            // The user switched away from a window UCA had just given back (P0.T3b; `uca report --interference`).
            if (Ui.Focus.TakeFights() is var fights and > 0) Journal.Write(new() { ["kind"] = "focus_fight", ["n"] = fights });
        }
        catch (Exception ex) { Host.Log.Error(ex, "hook watch"); }
    }

    void StopSampler()
    {
        Uia.Touching = null;
        _samplerStop.Cancel();
        _sampleTimer?.Dispose();
        _hookTimer?.Dispose();
        _gcListener?.Dispose();
    }

    ResourceReading ReadResources()
    {
        var (cpu, priv) = ProcessStats.Self();
        var (mouse, kbd) = Ui.HookCalls;
        return new ResourceReading
        {
            Ms = Environment.TickCount64, CpuMs = cpu, PrivateBytes = priv, Gen2 = GC.CollectionCount(2),
            HookMouse = mouse, HookKeyboard = kbd, WinEvents = Ui.WinEventCalls(),
            LastUserInputMs = UserLastInputTick(), LastCallEndMs = Volatile.Read(ref _lastCallEnd),
            CallsInFlight = Volatile.Read(ref _callsInFlight),
        };
    }

    void SampleTick()
    {
        if (_sampler is null || Interlocked.Exchange(ref _sampling, 1) == 1) return;
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            // This tick's own time is reported with the next one (it includes the journal write).
            var e = _sampler.Tick(ReadResources(), Us(Interlocked.Exchange(ref _selfTicks, 0)));
            if (e is not null) Journal.Write(e);
            var lat = Ui.Latency;
            var (slow, lost) = lat.Slow.Drain();
            var le = _latency?.Tick(lat.Read(), slow, lost, _sampler.Gc.TakeSpans(), lat.ToUs(Stopwatch.GetTimestamp()), _sampler.Gc.OffsetUs);
            if (le is not null) Journal.Write(le);
        }
        catch (Exception ex) { Host.Log.Error(ex, "resource sampler"); }
        finally
        {
            Interlocked.Add(ref _selfTicks, Stopwatch.GetTimestamp() - t0);
            Volatile.Write(ref _sampling, 0);
        }
    }

    static long Us(long stopwatchTicks) => stopwatchTicks * 1_000_000 / Stopwatch.Frequency;

    /// <summary>
    /// Before UCA's first UI Automation read of a process: its CPU and private bytes now, and again a minute later. Runs on
    /// the reading call's thread, once per process; the handle stays open so a reused pid cannot answer for it.
    /// </summary>
    void ProbeFirstContact(nint hwnd, long pid)
    {
        if (pid == Environment.ProcessId || !_probes.FirstContact(pid)) return;
        long t0 = Stopwatch.GetTimestamp();
        nint h = 0;
        bool handedOver = false;
        try
        {
            h = ProcessStats.OpenSameUser((uint)pid);
            if (h == 0 || ProcessStats.Sample(h) is not { } before) return;
            var w = Windows.Describe(hwnd);
            string app = w?.App ?? Windows.ProcessInfo((uint)pid).Name;
            var cls = AppClasses.Classify(app, w?.ClassName);
            var handle = h;
            // Runs on cancellation too (daemon exit): the handle and the slot are always released.
            _ = Task.Delay(AppProbes.AfterMs, _samplerStop.Token).ContinueWith(t =>
            {
                long t1 = Stopwatch.GetTimestamp();
                try { if (!t.IsCanceled) Journal.Write(AppProbes.Entry(app, cls, before, ProcessStats.Sample(handle))); }
                catch (Exception ex) { Host.Log.Error(ex, "app probe"); }
                finally
                {
                    ProcessStats.Close(handle);
                    _probes.Done();
                    Interlocked.Add(ref _selfTicks, Stopwatch.GetTimestamp() - t1);
                }
            }, TaskScheduler.Default);
            handedOver = true;
        }
        catch (Exception ex) { Host.Log.Error(ex, "app probe"); } // a probe must never fail the read it precedes
        finally
        {
            if (!handedOver)
            {
                ProcessStats.Close(h);
                _probes.Done();
            }
            Interlocked.Add(ref _selfTicks, Stopwatch.GetTimestamp() - t0);
        }
    }

    /// <summary>
    /// GC pauses (GCSuspendEEBegin..GCRestartEEEnd) from the runtime's own events, in-process: the GC keyword at
    /// Informational level only (no per-allocation events). Timestamps go to the tracker on the QPC timeline, in 100 ns
    /// ticks: <paramref name="qpc0Ticks"/> and <paramref name="utc0Ticks"/> were read together; each event's receipt time
    /// goes along, so the tracker can correct the calibration.
    /// </summary>
    sealed class GcPauseListener(GcPauseTracker gc, Action<long> self, Func<long, long> toUs, long qpc0Ticks, long utc0Ticks) : EventListener
    {
        const int SuspendEEBegin = 9, RestartEEEnd = 3;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            long t0 = Stopwatch.GetTimestamp(), received = toUs(t0) * 10;
            if (e.EventId == SuspendEEBegin) gc.Begin(Qpc(e.TimeStamp), received);
            else if (e.EventId == RestartEEEnd) gc.End(Qpc(e.TimeStamp), received);
            else return;
            self(Stopwatch.GetTimestamp() - t0);
        }

        long Qpc(DateTime ts) => qpc0Ticks + ((ts.Kind == DateTimeKind.Local ? ts.ToUniversalTime() : ts).Ticks - utc0Ticks);
    }
}
