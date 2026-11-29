using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A mob chasing us that heads away from us and back toward home has given up: how far it chased is learned.</summary>
public class LeashLearnerTests
{
    private static TestBot Near(int h, uint x, uint y)
    {
        var t = new TestBot(new BurstData());
        t.Ctx.Learners.Add(new LeashLearner());
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: x, y: y);
        t.Tick();
        return t;
    }

    [Fact]
    public void A_chaser_that_turns_home_teaches_its_chase_distance()
    {
        using var t = Near(3000, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3000));
        // it runs at us from its spot (5400,5000) ...
        t.Ev(InboundKind.EntityMoved, h: 3000, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.ChaseDistance).Samples);
        // ... and, a quarter of the way short of us, turns and runs back home - away from us
        double tx = px + (5400 - px) * 0.25, ty = py + (5000 - py) * 0.25;
        t.Ev(InboundKind.EntityMoved, h: 3000, h2: 1, a: (uint)tx, b: (uint)ty, x: 5400, y: 5000, c: 138);
        t.Tick();
        var e = t.Ctx.Knowledge.Mob(mob, MobFact.ChaseDistance);
        Assert.Equal(1, e.Samples);
        Assert.Equal(Math.Sqrt((5400 - (uint)tx) * (5400 - (uint)tx) + (5000 - (uint)ty) * (5000 - (uint)ty)), e.Value, 1);
    }

    [Fact]
    public void A_chaser_still_coming_teaches_nothing()
    {
        using var t = Near(3001, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3001));
        t.Ev(InboundKind.EntityMoved, h: 3001, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        t.Ev(InboundKind.EntityMoved, h: 3001, h2: 1, a: (uint)(px + 6), b: (uint)(py - 4), x: (uint)(px + 2), y: (uint)py, c: 138);
        t.Tick();
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.ChaseDistance).Samples);
    }
}
