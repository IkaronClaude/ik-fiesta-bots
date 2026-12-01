using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A class's own book leaves other classes out (client data is BYO: skipped without it).</summary>
public class ClassOnlyTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";

    /// <summary>A shop's known list judged as a skill master: the EldGbl02 master's Lacerate [03] (lv 29) is a book for a
    /// lv-29 Joker that lacks it; the RouVal01 master's ranks 1-2 are nothing once learned; an unseen list is -1 (L1Joker
    /// four skills behind while the book stood in a known list, 19:07-19:50).</summary>
    [Fact]
    public void A_known_master_list_says_whether_it_holds_a_book_for_us()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        using var t = new TestBot(d);
        t.Tick(2);
        t.Ctx.World.Self.Seed("Joker", 22, 21, 29);   // the promoted Joker (L1Joker live)
        if (t.Ctx.Knowledge is not KnowledgeStore ks) return;
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        int lac1 = 19420, lac2 = 19421, lac3 = 19422;              // Lacerate [01] [02] [03] (NorthTear01-03)
        Assert.Equal(-1, items.ShopBookPrice(157));
        ks.ShopOpened(157, "RouVal01", 0, 0); ks.ShopSells(157, lac1); ks.ShopSells(157, lac2);
        ks.ShopOpened(130, "EldGbl02", 0, 0); ks.ShopSells(130, lac3);
        t.Ev(InboundKind.SkillLearned, a: items.TeachesSkill(lac1));
        t.Ev(InboundKind.SkillLearned, a: items.TeachesSkill(lac2));
        t.Tick();
        Assert.Equal(0, items.ShopBookPrice(157));
        Assert.Equal(d.Item(lac3)!.BuyPrice, items.ShopBookPrice(130));
        ks.ShopOpened(8651, "Eld", 0, 0); ks.ShopSells(8651, 20000); ks.ShopSells(8651, 29206);   // a recipe, Riding
        Assert.Equal(0, items.ShopBookPrice(8651));                // no fighting skill: nothing for a leveller (NextA 20:07)
        t.Ctx.World.Self.Seed("Joker", 22, 21, 28);                // a level short of the book
        Assert.Equal(0, items.ShopBookPrice(130));
    }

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
