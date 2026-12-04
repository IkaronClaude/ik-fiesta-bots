using Fiesta.Bot.Agent;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>The quests on offer are compared by value only for the first few (the planner's scan): the job change chain must
/// come first, whatever its reward exp. Sorted by exp alone, the level-60 job change (60100, 0 exp) sat behind 158 paying
/// quests and NextA reached 61 without ever being offered it (client data is BYO: skipped without it).</summary>
public class QuestAcceptTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";

    [Fact]
    public void The_job_change_chain_comes_first_among_acceptable_quests()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        using var t = new TestBot(d, a);
        t.Tick(2);
        t.Ctx.World.Self.Seed("Fighter", 2, 1, 61);   // CleverFighter (class 2) at level 61
        a.LearnNpc(143, d.Map("RouVal01")!.Id, 5000, 5000);   // its class master seen
        var ids = new Fiesta.Bot.Api.QuestsModule(t.Ctx).AcceptableIds();
        Assert.Contains(60100, ids);
        Assert.Equal(60100, ids[0]);
    }

    [Fact]
    public void The_quest_after_the_promotion_instance_is_part_of_the_chain()
    {
        // 'Over Time and Space 3' (60102, 0 exp) follows the instance quest (60101): left out of the chain it sorted behind
        // every paying quest once the instance was done; another class's chain stays out
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        using var t = new TestBot(d, a);
        t.Tick(2);
        t.Ctx.World.Self.Seed("Fighter", 2, 1, 61);
        var q = new Fiesta.Bot.Api.QuestsModule(t.Ctx);
        Assert.True(q.ScenarioChain(60100));
        Assert.True(q.ScenarioChain(60101));
        Assert.True(q.ScenarioChain(60102));
        Assert.False(q.ScenarioChain(60105));
    }

    /// <summary>A quest needing an item that no mob drops and no script of the quest hands over cannot be finished by
    /// hunting: L1Sentinel3 hunted mob 2022 for Fragrance Grass of Obey 2 (its one mob item had dropped) at '975 exp/s'
    /// while four field items stood open (2026-12-03 02:08-02:12). Milk Delivery 5's bottles come from its start script.</summary>
    [Fact]
    public void A_quest_item_no_mob_drops_and_no_script_gives_is_unsourced()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        Assert.Contains(3239, d.Quest(332)!.ScriptItems);              // CREATE_ITEM 3239 3 in its [SCRIPT_START]
        using var t = new TestBot(d);
        t.Tick(2);
        var q = new Fiesta.Bot.Api.QuestsModule(t.Ctx);
        Assert.Equal(0, q.Unsourced(332, true));                        // the giver hands the bottles over
        Assert.Equal(4, q.Unsourced(460, true));                        // 2600, 2601, 2602, 2619: no mob, no script
        var scenarios = 0;
        foreach (var jc in new[] { 60101, 60102, 60104, 60105 })          // the job change's instance quests: their instance
            if (d.Quest(jc) is { Scenario: >= 0 }) { scenarios++; Assert.Equal(0, q.Unsourced(jc, true)); }
        Assert.True(scenarios > 0);
    }

    /// <summary>A quest's open items that no mob drops but a shop we have read sells are bought: Forging Armor for Fighters
    /// (380) wants the Hide set the Eld smith sells and a Lix [2] (NextA held it unworked, 2026-12-04). Priced at the
    /// items' cen prices; any item no read shop sells for cen leaves the quest unbuyable.</summary>
    [Fact]
    public void A_quests_items_a_read_shop_sells_are_priced_to_buy()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        using var t = new TestBot(d);
        t.Tick(2);
        var q = new Fiesta.Bot.Api.QuestsModule(t.Ctx);
        var ks = (KnowledgeStore)t.Ctx.Knowledge;
        ks.ShopOpened(87, "Eld", 0, 0);
        foreach (var i in new[] { 8, 9, 10, 11 }) ks.ShopSells(87, i);
        Assert.Equal(-1, q.BuyCost(380).Cost);                          // the Lix [2]: no read shop sells it
        ks.ShopOpened(15046, "EldGbl02", 0, 0);
        ks.ShopSells(15046, 8012);
        var want = new[] { 8, 9, 10, 11, 8012 }.Sum(i => (long)d.Item(i)!.BuyPrice);
        var (cost, npc) = q.BuyCost(380);
        Assert.Equal(want, cost);
        Assert.Equal(87, npc);                                          // the seller of the first item still to buy
        ks.ShopCoinPriced(15046, 8012);                                 // sold for coins only: not a cen buy
        Assert.Equal(-1, q.BuyCost(380).Cost);
    }

    /// <summary>Every item objective counts toward readiness, the sixth too: Forging Armor for Fighters (380) - a talk, the
    /// Hide set, then a Lix [2] - read ready with the Hide set alone and NextA's hand-in got the 'not done' page (Eld
    /// 09:16:34).</summary>
    [Fact]
    public void A_quest_with_six_objectives_is_not_ready_without_its_sixth_item()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        Assert.True(d.Quest(380)!.Objectives.Count >= 6);
        using var t = new TestBot(d);
        t.Tick(2);
        t.Ev(Fiesta.Bot.Protocol.InboundKind.QuestDialog, a: 380, b: 6);                    // accepted
        t.Tick();
        var slot = 0;
        foreach (var i in new[] { 8, 9, 10, 11 }) t.Ev(Fiesta.Bot.Protocol.InboundKind.ItemCell, a: 9, b: slot++, c: i, x: 1);
        t.Tick();
        var q = new Fiesta.Bot.Api.QuestsModule(t.Ctx);
        Assert.False(q.Ready(380));                                     // the Lix [2] is missing
        // its hand-in talk answered 'not done' now: marked with the items as they are
        t.Ctx.World.Quests.TalkedUndone(380, QuestLog.QuestItemsMet(d.Quest(380), t.Ctx.World.Bag));
        t.Ev(Fiesta.Bot.Protocol.InboundKind.ItemCell, a: 9, b: slot, c: 8012, x: 1);
        t.Tick();
        Assert.True(q.Ready(380));                                      // the Lix bought since: the mark no longer holds
    }

    /// <summary>A quest give-up's answer is logged, a refusal said so: L1Archer's board prune said 'giving up quest 118'
    /// while the drop was refused (code 0x0B49) and the quest stayed in its log (2026-12-03 01:14:53).</summary>
    [Fact]
    public void A_refused_quest_give_up_is_logged_and_keeps_the_quest()
    {
        using var t = new TestBot();
        t.Ctx.Learners.Add(new QuestGiveUpLog());
        t.Tick(2);
        t.Ev(Fiesta.Bot.Protocol.InboundKind.QuestAck, a: 0x4408, b: 0x0B49, c: 118);
        t.Tick();
        t.Ev(Fiesta.Bot.Protocol.InboundKind.QuestAck, a: 0x4408, b: 0x0B41, c: 118);
        t.Tick();
        var buf = new Fiesta.Bot.Services.Logging.LogEntry[200];
        var n = t.Ctx.Log.Ring.Read(Fiesta.Bot.Services.Logging.LogLevel.Trace, null, 0, long.MaxValue, buf);
        var lines = buf.Take(n).Select(e => Fiesta.Bot.Services.Logging.LogRenderer.Render(e)).Where(x => x.Contains("give-up: quest 118")).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Contains("REFUSED (code 0x0B49)", lines[0]);
        Assert.Contains("dropped from the log", lines[1]);
    }

    /// <summary>The mob types of a dungeon (MapInfo InSide) are told from the field's: the strength prior of an unmeasured
    /// dungeon mob comes from measured dungeon mobs (Burst.LevelPrior) - PriDn01's D_ mobs hit like field mobs well above them.</summary>
    [Fact]
    public void A_dungeon_mob_type_is_indoor_and_its_field_namesake_is_not()
    {
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        var a = new WorldAtlas(Res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        using var t = new TestBot(d, a);
        t.Tick(2);
        Assert.True(Fiesta.Bot.Api.Burst.Indoor(t.Ctx, 4024));    // D_Prisoner (PriDn01)
        Assert.True(Fiesta.Bot.Api.Burst.Indoor(t.Ctx, 4022));    // D_Harkan
        Assert.False(Fiesta.Bot.Api.Burst.Indoor(t.Ctx, 55));     // Prisoner (EldPri01)
    }

    [Fact]
    public void A_quest_whose_talk_while_active_runs_an_instance_has_that_scenario()
    {
        // 'Over Time and Space 3' enters its instance from [SCRIPT_DOING] only (the start script has none)
        if (!Directory.Exists(Res)) return;
        var d = new ClientData(Res);
        Assert.Equal(12, d.Quest(60101)!.Scenario);
        Assert.True(d.Quest(60102)!.Scenario >= 0);
        Assert.Equal(-1, d.Quest(60100)!.Scenario);
    }
}
