using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A mob that has picked us runs at us (RUN legs ending on our position) before its first swing: that is aggro.</summary>
public class AggroChaseTests
{
    private static TestBot Near(int h, uint x, uint y)
    {
        var t = new TestBot(new BurstData());
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: x, y: y);
        t.Tick();
        return t;
    }

    private static bool OnUs(TestBot t, int h) => (t.Ctx.World.KindOf(t.Ctx.World.Entities.SlotOf(h), t.Ctx.Now) & EntityKind.Aggro) != 0;

    [Fact]
    public void A_run_ending_on_our_position_makes_the_mob_aggro_before_any_hit()
    {
        using var t = Near(3000, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        Assert.False(OnUs(t, 3000));
        t.Ev(InboundKind.EntityMoved, h: 3000, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        Assert.True(OnUs(t, 3000));
    }

    [Fact]
    public void A_run_somewhere_else_or_a_walk_to_us_is_not_aggro()
    {
        using var t = Near(3001, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityMoved, h: 3001, h2: 1, a: 5400, b: 5000, x: (uint)(px + 300), y: (uint)py, c: 138);   // a run home
        t.Ev(InboundKind.EntityMoved, h: 3001, h2: 0, a: 5400, b: 5000, x: (uint)px, y: (uint)py, c: 40);            // a wander walk
        t.Tick();
        Assert.False(OnUs(t, 3001));
    }

    [Fact]
    public void A_mob_that_died_is_no_longer_on_us_nor_the_nearest_attacker()
    {
        using var t = Near(3002, 5050, 5000);
        t.Ev(InboundKind.Damage, h: 3002, h2: t.Ctx.World.Self.Handle, a: 20, b: (long)t.Ctx.World.Self.Hp - 20);
        t.Tick();
        Assert.True(OnUs(t, 3002));
        t.Ev(InboundKind.EntityDied, h: 3002);
        t.Tick();
        Assert.False(OnUs(t, 3002));
        var (x, y) = t.Ctx.World.Self.Pos;
        Assert.True(t.Ctx.World.Grid.Nearest(x, y, 900, EntityKind.Mob | EntityKind.Aggro, t.Ctx.World, t.Ctx.Now) < 0);
    }
}
