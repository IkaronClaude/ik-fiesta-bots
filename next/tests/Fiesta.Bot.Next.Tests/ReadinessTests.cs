using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Api;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Character readiness measured against what client data says the character may wear and learn (runs when the
/// client data is on this machine).</summary>
public class ReadinessTests
{
    private static ClientData? Client()
    {
        foreach (var d in new[] { Environment.GetEnvironmentVariable("CLIENT_DATA_DIR"), "Z:/Client2026patched_10_6_6/ressystem" })
            if (d is not null && File.Exists(Path.Combine(d, "ItemInfo.shn"))) return new ClientData(d);
        return null;
    }

    [Fact]
    public void A_level_15_mage_in_the_novice_shirt_is_not_behind_on_its_shirt()
    {
        if (Client() is not { } c) return;
        using var t = new TestBot(c);
        t.Ctx.World.Self.Seed("m", 16, 16, 15);
        var items = new ItemsModule(t.Ctx);
        // no mage body armor exists between level 2 and level 20: the Novice Shirt is the best at 15 (NextM, 02:16)
        Assert.Equal(1503, items.BestWearable(7));
        // the level-8 Magic Hat / Pants / Boots and the level-15 Magic Staff are the best of their slots
        Assert.Equal(1505, items.BestWearable(1));
        Assert.Equal(1506, items.BestWearable(19));
        Assert.Equal(1504, items.BestWearable(21));
        Assert.Equal(1752, items.BestWearable(12));
        // at level 14 the staff is the level-8 Long Staff
        t.Ctx.World.Self.Seed("m", 16, 16, 14);
        Assert.Equal(1751, items.BestWearable(12));
    }

    /// <summary>Once any shop list is read, the best wearable is among what those shops sell: priced in the client data
    /// alone, drop-only jewelry read as 'a known upgrade' and hid the real gaps (L1Mage, 2026-12-04).</summary>
    [Fact]
    public void Once_a_shop_list_is_read_the_best_wearable_is_one_a_shop_sells()
    {
        if (Client() is not { } c) return;
        using var t = new TestBot(c);
        t.Ctx.World.Self.Seed("m", 16, 16, 15);
        var items = new ItemsModule(t.Ctx);
        Assert.Equal(1504, items.BestWearable(21));
        var ks = (KnowledgeStore)t.Ctx.Knowledge;
        ks.ShopOpened(9001, "Rou", 0, 0);
        ks.ShopSells(9001, 1505);
        Assert.Equal(1505, items.BestWearable(1));    // sold: still the best
        Assert.Equal(-1, items.BestWearable(21));     // no read shop sells boots: none known
    }

    [Fact]
    public void Skills_behind_counts_class_books_up_to_our_level_and_drops_as_we_learn()
    {
        if (Client() is not { } c) return;
        using var t = new TestBot(c);
        t.Ctx.World.Self.Seed("m", 16, 16, 15);
        var skills = new SkillsModule(t.Ctx);
        var n = skills.Behind();
        Assert.True(n > 0);
        // production lines are not power: the INT Spell Scroll and Beast Potion recipe tiers are not counted (they made
        // the live count 28 for both bots, 02:34)
        Assert.True(n < 20, $"{n} behind");
        // a fresh level-1 mage has fewer books open to it
        t.Ctx.World.Self.Seed("m", 16, 16, 1);
        Assert.True(skills.Behind() < n);
    }
}

/// <summary>A stun that lands while we walk: the game stops us where it caught us and never sends a STOP for our own
/// character, so the leg must not run on in our position (NextA, RouTemDn02 08:50-08:56: StaArchMageBookStun, 5 s).</summary>
public class RootedMidLegTests
{
    private static Fiesta.Bot.Services.ClientData? Client()
    {
        foreach (var d in new[] { Environment.GetEnvironmentVariable("CLIENT_DATA_DIR"), "Z:/Client2026_Rebalanced/ressystem" })
            if (d is not null && File.Exists(Path.Combine(d, "SubAbState.shn"))) return new Fiesta.Bot.Services.ClientData(d);
        return null;
    }

    [Fact]
    public void A_stun_mid_leg_freezes_our_position_and_the_leg_resumes_from_there()
    {
        var data = Client();
        if (data is null) return;                                       // no client data on this machine
        const int stun = 112;                                           // StaArchMageBookStun: the data says it stops movement
        Assert.True(data.IsRootState(stun));
        using var t = new TestBot(data);
        t.Tick(30);
        t.Ctx.Move.Order(new MoveOrder(5600, 5000, false, 5, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        t.Clock.NowMs += 500; t.Tick();
        t.Ev(InboundKind.SelfAbstate, a: stun, b: 1, c: 5000);
        t.Tick();
        var frozen = t.Ctx.World.Self.Pos;
        t.Sent.Clear();
        for (var i = 0; i < 15; i++) { t.Clock.NowMs += 200; t.Tick(); Assert.True(!t.Sent.Contains(IntentEncoder.OpMoveRun), $"tick {i}: rooted {MoveController.Rooted(t.Ctx)} moving {t.Ctx.Move.Moving} leg {t.Ctx.Move.Leg} pos {t.Ctx.World.Self.Pos} abN {t.Ctx.World.Self.AbstateCount}"); }   // most of the stun (each tick also moves the clock)
        Assert.Equal(frozen, t.Ctx.World.Self.Pos);                     // did not run on
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        t.Clock.NowMs += 1500;                                          // the stun ends
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);               // the leg is re-sent from the frozen spot
        Assert.True(t.Ctx.Move.Moving);
    }
}

/// <summary>An order arrives where it is within its radius of its point, in the middle of a leg too: 'to the zone's edge'
/// (its centre within its radius) ran one straight leg to the centre, into a WereBear pack (L1Mage, EldGbl01 08:14).</summary>
public class MidLegArrivalTests
{
    [Fact]
    public void A_wide_order_stops_mid_leg_at_its_radius_and_a_narrow_one_walks_the_leg_out()
    {
        using var t = new TestBot();
        t.Tick(30);
        var (x0, y0) = t.Ctx.World.Self.Pos;
        var a = t.Ctx.Move.Order(new MoveOrder(x0 + 600, y0, false, 170, ActionId.None), t.Ctx, 6);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        t.Sent.Clear();
        for (var i = 0; i < 60 && t.Ctx.Move.Moving; i++) { t.Clock.NowMs += 100; t.Tick(); }
        Assert.False(t.Ctx.Move.Moving);
        Assert.Contains(IntentEncoder.OpStop, t.Sent);                  // the game is told where we stop
        var left = x0 + 600 - t.Ctx.World.Self.Pos.X;
        Assert.InRange(left, 100, 170);                                 // at the radius, not at the point
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);   // the order arrived

        // a narrow radius (the default 20) walks its leg out: no STOP for the last few units
        var (x1, y1) = t.Ctx.World.Self.Pos;
        t.Ctx.Move.Order(new MoveOrder(x1 + 300, y1, false, 20, ActionId.None), t.Ctx, 6);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        t.Sent.Clear();
        for (var i = 0; i < 60 && t.Ctx.Move.Moving; i++) { t.Clock.NowMs += 100; t.Tick(); }
        Assert.DoesNotContain(IntentEncoder.OpStop, t.Sent);
        Assert.InRange(t.Ctx.World.Self.Pos.X, x1 + 299, x1 + 301);   // (its point goes out in whole units)
    }
}

/// <summary>The trip waits out the mount's cooldown where it stands (MoveController.HoldUntil, set by the ride layer):
/// L1Joker walked 400 u on foot from EldPri01's gate into a KingCall / Harkan pack while its mount cooled down
/// (18:44:43-18:44:48). A held leg stops where we are, tells the game, and goes on from there when the hold ends; a move of
/// the holding layer or above (a fight, a flight) is never held. Layer indices run by descending priority: survival 1,
/// combat 2, ride 3, ..., quest the largest.</summary>
public class MountWaitHoldTests
{
    [Fact]
    public void A_held_trip_stops_mid_leg_and_goes_on_from_there_when_the_hold_ends()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ctx.Move.Order(new MoveOrder(5600, 5000, false, 5, ActionId.None), t.Ctx, 6);   // a quest layer's trip
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        t.Clock.NowMs += 500; t.Tick();
        t.Sent.Clear();
        t.Ctx.Move.HoldUntil = t.Clock.NowMs + 3000; t.Ctx.Move.HoldLayer = 3;                    // the ride layer
        t.Tick();
        Assert.Contains(IntentEncoder.OpStop, t.Sent);                  // the game is told where we stop
        var held = t.Ctx.World.Self.Pos;
        t.Sent.Clear();
        for (var i = 0; i < 10; i++) { t.Clock.NowMs += 200; t.Tick(); }
        Assert.Equal(held, t.Ctx.World.Self.Pos);                       // did not run on
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        t.Clock.NowMs += 1500;                                          // the hold ends
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);               // the leg is re-sent from where we stopped
        Assert.True(t.Ctx.Move.Moving);
    }

    [Fact]
    public void A_move_of_the_holding_layer_or_above_is_not_held()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ctx.Move.HoldUntil = t.Clock.NowMs + 5000; t.Ctx.Move.HoldLayer = 3;                    // the ride layer
        t.Ctx.Move.Order(new MoveOrder(5600, 5000, false, 5, ActionId.None), t.Ctx, 2);   // combat's move
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);
    }
}

/// <summary>NC_QUEST_NOTIFY_MOB_KILL_CMD is {nMobID, nQuestID}: a credited kill counts on the kill objective
/// for that mob. It was taken as the objective index and dropped - quest 83 sat at 0/8 Bats after 27 credited kills.</summary>
public class QuestKillCreditTests
{
    private static Fiesta.Bot.Services.ClientData? Client()
    {
        foreach (var d in new[] { Environment.GetEnvironmentVariable("CLIENT_DATA_DIR"), "Z:/Client2026_Rebalanced/ressystem" })
            if (d is not null && File.Exists(Path.Combine(d, "QuestData.shn"))) return new Fiesta.Bot.Services.ClientData(d);
        return null;
    }

    [Fact]
    public void A_credited_kill_counts_on_the_kill_objective_for_that_mob()
    {
        var data = Client();
        if (data is null) return;
        var q = data.Quest(83);
        Assert.NotNull(q);
        var bat = -1;
        for (var i = 0; i < q!.Objectives.Count; i++) if (q.Objectives[i].Kind == QuestObjectiveKind.Kill && q.Objectives[i].MobId == 33) bat = q.CounterOf(i);
        Assert.Equal(2, bat);                                             // slot 1 (after the talk slot)
        using var t = new TestBot(data);
        t.Tick();
        t.Ev(InboundKind.QuestProgress, a: 83, b: 6, c: 0); t.Tick();
        t.Ev(InboundKind.QuestMobKill, a: 83, b: 33); t.Tick();
        t.Ev(InboundKind.QuestMobKill, a: 83, b: 33); t.Tick();
        Assert.Equal(2, t.Ctx.World.Quests.Have(83, bat));
    }
}

/// <summary>A mob never measured hits like the strongest measured type of its level band, not for nothing: NextA
/// dismounted into seven unmeasured level-31-35 Graveyard mobs ('ttd inf, 7 attacker(s) not measured yet') and died.</summary>
public class UnmeasuredAttackerPriorTests
{
    private static Fiesta.Bot.Services.ClientData? Client()
    {
        foreach (var d in new[] { Environment.GetEnvironmentVariable("CLIENT_DATA_DIR"), "Z:/Client2026_Rebalanced/ressystem" })
            if (d is not null && File.Exists(Path.Combine(d, "MobInfo.shn"))) return new Fiesta.Bot.Services.ClientData(d);
        return null;
    }

    [Fact]
    public void An_unmeasured_mob_takes_the_mean_of_its_band_not_the_strongest()
    {
        var data = Client();
        if (data is null) return;
        // three measured types of one level and grade: 25, 25 and 125 dps (hit 50 / 100 / 250 every 2 s)
        var picks = new List<Fiesta.Bot.Services.MobInfoRow>();
        Fiesta.Bot.Services.MobInfoRow? probe = null;
        for (var id = 1; id < 5000 && (picks.Count < 3 || probe is null); id++)
        {
            if (data.Mob(id) is not { IsNpc: false, MaxHp: > 0 } m || m.Level != 33 || m.GradeType != 0) continue;
            if (picks.Count < 3) picks.Add(m); else probe = m;
        }
        Assert.Equal(3, picks.Count);
        Assert.NotNull(probe);
        using var t = new TestBot(data);
        t.Tick();
        var hits = new[] { 50.0, 50.0, 250.0 };
        for (var k = 0; k < 3; k++)
            for (var i = 0; i < 5; i++) { t.Ctx.Knowledge.Sample(picks[k].Id, MobFact.HitAvg, hits[k]); t.Ctx.Knowledge.Sample(picks[k].Id, MobFact.AttackInterval, 2000); }
        var (prior, var) = Fiesta.Bot.Api.Burst.LevelPrior(t.Ctx, probe!.Level, probe.GradeType);
        Assert.InRange(prior, 58, 59);             // (25 + 25 + 125) / 3, not 125
        Assert.True(var > 0, "the spread between the types is the prior's uncertainty");
        // a grade with nothing measured falls back to the whole band
        var (other, _) = Fiesta.Bot.Api.Burst.LevelPrior(t.Ctx, probe.Level, 99);
        Assert.InRange(other, 58, 59);
    }

    [Fact]
    public void An_unmeasured_mob_takes_its_measured_band()
    {
        var data = Client();
        if (data is null) return;
        var zombie = data.Mob(37);
        Assert.NotNull(zombie);
        Fiesta.Bot.Services.MobInfoRow? dz = null;                       // another mob type of the Zombie's level, never measured
        for (var id = 1; id < 5000 && dz is null; id++) if (id != 37 && data.Mob(id) is { IsNpc: false } m && m.Level == zombie!.Level && m.MaxHp > 0) dz = m;
        Assert.NotNull(dz);
        Assert.True(Math.Abs(zombie!.Level - dz!.Level) <= Fiesta.Bot.Api.Burst.PriorLevelBand);
        using var t = new TestBot(data);
        t.Tick();
        for (var i = 0; i < 5; i++) { t.Ctx.Knowledge.Sample(37, MobFact.HitAvg, 100); t.Ctx.Knowledge.Sample(37, MobFact.AttackInterval, 2000); }
        var (prior, _) = Fiesta.Bot.Api.Burst.LevelPrior(t.Ctx, dz.Level);
        Assert.True(prior >= 49, $"prior {prior}");
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: dz.Id, x: 5040, y: 5000);
        t.Tick();
        var (ttd, unknown) = Fiesta.Bot.Api.Burst.TimeToDie(t.Ctx, t.Ctx.World.Entities.SlotOf(2000));
        Assert.Equal(1, unknown);
        Assert.True(!double.IsPositiveInfinity(ttd), "an unmeasured attacker must not read as harmless");
    }
}

/// <summary>A walk's deadline comes from its planned path, not the straight line (NextA timed out 3,700 u short of a gate
/// whose route bends round a cliff, EldGbl02 12:19:56).</summary>
public class WalkDeadlineTests
{
    [Fact]
    public void A_deadline_is_only_ever_moved_later()
    {
        using var t = new TestBot();
        var id = t.Ctx.Actions.Begin(ActionKind.Move, 1, 0, 0, 1000);
        var d0 = t.Ctx.Actions.Get(id).Deadline;
        t.Ctx.Actions.ExtendDeadline(id, d0 - 500);
        Assert.Equal(d0, t.Ctx.Actions.Get(id).Deadline);
        t.Ctx.Actions.ExtendDeadline(id, d0 + 60_000);
        Assert.Equal(d0 + 60_000, t.Ctx.Actions.Get(id).Deadline);
    }

    [Fact]
    public void The_walk_timeout_scales_with_the_path_length()
    {
        Assert.True(MoveController.WalkTimeoutMs(15000, 335) > MoveController.WalkTimeoutMs(5870, 335) * 2);
        Assert.True(MoveController.WalkTimeoutMs(15000, 335) > 41_000 + 60_000);
    }
}

/// <summary>Fights lost on trips price a route through the mob type's spawn areas, fading to nothing 10 levels above it
/// (operator: Sand Hill's HobB fights made the Graveyard route slow; the cost must decay as we outlevel them).</summary>
public class TripFightCostTests
{
    private static Economy.MobCost Hob(long fightMs, long stretch) => new() { TripFightMs = fightMs, TripStretch = stretch };

    [Fact]
    public void The_cost_is_the_measured_fight_time_per_unit_walked_as_walking_distance()
    {
        var c = Hob(60_000, 8_000);                           // a minute of fighting over 8,000 u walked through its areas
        var full = TravelProcedure.TripFightCost(c, 39, 35, 335);
        Assert.Equal(60.0 * 335 / (8_000 + TravelProcedure.TripStretchPrior), full, 6);
        Assert.Equal(0, TravelProcedure.TripFightCost(Hob(0, 8_000), 39, 35, 335));            // never fought: free
    }

    /// <summary>Counted in full while the type still turns on us - up to and including MobIgnoresLevelGap levels above it (a
    /// lv-53 D_VampireBat hit a lv-63 L1Cleric, PriDn01 16:16) - and gone past that (the game rule, not a linear fade).</summary>
    [Fact]
    public void It_counts_while_the_mob_still_notices_us_and_is_gone_past_the_gap()
    {
        var c = Hob(60_000, 8_000);
        var full = TravelProcedure.TripFightCost(c, 30, 30, 335);
        Assert.Equal(full, TravelProcedure.TripFightCost(c, 30, 25, 335), 9);                   // below it: full
        Assert.Equal(full, TravelProcedure.TripFightCost(c, 30, 35, 335), 9);                   // +5: it still fights us
        Assert.Equal(full, TravelProcedure.TripFightCost(c, 30, 30 + GameRules.MobIgnoresLevelGap, 335), 9);
        Assert.Equal(0, TravelProcedure.TripFightCost(c, 30, 31 + GameRules.MobIgnoresLevelGap, 335));
        Assert.Equal(0, TravelProcedure.TripFightCost(c, 30, 45, 335));
    }
}

public class TripFightLearnerTests
{
    [Fact]
    public void A_fight_on_a_trip_is_charged_to_the_type_that_hit_us_and_none_off_a_trip()
    {
        using var t = new TestBot();
        var self = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 9, x: 5040, y: 5000);
        t.Ev(InboundKind.Damage, h: 2000, h2: self, a: 5, b: 40);
        t.Tick(10);
        Assert.Equal(0, t.Ctx.World.Economy.Mob(9).TripFightMs);          // no trip: nothing
        t.Ctx.Actions.Begin(ActionKind.Travel, 1, 0, 0, 600_000);
        t.Ev(InboundKind.Damage, h: 2000, h2: self, a: 5, b: 40);
        t.Tick(20);
        Assert.True(t.Ctx.World.Economy.Mob(9).TripFightMs > 0);
    }
}

public class DonatedCenTests
{
    [Fact]
    public void Trade_income_counts_as_donated_and_nothing_else_does()
    {
        using var t = new TestBot();
        var w = t.Ctx.World;
        w.Ledger.Cause(1000, MoneyCause.Trade, -1, 0, 0);
        w.Ledger.Changed(1000, 0, 500, 1500, 10, 1);            // given 500 in a trade
        w.Ledger.Cause(2000, MoneyCause.Quest, 7, 0, +1);
        w.Ledger.Changed(2000, 0, 300, 1800, 10, 1);            // a quest reward: earned, not donated
        w.Ledger.Cause(3000, MoneyCause.Trade, -1, 0, 0);
        w.Ledger.Changed(3000, 0, -200, 1600, 10, 1);           // paid out in a trade
        Assert.Equal(500, w.Economy.DonatedCen);
    }
}

public class DeathRateTests
{
    [Fact]
    public void The_overall_death_rate_is_deaths_over_fight_outcomes()
    {
        using var t = new TestBot();
        var e = t.Ctx.World.Economy;
        Assert.Equal(-1, e.DeathRate());
        e.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [37] = [2, 2000, 0, 200, 0], [33] = [1, 1000, 0, 100, 0], [4012] = [0, 0, 0, 0, 1],
        }), 0, 0);
        Assert.Equal(0.25, e.DeathRate(), 9);
    }

    /// <summary>What a kill pays is measured at our level (else the latest level measured), not over all time: NextA's 187
    /// SilverySlime kills read 34 exp each while at level 41 they paid nothing for 20 min (RouTemDn01 08:17-08:37).</summary>
    [Fact]
    public void Exp_per_kill_is_the_level_we_kill_at()
    {
        using var t = new TestBot();
        var e = t.Ctx.World.Economy;
        e.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [347] = [187, 180005, 37, 6285, 1, 0, 0, 0, 41, 5, 0],   // five kills at level 41, nothing paid
            [348] = [10, 10000, 0, 500, 0, 0, 0, 0, 30, 4, 240],     // last killed at level 30: 60 a kill there
            [349] = [10, 10000, 0, 500, 0, 0, 0, 0],                 // a ledger from before levels were kept
        }), 0, 0);
        Assert.Equal(0, e.Mob(347).ExpPerKillAt(41));
        Assert.Equal(60, e.Mob(348).ExpPerKillAt(41));               // the latest level's rate, not the all-time 50
        Assert.Equal(50, e.Mob(349).ExpPerKillAt(41));
        // and the levels survive a save
        var again = e.Export(0, 0).Mobs[347];
        Assert.Equal(new long[] { 41, 5, 0 }, again[8..11]);
    }
}
