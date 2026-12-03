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
