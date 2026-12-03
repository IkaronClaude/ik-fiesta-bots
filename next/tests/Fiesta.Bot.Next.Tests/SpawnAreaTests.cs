using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A spawn area's reach from its centre is its longer half-side: a strip's mobs spawn along its length, and a work
/// zone sized by the shorter side covered its middle only (GoldCave's Wd_Pinky strip, 212 x 1027 u: zone r 150, NextA rode
/// back to the empty centre after every fight up the strip, 10:11-10:12).</summary>
public class SpawnAreaTests
{
    [Fact]
    public void A_strips_reach_is_its_length_not_its_width()
    {
        Assert.Equal(513.5, new SpawnArea(154, 1, 9389, 8952, 106, 513.5).Extent);
        Assert.Equal(512, new SpawnArea(154, 1, 8570, 8788, 512, 512).Extent);
    }
}
