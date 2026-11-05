using System.Diagnostics;
using System.Diagnostics.Tracing;
using Uca.Core;
using Uca.Windows;

namespace Uca.Host;

/// <summary>
/// The resource sampler: UCA's own cost every 5 minutes (journal kind "res"), split by whether the user was working
/// while UCA sat idle, and what UCA's first read cost each app (kind "app_probe"). Numbers and process names only.
/// Its own time is measured and journaled with it (sampler_us / sampler_pct; the budget is 0.05% of a core).
/// </summary>
public sealed partial class Agent
{
    int _callsInFlight;
    long _lastCallEnd = long.MinValue;
    ResourceSampler? _sampler;
    System.Threading.Timer? _sampleTimer;
    GcPauseListener? _gcListener;
    readonly CancellationTokenSource _samplerStop = new();
    readonly AppProbes _probes = new();
    long _selfTicks; // Stopwatch ticks of sampler work not yet reported
    int _sampling;

    /// <summary>A tool call started / ended: minutes with a call are "busy", not the user's.</summary>
    public void CallStarted() => Interlocked.Increment(ref _callsInFlight);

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
        _gcListener = new GcPauseListener(_sampler.Gc, t => Interlocked.Add(ref _selfTicks, t));
        Uia.Touching = ProbeFirstContact;
        _sampleTimer = new System.Threading.Timer(_ => SampleTick(), null, ResourceSampler.MinuteMs, ResourceSampler.MinuteMs);
    }

    void StopSampler()
    {
        Uia.Touching = null;
        _samplerStop.Cancel();
        _sampleTimer?.Dispose();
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
            LastUserInputMs = Monitor.LastInputTick, LastCallEndMs = Volatile.Read(ref _lastCallEnd),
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
    /// Informational level only (no per-allocation events).
    /// </summary>
    sealed class GcPauseListener(GcPauseTracker gc, Action<long> self) : EventListener
    {
        const int SuspendEEBegin = 9, RestartEEEnd = 3;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            long t0 = Stopwatch.GetTimestamp();
            if (e.EventId == SuspendEEBegin) gc.Begin(e.TimeStamp.Ticks);
            else if (e.EventId == RestartEEEnd) gc.End(e.TimeStamp.Ticks);
            else return;
            self(Stopwatch.GetTimestamp() - t0);
        }
    }
}
