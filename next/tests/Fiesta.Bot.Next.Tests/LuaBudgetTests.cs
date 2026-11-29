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
