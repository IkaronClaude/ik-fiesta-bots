using Fiesta.Bot.Agent;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Our combat measurements outlive a host restart: forgotten, the burst fought on priors after every deploy
/// (L1Mage refused every pull for 30 min after the restarts, 06:52-07:22).</summary>
public class CombatStatsTests
{
    [Fact]
    public void Measurements_round_trip_through_their_saved_form()
    {
        var a = new CombatStats();
        var swing = new RunningStat(); swing.Add(40); swing.Add(60);
        a.Swing = swing;
        var json = System.Text.Json.JsonSerializer.Serialize(a.Export());
        var b = new CombatStats();
        b.Import(System.Text.Json.JsonSerializer.Deserialize<CombatStats.Saved>(json)!);
        Assert.Equal(2, b.Swing.N);
        Assert.Equal(50, b.Swing.Mean, 6);
        Assert.Equal(a.Swing.Sd, b.Swing.Sd, 6);
    }

    [Fact]
    public void A_measurement_of_this_session_is_not_overwritten_by_a_saved_one()
    {
        var saved = new CombatStats();
        var old = new RunningStat(); old.Add(10);
        saved.Swing = old;
        var now = new CombatStats();
        var fresh = new RunningStat(); fresh.Add(90);
        now.Swing = fresh;
        now.Import(saved.Export());
        Assert.Equal(90, now.Swing.Mean, 6);
    }
    /// <summary>The heal over time's rate: HP gained while its states ran over their running time, a stone's or an item's
    /// heal in the moment left out, nothing until HotMinMs of it was seen.</summary>
    [Fact]
    public void Heal_over_time_rate()
    {
        var f = new CombatStats();
        f.HotStarted(4000);
        f.HotGained(225, 1000);
        Assert.Equal(0, f.HotRate);           // under HotMinMs
        f.HotStarted(12000);
        f.HotGained(225, 3000); f.HotGained(225, 5000); f.HotGained(225, 7000);
        Assert.Equal(900 / 16.0, f.HotRate, 3);
        f.LastItemAt = 20000;
        f.HotGained(5000, 20500);             // a potion's
        Assert.Equal(900 / 16.0, f.HotRate, 3);
    }
}
