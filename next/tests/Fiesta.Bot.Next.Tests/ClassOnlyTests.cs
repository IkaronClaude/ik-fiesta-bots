using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A class's own book leaves other classes out (client data is BYO: skipped without it).</summary>
public class ClassOnlyTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";

    [Fact]
    public void Devastate_book_is_for_a_class_and_not_for_every_class()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var book = d.Item(4900)!;                   // Devastate [01] (GreatSwing01)
        Assert.True(d.ClassRestricted(book.UseClass));
        var potion = d.Item(3500)!;                 // HP Potion (Tier 1): every class
        Assert.False(d.ClassRestricted(potion.UseClass));
        Assert.Equal((5, 5, 5, 5), d.Skill(200)!.EmpowerMax);   // Devastate [01]: 5 in each category
        Assert.Equal(14000, d.Skill(200)!.CooldownMs(5));        // 20 s less 6000 at 5 cool-time points
        Assert.Equal(20000, d.Skill(200)!.CooldownMs(0));
        Assert.Equal(5000, d.Skill(200)!.StunKeepMs);            // StaBattleBlowStun at strength 1: SubAbState KeepTime
        Assert.Equal(8000, d.Skill(200)!.StunMs(5));             // + 3000 at 5 keep-time points
    }
}
