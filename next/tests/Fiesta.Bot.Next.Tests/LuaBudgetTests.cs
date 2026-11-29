using Fiesta.Bot.Brain;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A Lua call over its budget says where it stood, how long it ran and how much Lua it ran: the upkeep layer was
/// halted for 'E_BUDGET: over 2 ms' three times with nothing to say which condition was slow (NextA 17:40).</summary>
public class LuaBudgetTests
{
    [Fact]
    public void An_overrun_names_the_function_and_line_it_stood_on()
    {
        using var e = new NativeLuaEngine();
        e.SetSources(new Dictionary<string, string>
        {
            ["user/t/spin"] = "local M = {}\nfunction M.forever()\n  local n = 0\n  while true do n = n + 1 end\nend\nreturn M\n",
        });
        var (_, err) = e.LoadModule("user/t/spin");
        Assert.Null(err);
        var (fn, rerr) = e.Resolve("spin.forever");
        Assert.Null(rerr);
        var r = e.Call(fn, 1);
        Assert.Equal(LuaCallStatus.Budget, r.Status);
        Assert.Contains("E_BUDGET: over 1 ms", r.Error);
        Assert.Contains("instructions", r.Error);
        Assert.Contains("spin:4", r.Error.Replace("user/t/", ""));
        // the engine still runs calls after an overrun
        var (ok, _) = e.Resolve("1 + 1");
        Assert.Equal(LuaCallStatus.Ok, e.Call(ok, 50).Status);
    }
}

/// <summary>The budget clock counts the time the thread ran, not the time it stood descheduled: 2 ms conditions read
/// 15 ms over ~1000 instructions (one scheduler quantum) and halted the upkeep layers of both bots (18:40, 19:06).</summary>
public class ThreadCpuTests
{
    [Fact]
    public void A_sleep_is_not_cpu_time_and_a_spin_is()
    {
        var f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        var c0 = ThreadCpu.Now();
        Thread.Sleep(60);
        var slept = (ThreadCpu.Now() - c0) / f;
        Assert.True(slept < 20, $"a 60 ms sleep read {slept} ms of cpu");
        c0 = ThreadCpu.Now();
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        while ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) / f < 30) { }
        var spun = (ThreadCpu.Now() - c0) / f;
        Assert.True(spun > 15 && spun < 45, $"a 30 ms spin read {spun} ms of cpu");
    }
}
