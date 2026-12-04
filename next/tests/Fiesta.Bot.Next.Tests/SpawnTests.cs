using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Spawn areas from the client's MobCoordinate (runs when the client data is on this machine).</summary>
public class SpawnTests
{
    [Fact]
    public void Circular_spawn_rows_are_spawn_areas_not_npc_points()
    {
        const string Res = "Z:/Client2026patched_10_6_6/ressystem";
        if (!File.Exists(Path.Combine(Res, "MobCoordinate.shn"))) return;
        var c = new ClientData(Res);
        var atlas = new WorldAtlas(Res, n => c.Map(n)?.Id ?? -1, c.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        // the Angry Wolf (quest 18) spawns only in three circles of radius 50 on RouCos01 (no width, no height)
        var wolf = atlas.SpawnAreas(2003);
        Assert.Equal(3, wolf.Count);
        Assert.All(wolf, a => Assert.Equal(50, a.HalfW));
    }

    /// <summary>Sightings on ground we cannot walk to make no hunt area (a tower's floors seen from outside: four bots stood
    /// hunting T_HungryWolves they could see but never reach, RouVal01, quest 871).</summary>
    [Fact]
    public void Sightings_on_unreachable_ground_make_no_area()
    {
        var sv = new SurveyStore(null);
        for (var i = 0; i < 10; i++) sv.SawMob("M", 7, 10, 5000 + i * 10, 5000, 1000 + i);   // inside the 'tower'
        Assert.NotNull(sv.ObservedArea("M", 7));
        Func<double, double, bool> outside = (x, y) => x < 4000;                             // only the ground west of 4000
        Assert.Null(sv.ObservedArea("M", 7, outside));
        Assert.Empty(sv.Spots("M", 7, outside));
        Assert.NotEmpty(sv.Spots("M", 7));
    }

    /// <summary>A spot bots have since looked at, for three respawn times with the mob gone, no longer counts as the mob's
    /// (200 Iyzel Hungry Wolves seen before 20:42 drew bots to an empty RouVal01 spot for three hours); a mob of the type in
    /// view at a later look brings it back.</summary>
    [Fact]
    public void Sightings_where_bots_have_since_looked_and_found_nothing_no_longer_count()
    {
        var sv = new SurveyStore(null);
        sv.Appeared(1000);                                                    // sight radius 1000
        sv.MobDied("M", 7, 5000, 5000, 1000);                                 // a respawn of 20 s measured for mob 7
        sv.SawMob("M", 7, 10, 5010, 5000, 21_000, spawned: true);
        for (var i = 0; i < 10; i++) sv.SawMob("M", 7, 10, 5000 + i * 10, 5000, 21_000 + i);
        Assert.NotNull(sv.ObservedArea("M", 7));
        sv.Look("M", 5100, 5100, 51_000, []);                                 // 30 s on, gone: within three respawns
        Assert.NotNull(sv.ObservedArea("M", 7));
        sv.Look("M", 5100, 5100, 621_000, []);                                // 10 min on, still gone
        Assert.Null(sv.ObservedArea("M", 7));
        Assert.Empty(sv.Spots("M", 7));
        sv.Look("M", 5100, 5100, 630_000, [(7, 5020, 5000)]);                 // one there again
        Assert.NotNull(sv.ObservedArea("M", 7));
    }

    [Fact]
    public void Survey_respawn_gaps_come_from_spawns_and_drops_name_their_mob()
    {
        var sv = new SurveyStore(null);
        sv.MobDied("M", 10, 1000, 1000, 10_000);
        sv.SawMob("M", 10, 5, 1050, 1000, 20_000);                     // came into view near it: not a respawn
        Assert.Empty(sv.Of("M").Respawns);
        sv.SawMob("M", 10, 5, 1100, 1000, 31_000, spawned: true);      // spawned near the death 21 s later
        Assert.Equal(21_000, Assert.Single(sv.Of("M").Respawns[10]));
        Assert.Equal(1100, sv.ObservedArea("M", 10)!.Value.X);         // the spawn point, not the passing sighting
        sv.SawDrop("M", 4242, byMob: 10);
        var d = Assert.Single(sv.DroppersOf(4242));
        Assert.Equal((10, 1, 1), (d.MobId, d.Drops, d.Deaths));
    }

    [Fact]
    public void A_lone_respawn_away_from_where_the_mob_lives_is_not_its_area()
    {
        // EchoCave's Ec_PhinoFlie: 2 respawns in 2 cells, sightings elsewhere; the hunt went to one respawn 'r 1' 8 times
        var sv = new SurveyStore(null);
        sv.SawMob("M", 10, 5, 9898, 6848, 1_000, spawned: true);
        sv.SawMob("M", 10, 5, 20000, 1000, 2_000, spawned: true);
        for (var i = 0; i < 20; i++) sv.SawMob("M", 10, 5, 4000 + i * 10, 5000, 3_000 + i);
        var a = sv.ObservedArea("M", 10)!.Value;
        Assert.InRange(a.X, 3900, 4300);
        Assert.True(a.R > 100, $"r {a.R}");
    }
}

/// <summary>A spawn area (the client's, or a hunt zone) watched without its mob for three of its respawn times holds none
/// now: L1Archer stood 13 min at an EldGbl02 spawn area for a MarloneArcher no bot ever saw on that map, NextA 864 u from
/// where its Procks stood (05:01-05:32).</summary>
public class WatchedEmptyTests
{
    private static SurveyStore Store()
    {
        var sv = new SurveyStore(null);
        sv.Appeared(800);                                                   // a sight radius
        sv.MobDied("M", 18, 5000, 5000, 1_000_000);                         // the type respawns in 60 s
        sv.SawMob("M", 18, 23, 5010, 5000, 1_060_000, spawned: true);
        return sv;
    }

    [Fact]
    public void An_area_watched_empty_for_three_respawn_times_is_empty_until_the_mob_is_seen_there()
    {
        var sv = Store();
        const double X = 9000, Y = 9000;
        long t = 2_000_000;
        sv.Look("M", X, Y, t, ReadOnlySpan<(int, double, double)>.Empty);
        Assert.False(sv.WatchedEmpty("M", 18, X, Y, 150));                  // one look: no word yet
        for (var i = 0; i < 40; i++) { t += 5000; sv.Look("M", X, Y, t, ReadOnlySpan<(int, double, double)>.Empty); }
        Assert.True(sv.WatchedEmpty("M", 18, X, Y, 150));                   // 200 s empty > 3 x 60 s
        Assert.True(sv.WatchedEmpty("M", 99, X, Y, 150));                   // a type never killed: by every type's respawn time
        t += 5000; sv.Look("M", X, Y, t, new[] { (18, X + 20, Y) });        // seen there again
        Assert.False(sv.WatchedEmpty("M", 18, X, Y, 150));
    }

    /// <summary>An area ruled out stays ruled out across visits until the mob is seen there: counted per watch, it read 'not
    /// watched' on the next visit and was picked again (L1Archer, EldGbl02 (4552,10475), 05:38 and 06:40).</summary>
    [Fact]
    public void An_area_watched_empty_stays_empty_after_leaving_and_coming_back()
    {
        var sv = Store();
        const double X = 9000, Y = 9000;
        long t = 2_000_000;
        sv.Look("M", X, Y, t, ReadOnlySpan<(int, double, double)>.Empty);
        for (var i = 0; i < 40; i++) { t += 5000; sv.Look("M", X, Y, t, ReadOnlySpan<(int, double, double)>.Empty); }
        Assert.True(sv.WatchedEmpty("M", 18, X, Y, 150));
        t += 600_000;                                                       // gone 10 min, then one look on coming back
        sv.Look("M", X, Y, t, ReadOnlySpan<(int, double, double)>.Empty);
        Assert.True(sv.WatchedEmpty("M", 18, X, Y, 150));
        // two short visits add up: 100 s + 100 s empty, apart
        var sv2 = Store();
        long u = 2_000_000;
        for (var v = 0; v < 2; v++)
        {
            sv2.Look("M", X, Y, u, ReadOnlySpan<(int, double, double)>.Empty);
            for (var i = 0; i < 20; i++) { u += 5000; sv2.Look("M", X, Y, u, ReadOnlySpan<(int, double, double)>.Empty); }
            Assert.Equal(v == 1, sv2.WatchedEmpty("M", 18, X, Y, 150));
            u += 300_000;
        }
    }

    [Fact]
    public void Looks_far_apart_are_separate_watches()
    {
        var sv = Store();
        const double X = 9000, Y = 9000;
        sv.Look("M", X, Y, 2_000_000, ReadOnlySpan<(int, double, double)>.Empty);
        sv.Look("M", X, Y, 2_000_000 + 200_000, ReadOnlySpan<(int, double, double)>.Empty);   // a glance, then another
        Assert.False(sv.WatchedEmpty("M", 18, X, Y, 150));
    }

    /// <summary>A type never seen on a map (no sighting, no spawn kept) is known as such; the grind treats all its areas
    /// there as empty once the map was swept or one of them was watched empty (L1Archer walked seven empty MarloneArcher
    /// areas of EldGbl02 one by one, 06:27-06:37).</summary>
    [Fact]
    public void A_type_seen_on_a_map_is_known_and_a_sweep_is_known()
    {
        var sv = Store();
        Assert.True(sv.EverSeen("M", 18));            // its death and respawn were seen
        Assert.False(sv.EverSeen("M", 77));
        Assert.False(sv.EverSeen("Other", 18));
        Assert.False(sv.Swept("M"));
        sv.Of("M").CompletedUnixMs = 3_000_000;
        Assert.True(sv.Swept("M"));
    }

    [Fact]
    public void An_area_nobody_watched_is_not_empty()
    {
        var sv = Store();
        Assert.False(sv.WatchedEmpty("M", 18, 20000, 20000, 150));
    }
}

/// <summary>An NPC spot off its map's walkable ground is not its spot: Eld's NPC 112 recorded on Linkfield01 at its Eld spot
/// at a map change sent a hand-in trip to ground no path reaches (L1Archer 21:36-21:38).</summary>
public class NpcSpotGroundTests
{
    [Fact]
    public void An_npc_spot_off_the_maps_walkable_ground_is_not_its_spot()
    {
        using var t = new TestBot();
        t.Ev(Fiesta.Bot.Protocol.InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var map = t.Ctx.World.Map.MapName;
        var layer = BlockLayer.FromBits(map, 3200, 3200, (x, y) => x >= 1280);   // blocked east of 8,000 u
        ((NavService)t.Ctx.Nav).Use(map, layer);
        var id = t.Ctx.World.Map.MapId;
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ctx.Atlas.LearnNpc(77, id, 15000, 15000);
        t.Ctx.Atlas.LearnNpc(78, id, Math.Min(px, 7000), py);
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        Assert.Equal("", atlas.NpcSpot(77).Map);
        Assert.Equal(map, atlas.NpcSpot(78).Map);
    }
}
