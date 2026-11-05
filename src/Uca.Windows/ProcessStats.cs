using System.Runtime.InteropServices;
using System.Security.Principal;
using Uca.Core;
using static Uca.Windows.Native;

namespace Uca.Windows;

/// <summary>CPU time and private bytes of UCA itself and of the user's own apps (PROCESS_QUERY_LIMITED_INFORMATION only).</summary>
public static class ProcessStats
{
    static readonly SecurityIdentifier? Me = WindowsIdentity.GetCurrent().User;

    /// <summary>UCA's own CPU time (user + kernel) and private bytes; -1 for an unreadable value.</summary>
    public static (long CpuMs, long PrivateBytes) Self()
    {
        var h = GetCurrentProcess(); // pseudo handle: nothing to close
        long cpu = GetProcessTimes(h, out _, out _, out long k, out long u) ? (k + u) / 10_000 : -1;
        return (cpu, PrivateBytes(h));
    }

    /// <summary>
    /// A query handle to a process of the same user, or 0 (another user's, or a token UCA may not read, e.g. elevated).
    /// The caller closes it with <see cref="Close"/>; holding it keeps the process's numbers readable after it exits.
    /// </summary>
    public static nint OpenSameUser(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == 0) return 0;
        if (Me is not null && UserOf(h) == Me) return h;
        CloseHandle(h);
        return 0;
    }

    public static void Close(nint h) { if (h != 0) CloseHandle(h); }

    /// <summary>The process's numbers now; null once it has exited.</summary>
    public static ProcSample? Sample(nint h)
    {
        if (!GetProcessTimes(h, out long created, out long exited, out long k, out long u) || exited != 0) return null;
        long ageMs = (DateTime.UtcNow.ToFileTimeUtc() - created) / 10_000;
        return new ProcSample(Environment.TickCount64, (k + u) / 10_000, PrivateBytes(h), ageMs);
    }

    static long PrivateBytes(nint h) =>
        K32GetProcessMemoryInfo(h, out var c, Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX>()) ? (long)c.PrivateUsage : -1;

    static SecurityIdentifier? UserOf(nint process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var tok)) return null;
        var buf = Marshal.AllocHGlobal(256);
        try
        {
            // TOKEN_USER starts with the SID pointer, which points into the same buffer.
            return GetTokenInformation(tok, TokenUser, buf, 256, out _) ? new SecurityIdentifier(Marshal.ReadIntPtr(buf)) : null;
        }
        catch (ArgumentException) { return null; }
        finally
        {
            Marshal.FreeHGlobal(buf);
            CloseHandle(tok);
        }
    }
}
