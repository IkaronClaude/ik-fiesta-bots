using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Fiesta.Bot.Brain;

/// <summary>The CPU time the calling thread has run, in <see cref="Stopwatch"/> ticks: what a Lua call costs, without the
/// time the thread stood descheduled (a busy host hands the thread back a scheduler quantum later, ~15.6 ms on Windows) or
/// suspended by a GC. Falls back to the wall clock where neither source is available.</summary>
public static partial class ThreadCpu
{
    private enum Source { Wall, Cycles, Clock }
    private static readonly Source Src;
    // Windows: thread cycles (counted at the constant reference rate) per stopwatch tick
    private static readonly double CyclesPerTick = 1;

    static ThreadCpu()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // the cycle rate against the stopwatch, over a short spin (the best of three: a spin cut by the scheduler
                // reads fewer cycles, never more)
                var best = 0.0;
                for (var i = 0; i < 3; i++)
                {
                    QueryThreadCycleTime(GetCurrentThread(), out var c0);
                    var t0 = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetTimestamp() - t0 < Stopwatch.Frequency / 500) { }
                    QueryThreadCycleTime(GetCurrentThread(), out var c1);
                    var t1 = Stopwatch.GetTimestamp();
                    best = Math.Max(best, (c1 - c0) / (double)(t1 - t0));
                }
                if (best > 0) { CyclesPerTick = best; Src = Source.Cycles; }
            }
            else if (OperatingSystem.IsLinux() && clock_gettime(ClockThreadCpu, out _) == 0) Src = Source.Clock;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { Src = Source.Wall; }
    }

    /// <summary>The calling thread's CPU time so far (stopwatch ticks; the wall clock when no thread clock exists).</summary>
    public static long Now()
    {
        switch (Src)
        {
            case Source.Cycles:
                QueryThreadCycleTime(GetCurrentThread(), out var c);
                return (long)(c / CyclesPerTick);
            case Source.Clock:
                clock_gettime(ClockThreadCpu, out var ts);
                return (long)((ts.Sec * 1_000_000_000.0 + ts.Nsec) * Stopwatch.Frequency / 1e9);
            default:
                return Stopwatch.GetTimestamp();
        }
    }

    private const int ClockThreadCpu = 3;   // CLOCK_THREAD_CPUTIME_ID
    [StructLayout(LayoutKind.Sequential)] private struct TimeSpec { public long Sec; public long Nsec; }

    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
    [LibraryImport("kernel32.dll")] private static partial IntPtr GetCurrentThread();
    [LibraryImport("libc", EntryPoint = "clock_gettime")] private static partial int clock_gettime(int clock, out TimeSpec ts);
}
