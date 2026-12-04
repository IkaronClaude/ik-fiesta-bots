using Fiesta.Bot.Agent;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Where we died or nearly did is priced into routes, and the price fades as we outgrow the spot.</summary>
public class DangerMarkTests
{
    private static DangerMark Death(int ourLevel = 32, double maxHp = 1000, int mobLevel = 39, int attackers = 2)
        => new(75, 10000, 4000, mobLevel, attackers, 1, true, ourLevel, maxHp, 0);

    [Fact]
    public void A_death_weighs_most_and_fades_with_levels_and_hp_until_the_mobs_ignore_us()
    {
        var m = Death();
        var now = TravelProcedure.MarkWeight(m, 32, 1000);
        Assert.Equal(TravelProcedure.MarkCost * 2 * Math.Sqrt(2), now, 6);
        Assert.Equal(now / 2, TravelProcedure.MarkWeight(m, 33, 1000), 6);          // a level up halves it
        Assert.Equal(now / 4, TravelProcedure.MarkWeight(m, 32, 2000), 6);          // twice the HP: a quarter
        Assert.Equal(0, TravelProcedure.MarkWeight(m, 50, 1000));                   // lv 39 mobs ignore a lv 50
        var survived = m with { Died = false, HpLost = 0.7 };
        Assert.True(TravelProcedure.MarkWeight(survived, 32, 1000) < now);
    }

    /// <summary>A mark fades with age: half its weight a half-life on; one with no time counts as long faded.</summary>
    [Fact]
    public void A_mark_fades_with_age()
    {
        var now = 10_000_000_000L;
        var fresh = Death() with { AtUnixMs = now };
        var w0 = TravelProcedure.MarkWeight(fresh, 32, 1000, 0, now);
        Assert.Equal(TravelProcedure.MarkWeight(fresh, 32, 1000), w0, 6);                         // no clock: unaged
        Assert.Equal(w0 / 2, TravelProcedure.MarkWeight(fresh, 32, 1000, 0, now + TravelProcedure.MarkHalfLifeMs), 6);
        Assert.Equal(0, TravelProcedure.MarkWeight(Death(), 32, 1000, 0, now));                     // AtUnixMs 0: faded
    }

    /// <summary>Passes are counted per cell and fade like the marks; they survive a save and a load.</summary>
    [Fact]
    public void Passes_add_up_near_a_spot_fade_with_age_and_round_trip()
    {
        var a = WorldAtlas.CreateEmpty();
        var now = 10_000_000_000L;
        for (var i = 0; i < 3; i++) a.AddPass(75, 10000, 4000, now);
        a.AddPass(75, 10100, 4100, now);                       // the same cell
        a.AddPass(75, 20000, 4000, now);                       // far off
        a.AddPass(9, 10000, 4000, now);                        // another map
        Assert.Equal(4, a.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now), 6);
        Assert.Equal(2, a.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now + WorldAtlas.DangerHalfLifeMs), 6);
        var b = WorldAtlas.CreateEmpty();
        Assert.Equal(3, b.ImportPasses(a.ExportPasses(now)));
        Assert.Equal(4, b.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now), 3);
    }

    /// <summary>Passes are kept per passer level and read by the reader's: a pass by a bot the road's mobs ignore is no evidence
    /// the road is safe for a lower one - EldPri01's gate corridor read 103 passes (mostly lv-64-65 bots its lv-51-53 KingCall
    /// pack ignores) for L1Joker (lv 52), and its eighth death there priced the route at 0.03 deaths (00:53:47). Passes from
    /// a file without levels (or a host's level-0 block of them) have unknown passers: they count only for a reader without
    /// a level - L1Joker died at the EldPri02 gate against 155 such passes (01:31:07).</summary>
    [Fact]
    public void Passes_are_read_by_the_readers_level()
    {
        var a = WorldAtlas.CreateEmpty();
        var now = 10_000_000_000L;
        for (var i = 0; i < 5; i++) a.AddPass(75, 10000, 4000, now, 64);
        a.AddPass(75, 10000, 4000, now, 52);
        Assert.Equal(1, a.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now, 52), 6);
        Assert.Equal(6, a.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now, 64), 6);
        var b = WorldAtlas.CreateEmpty();
        b.ImportPasses(a.ExportPasses(now));
        Assert.Equal(1, b.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now, 52), 3);
        var legacy = WorldAtlas.CreateEmpty();
        legacy.ImportPasses(string.Join((char)9, "75", "33", "13", "4", now.ToString()) + (char)10);
        // (a file without levels: its passers are unknown - evidence for no reader with a level, only for one without)
        Assert.Equal(0, legacy.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now, 52), 3);
        Assert.Equal(4, legacy.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now), 3);
        var zero = WorldAtlas.CreateEmpty();
        zero.ImportPasses("#lv 0" + (char)10 + string.Join((char)9, "75", "33", "13", "4", now.ToString()) + (char)10);
        Assert.Equal(0, zero.PassesNear(75, 10000, 4000, WorldAtlas.MarkRadius, now, 52), 3);
    }

    /// <summary>A huge or infinite radius (a map-wide zone) reads the stored cells, at once: its square of cells never ended
    /// and froze a tick worker (host b113, 2026-12-02 04:14).</summary>
    [Fact]
    public void A_map_wide_radius_reads_the_cells_at_once()
    {
        var a = WorldAtlas.CreateEmpty();
        var now = 10_000_000_000L;
        a.AddVisit(75, 10000, 4000, now); a.AddVisit(75, 90000, 4000, now); a.AddVisit(9, 10000, 4000, now);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(2, a.VisitsNear(75, 0, 0, double.PositiveInfinity, now), 6);
        Assert.Equal(2, a.VisitsNear(75, 0, 0, 1e9, now), 6);
        Assert.Equal(0, a.VisitsNear(75, 0, 0, double.NaN, now));
        Assert.Equal(1, a.VisitsNear(75, 10000, 4000, 600, now), 6);
        Assert.True(sw.ElapsedMilliseconds < 500, $"took {sw.ElapsedMilliseconds} ms");
    }

    /// <summary>A spot's visits count only for bots at or above the visitor's level: NextA (57) and L1Archer (50) working
    /// GblDn01 safely read as safe visits for L1Cleric (41), its quests there priced low and it died three times in 12 min
    /// (2026-12-02 14:29-14:41). The levels survive the export; a file from before them loads as level 0 (for every reader, as
    /// before, fading out).</summary>
    [Fact]
    public void A_visit_counts_only_for_bots_at_or_above_the_visitors_level()
    {
        var a = WorldAtlas.CreateEmpty();
        var now = 10_000_000_000L;
        a.AddVisit(47, 2000, 2400, now, 57); a.AddVisit(47, 2000, 2400, now, 50); a.AddVisit(47, 2000, 2400, now, 41);
        Assert.Equal(1, a.VisitsNear(47, 2000, 2400, 600, now, 41), 6);
        Assert.Equal(2, a.VisitsNear(47, 2000, 2400, 600, now, 50), 6);
        Assert.Equal(3, a.VisitsNear(47, 2000, 2400, 600, now, 60), 6);
        var b = WorldAtlas.CreateEmpty();
        Assert.Equal(3, b.ImportVisits(a.ExportVisits(now)));
        Assert.Equal(1, b.VisitsNear(47, 2000, 2400, 600, now, 41), 6);
        var c = WorldAtlas.CreateEmpty();
        Assert.Equal(1, c.ImportVisits("47\t6\t7\t2\t" + now + "\n"));   // the old format: no '#lv' line
        Assert.Equal(2, c.VisitsNear(47, 2000, 2400, 600, now, 41), 6);   // (its count of 2, for every reader)
    }

    [Fact]
    public void A_walk_through_a_mark_costs_its_stretch_inside_the_radius()
    {
        var a = WorldAtlas.CreateEmpty();
        a.AddMark(Death(), quiet: true);
        // straight through the centre: the full diameter
        Assert.Equal(2 * WorldAtlas.MarkRadius * 3, a.MarkHazard(75, 8000, 4000, 12000, 4000, _ => 3), 3);
        // well clear of it, or on another map: nothing
        Assert.Equal(0, a.MarkHazard(75, 8000, 6000, 12000, 6000, _ => 3));
        Assert.Equal(0, a.MarkHazard(9, 8000, 4000, 12000, 4000, _ => 3));
    }

    [Fact]
    public void A_faster_bot_outruns_mobs_and_its_old_marks_weigh_less()
    {
        // on a mount twice as fast as the mob: pass 2/3 of its sight plus reach away, not round its whole sight
        var r = MobSight.CatchRadius(0.5, 370, 60);
        Assert.Equal(0.5 * 370 / 0.75 + 60 + GameRules.PlayerBody, r, 6);
        Assert.True(r < 370);
        Assert.Equal(double.MaxValue, MobSight.CatchRadius(1.0, 370, 60));   // as fast as us: it catches us
        var m = Death() with { OurSpeed = 120 };
        Assert.Equal(TravelProcedure.MarkWeight(m, 32, 1000) / 4, TravelProcedure.MarkWeight(m, 32, 1000, 240), 6);
    }
}

/// <summary>A spot's danger for one pick is at most one death, however many marks bots left round it.</summary>
public class SpotDangerTests
{
    [Fact]
    public void Many_marks_round_a_spot_price_one_death_at_most()
    {
        using var t = new TestBot();
        t.Tick(2);
        var map = t.Ctx.Data.Map(TestData.MapRow.MapName)!;
        var lv = t.Ctx.World.Self.Level;
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        t.Ctx.Atlas.AddMark(new DangerMark(map.Id, 5000, 5000, lv + 3, 4, 1, true, lv, t.Ctx.World.Self.MaxHp, SystemClock.UnixMs(t.Ctx.Now)), quiet: true);
        var one = atlas.Danger(map.MapName, 5000, 5000, 300);
        Assert.InRange(one, 0.01, Fiesta.Bot.Api.AtlasModule.MaxDangerPerPick);
        for (var i = 0; i < 30; i++)
            t.Ctx.Atlas.AddMark(new DangerMark(map.Id, 5000 + i, 5000, lv + 3, 4, 1, true, lv, t.Ctx.World.Self.MaxHp, SystemClock.UnixMs(t.Ctx.Now)), quiet: true);
        Assert.Equal(Fiesta.Bot.Api.AtlasModule.MaxDangerPerPick, atlas.Danger(map.MapName, 5000, 5000, 300), 6);
        Assert.Equal(0, atlas.Danger(map.MapName, 20000, 20000, 300));   // far from them: none
    }

    /// <summary>A spot's danger is read per work visit: one death mark over ten visits weighs a tenth (every dense pick read
    /// 'spot 1.00' against no visits, 2026-12-02 02:28).</summary>
    [Fact]
    public void A_spots_marks_are_read_per_visit()
    {
        using var t = new TestBot();
        t.Tick(2);
        var map = t.Ctx.Data.Map(TestData.MapRow.MapName)!;
        var lv = t.Ctx.World.Self.Level;
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        t.Ctx.Atlas.AddMark(new DangerMark(map.Id, 5000, 5000, lv + 3, 1, 0.3, false, lv, t.Ctx.World.Self.MaxHp, SystemClock.UnixMs(t.Ctx.Now)), quiet: true);
        var once = atlas.Danger(map.MapName, 5000, 5000, 300);
        Assert.InRange(once, 0.01, Fiesta.Bot.Api.AtlasModule.MaxDangerPerPick - 0.01);
        for (var i = 0; i < 10; i++) atlas.Visit(map.MapName, 5000, 5000);
        Assert.Equal(once / 10, atlas.Danger(map.MapName, 5000, 5000, 300), 6);
    }
}

/// <summary>A route's deaths are read per pass: a mark on a road bots went by ten times weighs a tenth of one on a road
/// gone by once (summed as outcomes the charge saturated on every route out of Eld, 2026-12-01).</summary>
public class RouteDeathsPerPassTests
{
    [Fact]
    public void A_mark_weighs_its_share_of_the_passes_by_it()
    {
        using var t = new TestBot();
        t.Tick(2);
        var map = t.Ctx.Data.Map(TestData.MapRow.MapName)!;
        var lv = t.Ctx.World.Self.Level;
        var (px, py) = t.Ctx.World.Self.Pos;
        var now = SystemClock.UnixMs(t.Ctx.Now);
        t.Ctx.Atlas.AddMark(new DangerMark(map.Id, px + 2000, py, lv + 3, 1, 1, true, lv, t.Ctx.World.Self.MaxHp, now), quiet: true);
        var once = TravelProcedure.RouteDeaths(t.Ctx, map.Id, px + 4500, py);
        Assert.True(once > 0, $"the mark on the way counts: {once}");
        for (var i = 0; i < 10; i++) t.Ctx.Atlas.AddPass(map.Id, px + 2000, py, now);
        var ten = TravelProcedure.RouteDeaths(t.Ctx, map.Id, px + 4500, py);
        Assert.Equal(once / 10, ten, 6);
    }

    /// <summary>A survived fight, however much HP it cost with heals and stones between, weighs less than a death: uncapped,
    /// a 'lost 1002 %' near-miss weighed five deaths and routes through grinds read 0.42 deaths a pass (2026-12-04).</summary>
    [Fact]
    public void A_survived_fight_weighs_less_than_a_death()
    {
        var died = new DangerMark(1, 0, 0, 60, 3, 1, true, 60, 2000, 0);
        var heavy = new DangerMark(1, 0, 0, 60, 3, 10.02, false, 60, 2000, 0);
        var light = new DangerMark(1, 0, 0, 60, 3, 0.4, false, 60, 2000, 0);
        var wd = TravelProcedure.MarkWeight(died, 60, 2000);
        var wh = TravelProcedure.MarkWeight(heavy, 60, 2000);
        Assert.True(wh < wd, $"survived {wh} vs died {wd}");
        Assert.Equal(wd / 2, wh, 6);
        Assert.Equal(0.4 / 2 * wd, TravelProcedure.MarkWeight(light, 60, 2000), 6);
    }

    /// <summary>A mark at the work's arrival is the work's (priced with the spot), not the route's: NextA's near-misses inside
    /// its own grind priced the ride back to it 1.31 deaths a pass (2026-12-04 02:50).</summary>
    [Fact]
    public void A_mark_at_the_works_arrival_is_not_the_routes()
    {
        using var t = new TestBot();
        t.Tick(2);
        var map = t.Ctx.Data.Map(TestData.MapRow.MapName)!;
        var lv = t.Ctx.World.Self.Level;
        var (px, py) = t.Ctx.World.Self.Pos;
        var now = SystemClock.UnixMs(t.Ctx.Now);
        t.Ctx.Atlas.AddMark(new DangerMark(map.Id, px + 2000, py, lv + 3, 1, 1, true, lv, t.Ctx.World.Self.MaxHp, now), quiet: true);
        var past = TravelProcedure.RouteDeaths(t.Ctx, map.Id, px + 2000 + TravelProcedure.ArrivalRadius + 100, py);
        var at = TravelProcedure.RouteDeaths(t.Ctx, map.Id, px + 2000 + TravelProcedure.ArrivalRadius - 100, py);
        Assert.True(past > 0, $"a mark passed on the way counts to the route: {past}");
        Assert.Equal(0, at, 6);
    }
}

/// <summary>Learned mob facts survive a restart.</summary>
public class MobKnowledgePersistTests
{
    [Fact]
    public void Mob_facts_round_trip_through_the_export()
    {
        var a = new KnowledgeStore();
        a.Sample(19, MobFact.HitAvg, 40); a.Sample(19, MobFact.HitAvg, 56);
        a.ObserveAtLeast(19, MobFact.DetectRadius, 237.5);
        var b = new KnowledgeStore();
        b.ImportMobs(a.ExportMobs());
        Assert.Equal(48, b.Mob(19, MobFact.HitAvg).Value, 6);
        Assert.Equal(56, b.Mob(19, MobFact.HitAvg).High, 6);
        Assert.Equal(2, b.Mob(19, MobFact.HitAvg).Samples);
        Assert.Equal(237.5, b.Mob(19, MobFact.DetectRadius).Value, 6);
        Assert.Equal(0, b.Mob(20, MobFact.HitAvg).Samples);
    }
}
