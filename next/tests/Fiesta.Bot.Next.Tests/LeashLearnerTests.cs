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
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.ChaseRange).Samples);
        // ... and, out of its sight of us (we outran it), turns and runs back home - away from us
        double tx = px + (5400 - px) * 0.9, ty = py + (5000 - py) * 0.9;
        t.Ev(InboundKind.EntityMoved, h: 3000, h2: 1, a: (uint)tx, b: (uint)ty, x: 5400, y: 5000, c: 138);
        t.Tick();
        var e = t.Ctx.Knowledge.Mob(mob, MobFact.ChaseRange);
        Assert.Equal(1, e.Samples);
        Assert.Equal(Math.Sqrt((5400 - (uint)tx) * (5400 - (uint)tx) + (5000 - (uint)ty) * (5000 - (uint)ty)), e.Value, 1);
    }

    /// <summary>A hit moves the spot a chase range counts from: a KingCall ridden 818 u for a pull-out turned home after
    /// 673 u while the figure taken from chase starts read 2051 u (L1Joker, EldPri01 11:37:22).</summary>
    [Fact]
    public void A_chaser_hit_on_the_way_counts_its_range_from_the_hit_and_its_run_home_ends_at_its_home()
    {
        using var t = Near(3004, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        var en = t.Ctx.World.Entities; var sl = en.SlotOf(3004);
        var mob = en.MobId(sl);
        t.Ev(InboundKind.EntityMoved, h: 3004, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        // (standing beside us)
        t.Ev(InboundKind.EntityMoved, h: 3004, h2: 1, a: (uint)(px + 6), b: (uint)(py - 4), x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        // we hit it where it stands beside us
        t.Ev(InboundKind.Damage, h: t.Ctx.World.Self.Handle, h2: 3004, a: 50, b: 400);
        t.Tick();
        var (hx, hy) = en.ChaseAnchor(sl);
        Assert.True(Math.Abs(hx - (px + 6)) < 2 && Math.Abs(hy - (py - 4)) < 2, $"the anchor moved to the hit: ({hx:0},{hy:0})");
        // ... it turns home half-way back, out of its sight of us
        double tx = px + (5400 - px) * 0.5, ty = py + (5000 - py) * 0.5;
        t.Ev(InboundKind.EntityMoved, h: 3004, h2: 1, a: (uint)tx, b: (uint)ty, x: 5400, y: 5000, c: 138);
        t.Tick();
        var e = t.Ctx.Knowledge.Mob(mob, MobFact.ChaseRange);
        Assert.Equal(1, e.Samples);
        Assert.Equal(Math.Sqrt((hx - (uint)tx) * (hx - (uint)tx) + (hy - (uint)ty) * (hy - (uint)ty)), e.Value, 1);
        Assert.Equal((5400.0, 5000.0), en.ChaseAnchor(sl));
    }

    [Fact]
    public void A_chaser_stepping_about_beside_us_teaches_nothing()
    {
        using var t = Near(3002, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3002));
        t.Ev(InboundKind.EntityMoved, h: 3002, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        // a short leg away from us and toward home while still beside us: not a give-up
        double tx = px + (5400 - px) * 0.1, ty = py + (5000 - py) * 0.1;
        t.Ev(InboundKind.EntityMoved, h: 3002, h2: 1, a: (uint)(px + 6), b: (uint)(py - 4), x: (uint)tx, y: (uint)ty, c: 138);
        t.Tick();
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.ChaseRange).Samples);
    }

    [Fact]
    public void The_escape_spot_lies_past_the_chasers_leash_and_away_from_it()
    {
        using var t = Near(3003, 5400, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3003));
        t.Ctx.Knowledge.ObserveAtLeast(mob, MobFact.ChaseRange, 1200);
        // it runs at us from its spot: its chase began there
        t.Ev(InboundKind.EntityMoved, h: 3003, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        var (x, y) = new Fiesta.Bot.Api.ThreatModule(t.Ctx).SafeSpot(900);
        Assert.True(x >= 0, "a spot");
        Assert.True(Math.Sqrt((x - 5400) * (x - 5400) + (y - 5000) * (y - 5000)) > 1200, $"past the leash: ({x:0},{y:0})");
        var (mx, my) = t.Ctx.World.Entities.Pos(t.Ctx.World.Entities.SlotOf(3003), t.Ctx.Now);
        Assert.True(Math.Sqrt((x - mx) * (x - mx) + (y - my) * (y - my)) > Math.Sqrt((px - mx) * (px - mx) + (py - my) * (py - my)), "away from it");
    }

    [Fact]
    public void A_rest_spot_keeps_the_tents_distance_from_a_gate()
    {
        using var t = new TestBot(new BurstData());
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        // a gate beside us (the game refuses a tent near one): L1Sentinel3's rest spot lay inside that radius, the walk
        // clear of the gate took it off the spot into a spawn's sight (Urg 22:48)
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: (uint)(px + 100), y: (uint)py, text: "Gate");
        t.Tick();
        var (x, y, _) = new Fiesta.Bot.Api.ThreatModule(t.Ctx).RestSpot(900, 500);
        Assert.True(x >= 0, "a spot");
        Assert.True(Math.Sqrt((x - px - 100) * (x - px - 100) + (y - py) * (y - py)) > 500, $"clear of the gate: ({x:0},{y:0})");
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
        Assert.Equal(0, t.Ctx.Knowledge.Mob(mob, MobFact.ChaseRange).Samples);
    }
}

/// <summary>A type not measured yet sees like a typical measured type - the median of their estimates weighted by their
/// readings - not like the farthest-seeing one (every Kebing 'joined' every pull at the pooled 362 u, L1Archer 22:39-47).</summary>
public class TypicalSightTests
{
    [Fact]
    public void An_unmeasured_type_sees_like_the_typical_measured_one()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ctx.Knowledge.ObserveAtLeast(5, MobFact.DetectRadius, 100);                                // one reading
        for (var i = 0; i < 6; i++) t.Ctx.Knowledge.ObserveAtLeast(6, MobFact.DetectRadius, 240);    // six
        for (var i = 0; i < 2; i++) t.Ctx.Knowledge.ObserveAtLeast(7, MobFact.DetectRadius, 300);    // two
        t.Ctx.Knowledge.ObserveAtLeast(MobSight.PooledMob, MobFact.DetectRadius, 300);
        Assert.Equal(240, MobSight.Detect(t.Ctx, 9), 0);    // weighted median, not the pooled 300 nor the plain median 240/100
        Assert.Equal(100, MobSight.Detect(t.Ctx, 5), 0);    // a measured type keeps its own
    }
}

/// <summary>The sight learner counts only a first sight: a run that began out of our view (the mob came in running) or
/// the chase of a mob that was on us before our death is no reading of how far it sees.</summary>
public class AggroLearnerTests
{
    private static TestBot Bot()
    {
        var t = new TestBot(new BurstData());
        t.Ctx.Learners.Add(new AggroLearner());
        t.Tick(2);
        return t;
    }

    private static void RunAtUs(TestBot t, int h, uint fromX, uint fromY)
    {
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityMoved, h: h, h2: 1, a: fromX, b: fromY, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
    }

    [Fact]
    public void A_mob_standing_in_view_that_runs_at_us_teaches_its_sight()
    {
        using var t = Bot();
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 280), y: (uint)py);
        t.Tick();
        t.Clock.NowMs += 5000; t.Tick();
        RunAtUs(t, 3000, (uint)(px + 280), (uint)py);
        var e = t.Ctx.Knowledge.Mob(1, MobFact.DetectRadius);
        Assert.Equal(1, e.Samples);
        Assert.Equal(280 / 1.4, e.Value, 0);
    }

    /// <summary>A caster's first contact is a stop within its attack reach of us, not a run in: GoblinMages noticed L1Joker
    /// from ~250 u while their sight read 45 u (EldGbl01 2026-12-04 05:08:54).</summary>
    [Fact]
    public void A_caster_that_stops_within_its_reach_of_us_teaches_its_sight_and_a_melee_mob_does_not()
    {
        using var t = Bot();
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;   // (the host hands the world its store; TestBot does not)
        t.Ctx.Knowledge.ObserveAtLeast(1, MobFact.Reach, 280);
        t.Ev(InboundKind.EntityAppeared, h: 3010, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 259), y: (uint)py);
        t.Ev(InboundKind.EntityAppeared, h: 3011, a: (long)EntityKind.Mob, b: 2, x: (uint)(px - 259), y: (uint)py);
        t.Tick();
        t.Clock.NowMs += 5000; t.Tick();
        // each steps 2 u toward us and stops there
        t.Ev(InboundKind.EntityMoved, h: 3010, h2: 1, a: (uint)(px + 259), b: (uint)py, x: (uint)(px + 257), y: (uint)py, c: 110);
        t.Tick();
        t.Ev(InboundKind.EntityMoved, h: 3011, h2: 1, a: (uint)(px - 259), b: (uint)py, x: (uint)(px - 257), y: (uint)py, c: 110);
        t.Tick();
        var e = t.Ctx.Knowledge.Mob(1, MobFact.DetectRadius);
        Assert.Equal(1, e.Samples);
        Assert.Equal(259 / 1.4, e.Value, 0);
        Assert.Equal(0, t.Ctx.Knowledge.Mob(2, MobFact.DetectRadius).Samples);
    }

    [Fact]
    public void A_mob_that_comes_into_view_running_teaches_nothing()
    {
        using var t = Bot();
        var (px, py) = t.Ctx.World.Self.Pos;
        // it appears at the edge of our view and its leg, begun out of view, ends on us
        t.Ev(InboundKind.EntityAppeared, h: 3001, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 1500), y: (uint)py);
        RunAtUs(t, 3001, (uint)(px + 1600), (uint)py);
        Assert.Equal(0, t.Ctx.Knowledge.Mob(1, MobFact.DetectRadius).Samples);
    }

    [Fact]
    public void The_mob_that_was_on_us_when_we_died_teaches_nothing_after_the_revive()
    {
        using var t = Bot();
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 3002, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 250), y: (uint)py);
        t.Tick();
        t.Clock.NowMs += 5000; t.Tick();
        RunAtUs(t, 3002, (uint)(px + 250), (uint)py);                 // a first sight: one reading
        Assert.Equal(1, t.Ctx.Knowledge.Mob(1, MobFact.DetectRadius).Samples);
        t.Ev(InboundKind.DeadMenu); t.Tick();
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 0, x: (uint)px, y: (uint)py); t.Tick();
        // it walks off (home, round its spot) and later, still wanting us, runs at us from far off
        t.Ev(InboundKind.EntityMoved, h: 3002, h2: 0, a: (uint)(px + 20), b: (uint)py, x: (uint)(px + 1400), y: (uint)py, c: 40);
        t.Clock.NowMs += 20000; t.Tick();
        RunAtUs(t, 3002, (uint)(px + 1400), (uint)py);
        Assert.Equal(1, t.Ctx.Knowledge.Mob(1, MobFact.DetectRadius).Samples);
    }

    [Fact]
    public void A_mob_that_left_view_while_on_us_teaches_nothing_when_it_comes_back()
    {
        using var t = Bot();
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 3003, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 250), y: (uint)py);
        t.Tick();
        t.Clock.NowMs += 5000; t.Tick();
        RunAtUs(t, 3003, (uint)(px + 250), (uint)py);
        t.Ev(InboundKind.EntityLeft, h: 3003); t.Tick();
        t.Clock.NowMs += 30000; t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 3003, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 1300), y: (uint)py);
        t.Tick();
        t.Clock.NowMs += 5000; t.Tick();
        RunAtUs(t, 3003, (uint)(px + 1300), (uint)py);
        Assert.Equal(1, t.Ctx.Knowledge.Mob(1, MobFact.DetectRadius).Samples);
    }
}
