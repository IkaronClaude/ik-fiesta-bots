using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Travel routes bend round the sight circles of mobs that would pick us.</summary>
public class SightAvoidTests
{
    // 400 x 400 tiles (2500 u) of open ground
    private static NavMesh Open() => NavMesh.Build(BlockLayer.FromBits("open", 400, 400, (_, _) => false));

    private static double Closest(PathResult r, double fx, double fy, double cx, double cy)
    {
        double best = double.MaxValue, ax = fx, ay = fy;
        foreach (var (bx, by) in r.Waypoints)
        {
            double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
            var t = l2 <= 0 ? 0 : Math.Clamp(((cx - ax) * dx + (cy - ay) * dy) / l2, 0, 1);
            best = Math.Min(best, Math.Sqrt(Math.Pow(cx - (ax + t * dx), 2) + Math.Pow(cy - (ay + t * dy), 2)));
            ax = bx; ay = by;
        }
        return best;
    }

    [Fact]
    public void A_circle_on_the_straight_line_is_walked_round()
    {
        var mesh = Open();
        var plain = PathSearch.Find(mesh, 200, 1250, 2300, 1250);
        Assert.True(Closest(plain, 200, 1250, 1250, 1250) < 5);   // the plain walk crosses the mob's spot
        var r = PathSearch.FindAvoiding(mesh, 200, 1250, 2300, 1250, null, [new PathAvoid(1250, 1250, 300, 2)]);
        Assert.Equal(PathStatus.Ready, r.Status);
        Assert.False(r.Partial);
        Assert.True(Closest(r, 200, 1250, 1250, 1250) >= 300, "the route still enters the sight circle");
        Assert.True(r.Length <= plain.Length * PathSearch.AvoidDetour + 200);
        var (ex, ey) = r.Waypoints[^1];
        Assert.Equal(2300u, ex); Assert.Equal(1250u, ey);
    }

    /// <summary>A swarm (overlapping sight circles across the route) is gone round as one, not circle by circle: a bend
    /// beside its first circle lands in the next one (operator: 'we still run straight through even though there's a
    /// clean, mob-free path right next to it').</summary>
    [Fact]
    public void A_swarm_across_the_route_is_walked_round_as_one()
    {
        var mesh = Open();
        var swarm = new List<PathAvoid>();
        foreach (var (x, y) in new[] { (1100, 1000), (1250, 1100), (1150, 1250), (1300, 1300), (1200, 1450), (1350, 1500), (1250, 1600), (1050, 1350) })
            swarm.Add(new PathAvoid(x, y, 220, 1));
        var r = PathSearch.FindAvoiding(mesh, 200, 1250, 2300, 1250, null, swarm);
        Assert.Equal(PathStatus.Ready, r.Status);
        foreach (var c in swarm)
            Assert.True(Closest(r, 200, 1250, c.X, c.Y) >= c.R, $"the route enters the swarm's circle at ({c.X},{c.Y}): {r.Note}");
    }

    [Fact]
    public void A_circle_holding_the_goal_or_a_detour_too_long_keeps_the_plain_path()
    {
        var mesh = Open();
        var plain = PathSearch.Find(mesh, 200, 1250, 2300, 1250);
        var atGoal = PathSearch.FindAvoiding(mesh, 200, 1250, 2300, 1250, null, [new PathAvoid(2250, 1250, 200, 1)]);
        Assert.Equal(plain.Length, atGoal.Length, 3);
        // a wall of sight across the whole map: no bend clears it within the detour budget
        var wall = PathSearch.FindAvoiding(mesh, 200, 1250, 2300, 1250, null, [new PathAvoid(1250, 1250, 2400, 1)]);
        Assert.Equal(PathStatus.Ready, wall.Status);
    }
}
