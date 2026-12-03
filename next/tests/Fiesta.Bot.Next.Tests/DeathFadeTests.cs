using Fiesta.Bot.Agent;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A type's deaths fade with time since the last one counted against it: counted whole for the rest of the level,
/// L1Mage's goblin deaths priced its whole level band a loss and it ground lv-35 mobs at 17 exp a kill for 1.5 h without
/// dying once (EldCem01 13:45-15:17).</summary>
public class DeathFadeTests
{
    [Fact]
    public void A_death_halves_its_weight_every_half_life()
    {
        using var t = new TestBot();
        t.Tick();
        var econ = new Fiesta.Bot.Api.EconModule(t.Ctx);
        Assert.Equal(1, econ.DeathFade(47, 1800));                 // no death: whole
        Assert.True(econ.DiedHunting(47));
        Assert.InRange(econ.DeathFade(47, 1800), 0.99, 1.0);       // just now: whole
        t.Clock.NowMs += 1_800_000; t.Tick();
        Assert.InRange(econ.DeathFade(47, 1800), 0.49, 0.51);      // one half-life on
        t.Clock.NowMs += 3_600_000; t.Tick();
        Assert.InRange(econ.DeathFade(47, 1800), 0.12, 0.13);      // three
    }

    [Fact]
    public void A_death_saved_without_its_time_fades_from_the_load()
    {
        var e = new Economy();
        e.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [47] = [10, 1, 0, 1000, 2],   // two deaths, no time kept
            [48] = [10, 1, 0, 1000, 0],   // none
        }), 0, 5_000_000);
        Assert.Equal(5_000_000, e.Mob(47).LastDeathAt);
        Assert.Equal(0, e.Mob(48).LastDeathAt);
    }
}
