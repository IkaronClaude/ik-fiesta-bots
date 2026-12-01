using Fiesta.Bot.Agent;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Routes price the walk through stronger mobs' spawns (client data is BYO: skipped without it).</summary>
public class RouteHazardTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";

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
