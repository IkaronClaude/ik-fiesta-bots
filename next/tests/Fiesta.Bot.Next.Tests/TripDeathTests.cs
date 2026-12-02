using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A death on a trip counts against the types that were hitting us, and routes price a walk through their areas by
/// it (L1Sentinel died in EldPriDn01's corridor of lv-61 MiniJewelKeepers on its way to quest 439, 11:01:38; routes priced its
/// fights there in seconds only).</summary>
public class TripDeathTests
{
    [Fact]
    public void A_death_on_a_trip_is_a_trip_death_of_the_types_that_hit_us()
    {
        using var t = new TestBot();
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 50), y: (uint)py);
        t.Tick();
        t.Ctx.Actions.Begin(ActionKind.Travel, 50, 0, 0, 600000);   // a trip under way
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 50, b: 10);
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Clock.NowMs += 300; t.Tick();
        Assert.Equal(1, t.Ctx.World.Economy.Mob(1).TripDeaths);
    }

    [Fact]
    public void A_death_off_a_trip_is_not_a_trip_death()
    {
        using var t = new TestBot();
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 50), y: (uint)py);
        t.Tick();
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 50, b: 10);
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Clock.NowMs += 300; t.Tick();
        Assert.Equal(0, t.Ctx.World.Economy.Mob(1).TripDeaths);
    }

    [Fact]
    public void A_types_trip_deaths_over_its_walked_stretch_price_a_route_through_it()
    {
        using var t = new TestBot();
        t.Tick(2);
        var area = new SpawnArea(1, t.Ctx.World.Map.MapId, 5000, 5000, 200, 200);
        Assert.Equal(0, TravelProcedure.TripDeathRate(t.Ctx, area));
        // two trip deaths over 2,000 u walked inside its areas
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(),
            new Dictionary<int, long[]> { [1] = [0, 0, 0, 0, 2, 5000, 2000, 0, 0, 0, 0, 0, 0, 0, 2] }), 0, 0);
        Assert.Equal(2.0 / (2000 + TravelProcedure.TripStretchPrior), TravelProcedure.TripDeathRate(t.Ctx, area), 9);
    }
}
