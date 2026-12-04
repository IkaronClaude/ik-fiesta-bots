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

    /// <summary>Outrunning is speed AND reach: a slower mob whose learned reach covers us still hits us as we ride past -
    /// L1Cleric rode past a D_GoblinMage (reach 552 u) at 246 u, 'it cannot catch us', and died to its hits (GblDn01 23:34).</summary>
    [Fact]
    public void A_slower_mob_whose_reach_covers_us_is_not_outrun()
    {
        using var t = Near(3020, 5246, 5000);
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.MountSpeed, h: 9000, a: 38, b: 355);
        t.Tick();
        var c = new Fiesta.Bot.Api.CombatModule(t.Ctx);
        Assert.True(c.Outruns(3020));                       // melee reach (none learned yet): 246 u off, it cannot reach us
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3020));
        t.Ctx.Knowledge.ObserveAtLeast(mob, Fiesta.Bot.Services.MobFact.Reach, 552); t.Tick();   // (facts are read once a tick)
        Assert.False(c.Outruns(3020));                      // a 552 u reach covers us
        // ... but we are still faster: a flight rides AWAY from it (L1Archer got off at a lv-70 RedStonie's contact, in
        // its reach so 'not outrun', and died on foot, EldPriDn01 01:49:46-51)
        Assert.True(c.Faster(3020));
        // ... and a trip rides past a melee one at contact (through its reach before its next attack), not a 552 u caster's
        Assert.False(c.RidesPast(3020));                    // 552 u reach: ~3.3 s to cross at 355 u/s
        var melee = Near(3021, 5040, 5000);
        melee.Ctx.World.Knowledge = melee.Ctx.Knowledge;
        melee.Ev(InboundKind.Mount, h: 9001, a: 1);
        melee.Ev(InboundKind.MountSpeed, h: 9001, a: 38, b: 355);
        melee.Tick();
        var mm = melee.Ctx.World.Entities.MobId(melee.Ctx.World.Entities.SlotOf(3021));
        melee.Ctx.Knowledge.ObserveAtLeast(mm, Fiesta.Bot.Services.MobFact.Reach, 60);
        for (var i = 0; i < 4; i++) melee.Ctx.Knowledge.Sample(mm, Fiesta.Bot.Services.MobFact.AttackInterval, 2500);
        melee.Tick();
        var cm = new Fiesta.Bot.Api.CombatModule(melee.Ctx);
        Assert.False(cm.Outruns(3021));                     // in its 60 u reach
        Assert.True(cm.RidesPast(3021));                    // crossed in ~0.4 s, it swings every 2.5 s
        // ... but not when its type has stunned us: one hit stops the ride (L1Joker, EldGbl01 09:49:08)
        melee.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [mm] = [1, 10000, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5000, 0, 0, 0, 0, 0, 0, 0, 0, 5000] }), 0, 0);
        Assert.False(new Fiesta.Bot.Api.CombatModule(melee.Ctx).RidesPast(3021));
        melee.Dispose();
    }

    /// <summary>A run leg aimed at us is aggro when it ends within the farthest reach its type has shown: its line passes
    /// through us and it stops short of us. A WereBear's leg ending 63 u off L1Mage on a line through it was missed (reach
    /// estimate 49 u, readings up to 70), and its first hit stunned the mage (EldGbl01 20:30:12-13). A leg that passes
    /// beside us is not.</summary>
    [Fact]
    public void A_run_aimed_through_us_is_aggro_within_the_farthest_reach_seen()
    {
        using var t = Near(3040, 5300, 5000);
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3040));
        foreach (var r in new[] { 10.0, 14, 20, 70 }) t.Ctx.Knowledge.Sample(mob, Fiesta.Bot.Services.MobFact.Reach, r);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityMoved, h: 3040, h2: 1, a: (uint)(px + 165), b: (uint)py, x: (uint)(px + 63), y: (uint)py, c: 110);
        t.Tick();
        Assert.True(OnUs(t, 3040));                         // 63 u off, on a line through us
        using var b = Near(3041, 5300, 5060);
        b.Ctx.World.Knowledge = b.Ctx.Knowledge;
        var mob2 = b.Ctx.World.Entities.MobId(b.Ctx.World.Entities.SlotOf(3041));
        foreach (var r in new[] { 10.0, 14, 20, 70 }) b.Ctx.Knowledge.Sample(mob2, Fiesta.Bot.Services.MobFact.Reach, r);
        var (qx, qy) = b.Ctx.World.Self.Pos;
        b.Ev(InboundKind.EntityMoved, h: 3041, h2: 1, a: (uint)(qx + 165), b: (uint)(qy + 60), x: (uint)(qx + 63), y: (uint)(qy + 60), c: 110);
        b.Tick();
        Assert.False(OnUs(b, 3041));                        // its line passes 60 u beside us
    }

    /// <summary>A chaser runs at where we run to, not where we stand: a run ending at our leg's end, 200 u ahead of us, is
    /// aggro while the leg is under way. Missed, three GiantElvenTrees chasing L1Archer's kite read 'off us', the kite ended on
    /// '0 on us' and they were on it 1.2 s later (EldSleep01 19:12:46-48).</summary>
    [Fact]
    public void A_run_at_the_end_of_our_leg_is_aggro()
    {
        using var t = Near(3050, 5300, 5300);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ctx.World.Self.RunningTo(px + 200, py, t.Ctx.Now + 2000);
        t.Ev(InboundKind.EntityMoved, h: 3050, h2: 1, a: 5300, b: 5300, x: (uint)(px + 205), y: (uint)(py + 20), c: 127);
        t.Tick();
        Assert.True(OnUs(t, 3050));                         // it runs to where we run to
        using var b = Near(3051, 5300, 5300);
        var (qx, qy) = b.Ctx.World.Self.Pos;
        b.Ev(InboundKind.EntityMoved, h: 3051, h2: 1, a: 5300, b: 5300, x: (uint)(qx + 205), y: (uint)(qy + 20), c: 127);
        b.Tick();
        Assert.False(OnUs(b, 3051));                        // standing: 200 u off us is not a run at us
    }

    /// <summary>A walk on foot through a mob's sight is seen by it (its full circle, any facing - on foot nothing is outrun);
    /// one that keeps well away is not. The ride's get-off in a work zone waits for a clear walk in (L1Archer walked from
    /// 743 u out into a Greenky pack, EldFor01 20:46:59).</summary>
    [Fact]
    public void A_walk_on_foot_through_a_mobs_sight_is_seen_by_it()
    {
        using var t = Near(3050, 5800, 5000);
        var (px, py) = t.Ctx.World.Self.Pos;
        Assert.Equal(3050, MobSight.FootWalkSeenBy(t.Ctx, px + 1200, py));   // straight through it
        Assert.Equal(-1, MobSight.FootWalkSeenBy(t.Ctx, px - 1000, py));    // away from it, far outside its sight
    }

    /// <summary>A chaser that runs off out of its sight of us has given up, whichever way its home lies: a D_BoneImp that left
    /// view and came back mid-chase (its 'first seen' on the chase) ran home and stayed 'on us', and L1Cleric walked 20 s
    /// after it into its pack (GblDn01 23:37:20).</summary>
    [Fact]
    public void A_chaser_running_off_out_of_sight_is_no_longer_on_us()
    {
        using var t = Near(3030, 5400, 5000);
        t.Ctx.Learners.Add(new LeashLearner());   // (the host registers it; the test bot does not)
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityMoved, h: 3030, h2: 1, a: 5400, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
        t.Tick();
        Assert.True(OnUs(t, 3030));
        // off to the far side of where it was first seen (not 'toward home' by that measure), ending far out of its sight
        t.Ev(InboundKind.EntityMoved, h: 3030, h2: 1, a: (long)(px + 6), b: (long)(py - 4), x: (uint)(px + 2500), y: (uint)py, c: 138);
        t.Tick();
        Assert.False(OnUs(t, 3030));
        // ... and the brain can read that it gave up on us: an undamaged target running home is dropped, not followed into
        // its pack (L1Cleric and a GoblinMage, EldGbl01 02:39:59-02:40:28)
        var ents = new Fiesta.Bot.Api.EntsModule(t.Ctx);
        Assert.True(ents.GaveUpMs(3030) >= 0);
    }

    /// <summary>How long a chaser needs to have us in its reach (a summon standing still is safe when every chaser needs longer
    /// than the cast): L1Archer fled 26 s on foot from three slower mobs and never mounted (EldPri01 03:19:49-03:20:16).</summary>
    [Fact]
    public void A_chasers_time_to_reach_us_is_its_gap_over_its_speed()
    {
        using var t = Near(3022, 5400, 5000);              // 400 u off
        var c = new Fiesta.Bot.Api.CombatModule(t.Ctx);
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3022));
        t.Ctx.Knowledge.ObserveAtLeast(mob, Fiesta.Bot.Services.MobFact.Reach, 60); t.Tick();
        var vm = t.Ctx.Data.Mob(mob)!.RunSpeed;
        Assert.Equal((400 - 60 - GameRules.PlayerBody) / vm, c.ReachesUsInS(3022), 2);
        using var u = Near(3023, 5030, 5000);             // in its reach already
        u.Ctx.Knowledge.ObserveAtLeast(mob, Fiesta.Bot.Services.MobFact.Reach, 60); u.Tick();
        Assert.Equal(0, new Fiesta.Bot.Api.CombatModule(u.Ctx).ReachesUsInS(3023));
    }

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

    /// <summary>A chase leg ends at the mob's reach from us, not on us: a WereBearFighter (reach 72 u learned) ran at L1Cleric
    /// in legs ending 72 u off for 1.2 s before one landed on it, and the bot got off its mount for another mob (EldGbl01
    /// 17:41:31.9). A run that ends there going away (home) is not a chase.</summary>
    [Fact]
    public void A_run_ending_at_its_reach_from_us_and_coming_closer_is_aggro()
    {
        using var t = Near(3010, 5400, 5000);
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;   // as the fleet wires it
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3010));
        t.Ctx.Knowledge.ObserveAtLeast(mob, Fiesta.Bot.Services.MobFact.Reach, 72);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityMoved, h: 3010, h2: 1, a: (long)(px + 400), b: (long)py, x: (uint)(px + 72), y: (uint)py, c: 138);
        t.Tick();
        Assert.True(OnUs(t, 3010));
    }

    [Fact]
    public void A_run_ending_at_its_reach_from_us_going_away_is_not_aggro()
    {
        using var t = Near(3011, 5400, 5000);
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;
        var mob = t.Ctx.World.Entities.MobId(t.Ctx.World.Entities.SlotOf(3011));
        t.Ctx.Knowledge.ObserveAtLeast(mob, Fiesta.Bot.Services.MobFact.Reach, 72);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityMoved, h: 3011, h2: 1, a: (long)(px + 20), b: (long)py, x: (uint)(px + 72), y: (uint)py, c: 138);
        t.Tick();
        Assert.False(OnUs(t, 3011));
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

    /// <summary>A mob that hit us and then runs home - a leg away from us, toward where it was first seen, ending out of its
    /// sight of us - gave up: it is no longer on us, though its last hit is seconds old. Kept 'on us' for the hit's 10 s,
    /// a Fox and a SubFox running 1,800 u home drew L1Mage after them into their pack on 'the fight with them is ours'
    /// (EldCem01 13:14:21-43).</summary>
    [Fact]
    public void A_mob_that_runs_home_after_hitting_us_is_no_longer_on_us()
    {
        using var t = Near(3002, 6500, 5000);
        t.Ctx.Learners.Add(new LeashLearner());   // (the host registers it; the test bot does not)
        var (px, py) = t.Ctx.World.Self.Pos;
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityMoved, h: 3002, h2: 1, a: 6500, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);   // it runs at us
        t.Ev(InboundKind.Damage, h: 3002, h2: me, a: 5, b: 1);                                                        // and hits
        t.Tick();
        Assert.True(OnUs(t, 3002));
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.EntityMoved, h: 3002, h2: 1, a: (long)(px + 200), b: (long)py, x: 6500, y: 5000, c: 138);   // home, 1,500 u
        t.Tick();
        Assert.False(OnUs(t, 3002), "a mob running home is still counted on us");
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.EntityMoved, h: 3002, h2: 1, a: 6000, b: 5000, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);   // and back at us
        t.Tick();
        Assert.True(OnUs(t, 3002), "a mob that comes back is not on us again");
    }
}
