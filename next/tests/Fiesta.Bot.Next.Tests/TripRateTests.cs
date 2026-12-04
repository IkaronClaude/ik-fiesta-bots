using Fiesta.Bot.Agent;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A type's trip deaths count while it still notices us (game rule: ignores a player MORE than 10 levels above it)
/// and fade with time, not with the level gap: faded to 0 at exactly 10 below, L1Cleric's (lv 63) two trip deaths to lv-53
/// D_VampireBats - which hit it in a train of 13 - priced PriDn01 at 0.05 deaths a pass; it died there (16:17:06).</summary>
public class TripRateTests
{
    private static Economy.MobCost Record() => new() { TripDeaths = 2, TripStretch = 18256, TripFlights = 2 };

    [Fact]
    public void A_type_ten_levels_below_still_prices_its_trip_deaths_and_eleven_below_does_not()
    {
        var at10 = TravelProcedure.TripDeathRateOf(Record(), 53, 63, 0, 0.3);
        var at11 = TravelProcedure.TripDeathRateOf(Record(), 52, 63, 0, 0.3);
        var level = TravelProcedure.TripDeathRateOf(Record(), 63, 63, 0, 0.3);
        Assert.True(at10 > 0, "exactly 10 below it still turns on us");
        Assert.Equal(level, at10, 9);   // the record, not the gap, says how deadly it is
        Assert.Equal(0, at11);
        Assert.True(TravelProcedure.StillFights(53, 63));
        Assert.False(TravelProcedure.StillFights(52, 63));
    }

    /// <summary>A hold (root, stun) prices a route through the type at our level too, and a teammate's counts once: EldPriDn01's
    /// lv-64 Nox read nothing to NextA (lv 64) and rooted it among 8 to its death (23:07:26).</summary>
    [Fact]
    public void A_type_that_held_us_or_a_teammate_prices_its_route_at_our_level()
    {
        var held = new Economy.MobCost { Roots = 2, TripRoots = 2, TripStretch = 18256 };
        Assert.True(TravelProcedure.TripDeathRateOf(held, 64, 64, 0, 0) > 0, "our own holds at our level");
        // ... holds taken in our own fights (not on a trip) are no ride's risk: L1Sentinel3's grind Pixies (2026-12-04)
        Assert.Equal(0, TravelProcedure.TripDeathRateOf(new Economy.MobCost { Roots = 44, TripStretch = 277369 }, 60, 65, 0, 0));
        Assert.True(TravelProcedure.TripDeathRateOf(new Economy.MobCost { TripStretch = 18256 }, 64, 64, 0, 0, 1, teamRoots: 1) > 0,
            "a teammate's hold");
        Assert.Equal(0, TravelProcedure.TripDeathRateOf(new Economy.MobCost { TripStretch = 18256 }, 64, 64, 0, 0));
    }

    [Fact]
    public void Trip_deaths_fade_with_time()
    {
        var fresh = TravelProcedure.TripDeathRateOf(Record(), 53, 63, 0, 0, 1);
        var old = TravelProcedure.TripDeathRateOf(Record(), 53, 63, 0, 0, Economy.FadeOf(1_000, 1_000 + 4 * 7_200_000L, 7_200_000));
        Assert.True(old < fresh * 0.1, $"four half-lives on: {old} vs {fresh}");
    }
}
