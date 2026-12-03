using Fiesta.Bot.Agent;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A mob type's exp is the server's: a type not killed at our level yet is priced from the types we kill at it, by
/// mob level (L1Archer, lv 63, read a lv-57 EldPri01 type at its average 427 exp a kill, 11:55).</summary>
public class ExpPriorTests
{
    [Fact]
    public void An_unknown_type_pays_like_the_known_types_nearest_its_level()
    {
        var e = new Economy();
        // [Kills, FightMs, Stones, Exp, Deaths, TripFightMs, TripStretch, Abandons, ExpLevel, LvKills, LvExp]
        e.Import(new Economy.Saved(-1, 0, new List<long[]>(), new Dictionary<int, long[]>
        {
            [1] = [20, 1, 0, 12000, 0, 0, 0, 0, 63, 20, 12000],   // lv 60: 600 a kill at our level 63
            [2] = [20, 1, 0, 4000, 0, 0, 0, 0, 63, 20, 4000],     // lv 56: 200 a kill
            [3] = [20, 1, 0, 20000, 0, 0, 0, 0, 62, 20, 20000],   // killed at another level: not counted
        }), 0, 0);
        (int, int) Info(int id) => id switch { 1 => (60, 1), 2 => (56, 1), 3 => (57, 1), _ => (0, 0) };
        var lv57 = e.ExpPrior(63, 57, 1, Info);
        Assert.InRange(lv57, 200, 300);            // nearest the lv-56 type
        Assert.InRange(e.ExpPrior(63, 60, 1, Info), 550, 600);
        Assert.Equal(-1, e.ExpPrior(64, 57, 1, Info));   // nothing killed at lv 64
    }
}
