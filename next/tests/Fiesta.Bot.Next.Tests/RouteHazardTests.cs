using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Routes price the walk through stronger mobs' spawns (client data is BYO: skipped without it).</summary>
public class RouteHazardTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";

    /// <summary>A spot is priced by its own mobs before any death there: the share of the hostile spawns in reach whose type
    /// beats us one on one by what it did to us (L1Archer, lv 44, died in GblDn01 to D_Goblins it had measured, on a pick
    /// priced 'spot 0.28' from marks alone, 08:00-08:06). Types that do not beat us add nothing.</summary>
    [Fact]
    public void A_spot_whose_own_mobs_beat_us_is_priced_before_any_death()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        var map = d.Map("GblDn01")!;
        var types = a.SpawnsOn(map.Id).Select(s => s.MobId).Distinct()
            .Where(id => d.Mob(id) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 }).ToList();
        Assert.NotEmpty(types);
        double Danger(int hit)
        {
            using var t = new TestBot(d, a);
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 44);
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [types[0]] = [10, 100000, 0, 500, 0] }), 0, 0);
            foreach (var id in types)
            {
                for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(id, MobFact.AttackInterval, 1000);
                for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(id, "Knight", hit);
            }
            t.Tick();
            return new Fiesta.Bot.Api.AtlasModule(t.Ctx).Danger("GblDn01", 0, 0, 1e9);
        }
        Assert.True(Danger(2000) >= 0.9, "every type there kills us in a hit: as good as certain");
        Assert.Equal(0, Danger(1), 6);
    }

    /// <summary>A type that beats us one on one counts for a spot where bots have SEEN it (the survey), not only where a spawn
    /// area places it: a roamer. A WereBearFighter roaming EldGbl01's goblin camp priced nothing until it had killed L1Joker
    /// (06:39); a KaraTempler and SeniorTorturers roaming EldPri01 killed L1Cleric three times (08:03-09:00).</summary>
    [Fact]
    public void A_strong_roamer_seen_at_a_spot_prices_it_before_any_death()
    {
        double Danger(bool seen)
        {
            using var t = new TestBot();
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 10);   // its level: it notices us
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = [10, 100000, 0, 500, 0] }), 0, 0);
            for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(1, MobFact.AttackInterval, 1000);
            for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(1, "Knight", 2000);
            t.Tick();
            var map = t.Ctx.World.Map.MapName;
            if (seen && t.Ctx.Knowledge is KnowledgeStore ks) ks.Survey.SawMob(map, 1, 10, 5100, 5050, 1);
            return new Fiesta.Bot.Api.AtlasModule(t.Ctx).Danger(map, 5000, 5000, 300);
        }
        Assert.Equal(0, Danger(false), 6);
        Assert.True(Danger(true) > 0.5, "a type that kills us in a hit, seen in the spot: priced before any death");
    }

    /// <summary>A visit meets every strong spawn area in reach, and each meeting kills us as often as our fights with that
    /// type did: the spot's danger before any visit at our level is that chance, not the share of strong areas alone (GblDn01
    /// priced 'spot 0.40' for L1Archer, which died on its first visit, 2026-12-02 15:30).</summary>
    [Fact]
    public void A_spot_whose_strong_types_killed_us_is_priced_by_that_record()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        var map = d.Map("GblDn01")!;
        var types = a.SpawnsOn(map.Id).Select(s => s.MobId).Distinct()
            .Where(id => d.Mob(id) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 }).ToList();
        double Danger(int hit, bool killed)
        {
            using var t = new TestBot(d, a);
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 44);
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            var rec = new Dictionary<int, long[]> { [types[0]] = [10, 100000, 0, 500, 0] };
            if (killed) foreach (var id in types.Skip(1)) rec[id] = [1, 10000, 0, 50, 2];
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), rec), 0, 0);
            foreach (var id in types)
            {
                for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(id, MobFact.AttackInterval, 1000);
                for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(id, "Knight", hit);
            }
            t.Tick();
            return new Fiesta.Bot.Api.AtlasModule(t.Ctx).Danger("GblDn01", 0, 0, 1e9);
        }
        foreach (var hit in new[] { 60, 120, 250 })
        {
            double before = Danger(hit, false), after = Danger(hit, true);
            Assert.True(after >= before, $"hit {hit}: {after:0.00} < {before:0.00}");
            if (before > 0 && before < 0.95) Assert.True(after > before, $"hit {hit}: the record did not raise {before:0.00}");
        }
    }

    /// <summary>... and that record fades as the danger marks do, from the last death counted against each type: counted
    /// whole, L1Mage's WereBearFighter deaths priced EldGbl01's goblin camps 0.3-0.7 deaths a visit for the rest of its
    /// level (13:45-15:40).</summary>
    [Fact]
    public void A_strong_types_death_record_fades_with_time()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        var map = d.Map("GblDn01")!;
        var types = a.SpawnsOn(map.Id).Select(s => s.MobId).Distinct()
            .Where(id => d.Mob(id) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 }).ToList();
        double Danger(double halfLivesAgo)
        {
            using var t = new TestBot(d, a);
            t.Tick(2);
            t.Ctx.World.Self.Seed("Knight", 1, 1, 44);
            t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
            var unixNow = Fiesta.Bot.Services.SystemClock.UnixMs(t.Clock.NowMs);
            var rec = new Dictionary<int, long[]> { [types[0]] = [10, 100000, 0, 500, 0] };
            foreach (var id in types.Skip(1))
            {
                var v = new long[22]; v[0] = 1; v[1] = 10000; v[3] = 50; v[4] = 2;
                v[21] = unixNow - (long)(halfLivesAgo * WorldAtlas.DangerHalfLifeMs);
                rec[id] = v;
            }
            t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), rec), t.Clock.NowMs, unixNow);
            foreach (var id in types)
            {
                for (var i = 0; i < 4; i++) t.Ctx.Knowledge.Sample(id, MobFact.AttackInterval, 1000);
                for (var i = 0; i < 40; i++) t.Ctx.Knowledge.SampleHitOn(id, "Knight", 120);
            }
            t.Tick();
            return new Fiesta.Bot.Api.AtlasModule(t.Ctx).Danger("GblDn01", 0, 0, 1e9);
        }
        double recent = Danger(0), old = Danger(4);
        Assert.True(old < recent, $"deaths four half-lives ago {old:0.00} vs just now {recent:0.00}");
    }

    [Fact]
    public void A_level_32_goes_to_the_Graveyard_by_Eld_and_Moonlight_Tomb_not_through_Sand_Hill()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        int eld = d.Map("Eld")!.Id, cem = d.Map("CemDn01")!.Id, tomb = d.Map("EldCem01")!.Id, sand = d.Map("EldGbl02")!.Id;
        const int lv = 32;
        Func<SpawnArea, double> hz = s => d.Mob(s.MobId) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi && mi.Level > lv
            ? TravelProcedure.RouteAboveCost * (mi.Level - lv) * (mi.Level - lv) : 0;
        // where a portal drops us in Eld
        var plain = a.Route(eld, 11802, 10466, cem, level: lv)!;
        var safe = a.Route(eld, 11802, 10466, cem, level: lv, hazard: hz)!;
        Assert.Contains(plain.Hops, h => h.To == sand);   // by distance alone: the portal to Sand Hill
        Assert.DoesNotContain(safe.Hops, h => h.From == sand || h.To == sand);
        Assert.Equal(tomb, safe.Hops[0].To);
        Assert.Equal(cem, safe.Hops[^1].To);
    }
    /// <summary>A route's deaths: the danger marks its walks pass, each once, as the caller weighs them; a mark off the
    /// way counts nothing (deaths on the way count to the route, operator 2026-12-01).</summary>
    [Fact]
    public void A_route_counts_the_marks_it_passes()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        int eld = d.Map("Eld")!.Id;
        // on one map: from (1000,1000) to (5000,1000); a mark on the way, one off it
        a.AddMark(new DangerMark(eld, 3000, 1200, 40, 3, 1, true, 30, 1000, 0), quiet: true);
        a.AddMark(new DangerMark(eld, 3000, 4000, 40, 3, 1, true, 30, 1000, 0), quiet: true);
        var r = a.Route(eld, 1000, 1000, eld, 5000, 1000, markDeaths: m => 1)!;
        Assert.Equal(1, r.Deaths);
        Assert.Equal(0, a.Route(eld, 1000, 1000, eld, 5000, 1000)!.Deaths);   // not asked
    }
}
