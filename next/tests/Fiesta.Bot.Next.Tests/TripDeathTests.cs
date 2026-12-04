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

    /// <summary>A flight that sheds a trip's train cancels its TRAVEL; a death at the end of that flight is still a trip death.
    /// Counted as off the trip, L1Archer's 84 deaths left every type at 0 trip deaths and its routes through lv-58 areas priced
    /// no death (Urg 16:55:25, EldPri01 17:25:31).</summary>
    [Fact]
    public void A_death_in_a_flight_that_cancelled_the_trip_is_a_trip_death()
    {
        using var t = new TestBot();
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 50), y: (uint)py);
        t.Tick();
        var trip = t.Ctx.Actions.Begin(ActionKind.Travel, 50, 0, 0, 600000);
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 50, b: 10);
        t.Clock.NowMs += 300; t.Tick();
        t.Ctx.Actions.Cancel(trip);   // the flight sheds the train
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.Damage, h: 2000, h2: t.Ctx.World.Self.Handle, a: 50, b: 10);
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.DeadMenu, a: 180);
        t.Clock.NowMs += 300; t.Tick();
        Assert.Equal(1, t.Ctx.World.Economy.Mob(1).TripDeaths);
    }

    /// <summary>A flight that left the trip to shed a train costs the trip that time, charged to the types chasing us, though
    /// none hit us: riding on past them was free and L1Cleric's CemDn01 corridor, trains of up to 14 and 4.5 min to get out,
    /// read as a free road (18:35:35-18:40:13).</summary>
    [Fact]
    public void A_flight_shedding_a_train_off_a_trip_costs_the_trip_that_time()
    {
        using var t = new TestBot();
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 400), y: (uint)py);
        t.Tick();
        var trip = t.Ctx.Actions.Begin(ActionKind.Travel, 50, 0, 0, 600000);
        t.Clock.NowMs += 300; t.Tick();
        t.Ev(InboundKind.EntityMoved, h: 2000, h2: 1, a: (long)(px + 400), b: (long)py, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);   // it runs at us
        t.Clock.NowMs += 300; t.Tick();
        t.Ctx.Actions.Cancel(trip);   // the flight sheds the train
        for (var i = 0; i < 6; i++)
        {
            t.Ev(InboundKind.EntityMoved, h: 2000, h2: 1, a: (long)(px + 200), b: (long)py, x: (uint)(px + 6), y: (uint)(py - 4), c: 138);
            t.Clock.NowMs += 300; t.Tick();
        }
        Assert.True(t.Ctx.World.Economy.Mob(1).TripFightMs >= 1000, $"trip time lost to the train: {t.Ctx.World.Economy.Mob(1).TripFightMs} ms");
        // ... and that flight is counted once, as one flight off a trip, to the type that chased
        Assert.Equal(1, t.Ctx.World.Economy.Mob(1).TripFlights);
    }

    /// <summary>Flights off trips price a route before any death: L1Joker fled 13 times in CemDn01's corridor, the route read
    /// 0.00 deaths per pass, and the next pass killed it (2026-12-03 00:57).</summary>
    [Fact]
    public void A_types_trip_flights_price_a_route_through_it_before_any_death()
    {
        using var t = new TestBot();
        t.Tick(2);
        var area = new SpawnArea(1, t.Ctx.World.Map.MapId, 5000, 5000, 200, 200);
        // 13 flights, no death, 2,000 u walked in its areas
        var rec = new long[20]; rec[5] = 5000; rec[6] = 2000; rec[19] = 13;
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [1] = rec }), 0, 0);
        var risk = t.Ctx.World.Economy.TripFlightRisk();
        Assert.Equal(1.0 / (13 + Economy.FlightRiskPrior), risk, 9);
        Assert.Equal(13 * risk / (2000 + TravelProcedure.TripStretchPrior), TravelProcedure.TripDeathRate(t.Ctx, area), 9);
    }

    /// <summary>A type that held us in place prices a ride through its areas as its roots in deaths: Nox's entangle held
    /// NextA among nine lv-61-69 mobs twice, both deaths, and the route read 0.05 deaths per pass. At any level that still
    /// turns on us (a lv-64 Nox read nothing to NextA at lv 64 and killed it again, 23:07:26); not once it ignores us.</summary>
    [Fact]
    public void A_type_that_rooted_us_prices_a_ride_as_its_roots_while_it_still_turns_on_us()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var data = new ClientData(res);
        using var t = new TestBot(data);
        t.Tick(2);
        t.Ctx.World.Self.Seed("Fighter", 1, 1, 51);
        var lv = t.Ctx.World.Self.Level;
        int above = -1, below = -1, ignores = -1;
        for (var id = 1; id < 20000 && (above < 0 || below < 0 || ignores < 0); id++)
        {
            if (data.Mob(id) is not { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } m) continue;
            if (above < 0 && m.Level >= lv + 3 && m.Level <= lv + 8) above = id;
            if (below < 0 && m.Level >= lv - 3 && m.Level < lv) below = id;
            if (ignores < 0 && m.Level >= 1 && !TravelProcedure.StillFights(m.Level, lv)) ignores = id;
        }
        Assert.True(above >= 0 && below >= 0 && ignores >= 0, "test data: a type above, one just below and one far below the test bot");
        var rec = new long[25]; rec[6] = 10000; rec[15] = 2; rec[24] = 2;   // 10,000 u ridden through its areas, held us twice on trips
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(),
            new Dictionary<int, long[]> { [above] = rec, [below] = (long[])rec.Clone(), [ignores] = (long[])rec.Clone() }), 0, 0);
        t.Clock.NowMs += 50; t.Tick();
        Assert.Equal(2.0 / (10000 + TravelProcedure.TripStretchPrior),
            TravelProcedure.TripDeathRate(t.Ctx, new SpawnArea(above, t.Ctx.World.Map.MapId, 5000, 5000, 200, 200)), 9);
        Assert.Equal(2.0 / (10000 + TravelProcedure.TripStretchPrior),
            TravelProcedure.TripDeathRate(t.Ctx, new SpawnArea(below, t.Ctx.World.Map.MapId, 5000, 5000, 200, 200)), 9);
        Assert.Equal(0, TravelProcedure.TripDeathRate(t.Ctx, new SpawnArea(ignores, t.Ctx.World.Map.MapId, 5000, 5000, 200, 200)));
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

    /// <summary>A type above us never died to is priced by what our trips through types at least as far above did: L1Archer
    /// (lv 51) rode through Urg's lv-63 OrcHunters at '0.00 deaths per pass' and died (16:55:25).</summary>
    [Fact]
    public void A_type_never_died_to_far_above_us_is_priced_by_the_trips_through_types_as_far_above()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";   // client data is BYO: skipped without it
        if (!Directory.Exists(res)) return;
        var data = new ClientData(res);
        using var t = new TestBot(data);
        t.Tick(2);
        t.Ctx.World.Self.Seed("Archer", 1, 1, 51);
        var lv = t.Ctx.World.Self.Level;
        // two client mob types well above us: the one never died to, and one at least as far above that killed us on trips
        int unmet = -1, killer = -1;
        for (var id = 1; id < 20000 && killer < 0; id++)
        {
            if (data.Mob(id) is not { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } m || m.Level < lv + 5 || m.Level > lv + 15) continue;
            if (unmet < 0) unmet = id;
            else if (m.Level >= data.Mob(unmet)!.Level) killer = id;
        }
        Assert.True(unmet >= 0 && killer >= 0, "test data: two mob types 5-15 levels above the test bot");
        var area = new SpawnArea(unmet, t.Ctx.World.Map.MapId, 5000, 5000, 200, 200);
        Assert.Equal(0, TravelProcedure.TripDeathRate(t.Ctx, area));
        var rec = new long[15]; rec[6] = 3000; rec[14] = 2;   // 2 trip deaths over 3,000 u walked in its areas
        t.Ctx.World.Economy.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]> { [killer] = rec }), 0, 0);
        t.Clock.NowMs += 50; t.Tick();
        // the pool's rate carried over one prior stretch: (0 + pool * prior) / (0 + prior) = the pool's rate
        var pool = 2.0 / (3000 + TravelProcedure.TripStretchPrior);
        Assert.Equal(pool, TravelProcedure.TripDeathRate(t.Ctx, area), 9);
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
