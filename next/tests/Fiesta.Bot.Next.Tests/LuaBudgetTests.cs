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
        Assert.Contains("slowest api", r.Error);   // the API call that cost most is named (none here: "-")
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

/// <summary>Lua's collector runs inside whichever call allocates next: on a big heap its steps (and the atomic phase of
/// each cycle) landed in 2 ms conditions that allocate a few bytes - 2.2-18 ms of CPU over ~1000 instructions at
/// random lines (stones.planned, ride.hasMount, services.onThisMap) halted NextA's upkeep layer again (19:44).</summary>
public class LuaGcBudgetTests
{
    [Fact]
    public void A_small_call_on_a_big_heap_does_not_pay_for_the_collector()
    {
        using var e = new NativeLuaEngine();
        e.SetSources(new Dictionary<string, string>
        {
            ["user/t/heap"] = @"local M = {}
M.keep = {}
function M.grow()
  for i = 1, 20000 do M.keep[#M.keep + 1] = { i, tostring(i), { i } } end
end
function M.small()
  local t = {}
  for i = 1, 40 do t[i] = { i } end
  return #t
end
return M
",
        });
        Assert.Null(e.LoadModule("user/t/heap").Error);
        var (grow, _) = e.Resolve("heap.grow");
        var (small, _) = e.Resolve("heap.small");
        for (var i = 0; i < 15; i++) Assert.Equal(LuaCallStatus.Ok, e.Call(grow, 5000).Status);   // a heap of ~300k objects
        for (var i = 0; i < 50; i++) e.Call(small, 50);                                             // warm
        var over = 0; string? first = null;
        for (var i = 0; i < 20000; i++)
        {
            var r = e.Call(small, 2);
            if (r.Status != LuaCallStatus.Ok) { over++; first ??= r.Error; }
            if (i % 50 == 0) e.CollectStep(1);   // the runtime's step between ticks
        }
        Assert.True(over == 0, $"{over} of 20000 small calls over 2 ms: {first}");
        Assert.True(e.HeapBytes < 200L << 20, $"heap {e.HeapBytes >> 20} MB: the steps keep up");
    }
}

/// <summary>"Is the healer on this map?" is a lookup, not a route search: stones.need asked serviceSpot and paid its
/// route pricing (8.8 ms) inside a 2 ms condition each time its 10 s answer ran out (NextM 20:33).</summary>
public class ServiceOnThisMapTests
{
    [Fact]
    public void A_service_npc_on_our_map_is_found_without_a_route_and_one_elsewhere_is_not()
    {
        using var t = new TestBot();
        t.Tick(5);
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        var here = t.Ctx.World.Map.MapId;
        Assert.False(atlas.ServiceOnThisMap(4));
        t.Ctx.Knowledge.LearnNpcRole(77, 4, here + 1, 100, 100);
        Assert.False(atlas.ServiceOnThisMap(4));
        t.Ctx.Knowledge.LearnNpcRole(78, 4 | 8, here, 100, 100);
        Assert.True(atlas.ServiceOnThisMap(4));
        Assert.False(atlas.ServiceOnThisMap(16));
    }
}

/// <summary>The mount catalogue is rebuilt only when the shop knowledge changed (it was rebuilt on each call: 1.4-6.3 ms,
/// three calls per buy check, NextA 20:37-21:23): the version must move on every change and only then.</summary>
public class ShopVersionTests
{
    [Fact]
    public void The_shop_version_moves_on_each_change_and_not_on_a_repeat()
    {
        using var t = new TestBot();
        var ks = Assert.IsType<Fiesta.Bot.Services.KnowledgeStore>(t.Ctx.Knowledge);
        var v0 = ks.ShopVersion;
        ks.ShopOpened(5, "TestMap", 1, 1);
        var v1 = ks.ShopVersion; Assert.NotEqual(v0, v1);
        ks.ShopSells(5, 100);
        var v2 = ks.ShopVersion; Assert.NotEqual(v1, v2);
        ks.ShopSells(5, 100);
        Assert.Equal(v2, ks.ShopVersion);                  // the same item again: nothing changed
        ks.ShopCoinPriced(5, 100);
        Assert.NotEqual(v2, ks.ShopVersion);
    }
}

/// <summary>A type with fewer sightings than a spread needs is judged by the fence of all mobs' sightings: one IceViVi
/// reading of 1140 u (its other 230 u, all mobs ~270 u) made every IceViVi in view join every fight (NextM, 14 deaths
/// 21:32-22:21). Four readings of its own decide for itself.</summary>
public class PooledSightFenceTests
{
    [Fact]
    public void A_lone_far_sighting_is_fenced_by_the_pool_and_four_of_its_own_stand()
    {
        var ks = new Fiesta.Bot.Services.KnowledgeStore();
        const int pool = Fiesta.Bot.Services.KnowledgeStore.PooledMob;
        var f = Fiesta.Bot.Services.MobFact.DetectRadius;
        foreach (var r in new[] { 180.0, 190, 200, 250, 260, 270, 280, 300 }) ks.ObserveAtLeast(pool, f, r);
        ks.ObserveAtLeast(321, f, 1140); ks.ObserveAtLeast(321, f, 230);
        Assert.Equal(230, ks.Mob(321, f).Low);
        ks.ObserveAtLeast(500, f, 1140);
        Assert.Equal(300, ks.Mob(500, f).Low);                 // nothing inside the fence: the pool's bound
        foreach (var r in new[] { 890.0, 910, 1140, 1145 }) ks.ObserveAtLeast(318, f, r);
        Assert.Equal(1145, ks.Mob(318, f).Low);                // its own four readings agree: it sees far
        ks.ObserveAtLeast(321, f, 222); ks.ObserveAtLeast(321, f, 210);
        Assert.Equal(230, ks.Mob(321, f).Low);                 // four of its own: the far one is still an outlier
    }
}

/// <summary>A monotonic stamp's wall time comes from the wall clock now, not a start anchor: the monotonic clock stood
/// still while the machine slept 23:36-08:22 and every log line read 8.75 h early afterwards (2026-11-30).</summary>
public class ClockWallTimeTests
{
    [Fact]
    public void A_stamp_maps_to_the_wall_time_now_less_its_age_after_a_sleep()
    {
        var started = new DateTime(2026, 11, 29, 23, 0, 0, DateTimeKind.Utc);
        // 36 min of monotonic time, then a sleep of 8 h 46 min the monotonic clock did not count, then 1 min more
        long beforeSleep = 36 * 60_000, now = beforeSleep + 60_000;
        var wallNow = started.AddMilliseconds(beforeSleep).AddMinutes(8 * 60 + 46).AddMinutes(1);
        Assert.Equal(wallNow, Fiesta.Bot.Services.SystemClock.ToUtc(now, now, wallNow));
        Assert.Equal(wallNow.AddSeconds(-30), Fiesta.Bot.Services.SystemClock.ToUtc(now - 30_000, now, wallNow));
        var live = Fiesta.Bot.Services.SystemClock.Instance.NowMs;
        Assert.True(Math.Abs((Fiesta.Bot.Services.SystemClock.ToUtc(live) - DateTime.UtcNow).TotalSeconds) < 1);
    }
}

/// <summary>Every money change gets its cause from the event that lands beside it (operator: an exact cen mapping of what
/// was spent on what, from level 1).</summary>
public class MoneyLedgerTests
{
    private static Fiesta.Bot.Agent.MoneyEntry One(Fiesta.Bot.Agent.MoneyLedger l) { Assert.True(l.Out.TryDequeue(out var e)); return e; }

    [Fact]
    public void A_change_takes_the_cause_before_or_after_it_and_a_quest_beats_its_hand_in_items()
    {
        var l = new Fiesta.Bot.Agent.MoneyLedger();
        // stones: the reserve update first, then the balance
        l.Cause(1000, Fiesta.Bot.Agent.MoneyCause.StoneHp, -1, 9, -1);
        l.Changed(1005, 0, -315, 0, 29, 10);
        var e = One(l); Assert.Equal(Fiesta.Bot.Agent.MoneyCause.StoneHp, e.Cause); Assert.Equal(9, e.Count); Assert.Equal(-315, e.Delta);
        // a buy: the balance first, the bag cell after
        l.Changed(2000, 0, -200, 100, 29, 10);
        Assert.True(l.Out.IsEmpty);
        l.Cause(2010, Fiesta.Bot.Agent.MoneyCause.Buy, 1234, 1, -1);
        e = One(l); Assert.Equal(Fiesta.Bot.Agent.MoneyCause.Buy, e.Cause); Assert.Equal(1234, e.Id);
        // a hand-in: the quest items leave the bag (sell-shaped) and the quest is done; the reward is the quest's
        l.Cause(3000, Fiesta.Bot.Agent.MoneyCause.Quest, 52, 1, +1);
        l.Cause(3001, Fiesta.Bot.Agent.MoneyCause.Sell, 777, 8, +1);
        l.Changed(3002, 0, 500, 600, 29, 10);
        e = One(l); Assert.Equal(Fiesta.Bot.Agent.MoneyCause.Quest, e.Cause); Assert.Equal(52, e.Id);
        // a spend never takes an income's cause, and an unmatched change is written as Other once the window runs out
        l.Cause(4000, Fiesta.Bot.Agent.MoneyCause.Loot, 5, 1, +1);
        l.Changed(4001, 0, -50, 550, 29, 10);
        Assert.True(l.Out.IsEmpty);
        l.Advance(4001 + Fiesta.Bot.Agent.MoneyLedger.WindowMs + 1);
        e = One(l); Assert.Equal(Fiesta.Bot.Agent.MoneyCause.Other, e.Cause); Assert.Equal(-50, e.Delta);
    }
}
