using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>The team's work spots: a bot sees the teammates at work on a spawn it is pricing (they split its mobs: L1Joker
/// and L1Mage ground one EldCem01 CemWolf spot and logged one kill in the same millisecond, 13:22).</summary>
public class TeamWorkTests
{
    [Fact]
    public void Teammates_at_work_on_the_spot_are_counted_others_not()
    {
        var b = new TeamBoard { WorkTtlMs = 1000 };
        b.WorkAt("A", "EldCem01", 3763, 1486, 888, 349, 0);
        b.WorkAt("B", "EldCem01", 9000, 9000, 300, 349, 0);   // the same map, far off
        b.WorkAt("C", "EldGbl02", 3763, 1486, 888, 349, 0);   // another map
        Assert.Equal(1, b.WorkersNear("Me", "EldCem01", 3800, 1500, 0, 10));
        Assert.Equal(0, b.WorkersNear("A", "EldCem01", 3800, 1500, 0, 10));     // not ourselves
        Assert.Equal(1, b.WorkersNear("Me", "EldCem01", 8500, 9000, 300, 10));  // zones that reach each other
        Assert.Equal(0, b.WorkersNear("Me", "EldCem01", 3800, 1500, 0, 2000));  // said too long ago
        b.WorkDone("A");
        Assert.Equal(0, b.WorkersNear("Me", "EldCem01", 3800, 1500, 0, 10));
    }
}
