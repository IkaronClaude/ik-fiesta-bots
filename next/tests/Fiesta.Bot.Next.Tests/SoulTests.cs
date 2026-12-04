using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Client data with a soul finisher (skill 2: DemandSoul 2, range 300).</summary>
public sealed class SoulData : IClientData
{
    private readonly TestData _t = new();
    public static readonly ActiveSkillRow Finisher = new(2, "TestFinish01", "Test Finish", 1, 300, 0, 1, 0, 1000, 0, 0, 5, 0, false, 0, 2, 0, 0, 0, 10, 20, 0, 0, "TestFinish", "-", "-", "-", "-") { DemandSoul = 2 };
    public MobInfoRow? Mob(int id) => _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => id == 2 ? Finisher : _t.Skill(id);
    public ItemInfoRow? Item(int id) => _t.Item(id);
    public MapInfoRow? Map(int id) => _t.Map(id);
    public MapInfoRow? Map(string mapName) => _t.Map(mapName);
    public QuestDef? Quest(int id) => _t.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>A soul finisher is usable only with enough of our souls on that very target (the game refuses it 0x0FD3
/// otherwise): L1Joker sent one 927 times in 51 s at a MiniPinky that held none (RouVal01 18:59-19:00).</summary>
public class SoulTests
{
    [Fact]
    public void A_soul_finisher_waits_for_our_souls_on_its_target()
    {
        using var t = new TestBot(new SoulData());
        t.Ev(InboundKind.SkillLearned, a: 2);
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: 5000, y: 5080);
        t.Tick();
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2000));    // no souls at all
        t.Ev(InboundKind.Souls, h: 2000, a: 1);
        t.Tick();
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2000));    // one of the two it needs
        t.Ev(InboundKind.Souls, h: 2000, a: 2);
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 2, 2000));
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2001));    // souls are on 2000, not on 2001
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2001));       // a skill demanding none is not held up
        t.Ev(InboundKind.Souls, h: -1, a: 0);                                   // lapsed (the game says so)
        t.Tick();
        Assert.Equal(CanUseReason.Souls, GameRules.CanUse(t.Ctx, 2, 2000));
    }

    [Fact]
    public void The_soul_packet_decodes_target_and_count()
    {
        var sink = new ListSink();
        new CombatDecoder().Decode(0x2453, new byte[] { 0x10, 0x27, 0x03 }, 0, default!, sink);
        new CombatDecoder().Decode(0x2453, new byte[] { 0xFF, 0xFF, 0x00 }, 0, default!, sink);
        Assert.Equal(InboundKind.Souls, sink.Events[0].Kind);
        Assert.Equal(10000, sink.Events[0].Handle);
        Assert.Equal(3, sink.Events[0].A);
        Assert.Equal(-1, sink.Events[1].Handle);
        Assert.Equal(0, sink.Events[1].A);
    }

    private sealed class ListSink : IEventSink
    {
        public readonly List<InboundEvent> Events = new();
        public bool TryWrite(in InboundEvent e) { Events.Add(e); return true; }
    }

}

/// <summary>An NPC whose menu answers with no shop is known as probed to every bot of the host (three L1 bots each
/// clicked the same ~40 Eld NPCs for 10 min, 19:40-19:50); a click nothing answered proves nothing.</summary>
public class NpcProbeTests
{
    [Fact]
    public void A_menu_with_no_shop_marks_the_npc_probed_for_everyone()
    {
        using var t = new TestBot();
        t.Tick(5);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 77, x: 5020, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 3001, a: (long)EntityKind.Npc, b: 78, x: 5030, y: 5000);
        t.Tick();
        var a = t.Ctx.Procedures.Start(new OpenShopProcedure(3000), ActionKind.OpenShop, 1, t.Ctx, 60000);
        t.Tick();
        t.Ev(InboundKind.NpcMenu, h: -1, a: 77);   // its menu, answered: then nothing
        t.Tick();
        t.Clock.NowMs += 6000; t.Tick(3);
        Assert.True(t.Ctx.Actions.Get(a).State == ActionState.Failed, $"state {t.Ctx.Actions.Get(a).State}, step {(t.Ctx.Procedures.Active.Count > 0 ? t.Ctx.Procedures.Active[0].Step : "-")}");
        Assert.True(t.Ctx.Knowledge.NpcProbed(77));
        Assert.Equal(0, t.Ctx.Knowledge.NpcRole(77));       // probed, and no role: not a shop
        // a click nothing answered: not known
        var b = t.Ctx.Procedures.Start(new OpenShopProcedure(3001), ActionKind.OpenShop, 1, t.Ctx, 60000);
        t.Tick();
        t.Clock.NowMs += 8000; t.Tick(3);
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(b).State);
        Assert.False(t.Ctx.Knowledge.NpcProbed(78));
        // ... a second silence from within reach (another try, any bot): the NPC has nothing behind it - known to all
        var c = t.Ctx.Procedures.Start(new OpenShopProcedure(3001), ActionKind.OpenShop, 1, t.Ctx, 60000);
        t.Tick();
        t.Clock.NowMs += 8000; t.Tick(3);
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(c).State);
        Assert.True(t.Ctx.Knowledge.NpcProbed(78));
        Assert.Equal(0, t.Ctx.Knowledge.NpcRole(78));
    }
}

/// <summary>A hand-in menu whose wrong answers loop back to it: only the answer that reaches DONE on its own counts.</summary>
public class QuestMenuAnswerTests
{
    // quest 430 (Lost Love 2) as the client's QuestData carries it: page 20206 asks, 1/2/4/5 show a page and come back
    private const string Q430 = @"[SCRIPT_START]
SAY 20202 NPC
ACCEPT
END
[SCRIPT_END]
SAY 20203 ME
SAY 20204 NPC
SAY 20205 ME

:MARK0
SAY 20206 NPC

"
        + @"IF RESULT == 1 GOTO MARK1
IF RESULT == 2 GOTO MARK2
IF RESULT == 3 GOTO MARK3
IF RESULT == 4 GOTO MARK4
IF RESULT == 5 GOTO MARK5
END

"
        + @":MARK1
SAY 20207 NPC
GOTO MARK0

:MARK2
SAY 20208 NPC
GOTO MARK0

:MARK3
SAY 20209 NPC
SAY 20212 ME

DONE

END

"
        + @":MARK4
SAY 20210 NPC
GOTO MARK0

:MARK5
SAY 20211 NPC
GOTO MARK0
";

    [Fact]
    public void A_menu_answer_that_loops_back_to_the_menu_is_not_the_way_out()
    {
        var a = QuestScripts.MenuAnswers(Q430);
        Assert.Equal(3u, a[20206]);
    }

    // quest 385 (Register License 2) as the client's QuestData carries it: its talk objective is the hand-in NPC, and
    // while the weapon title is not registered the NPC runs [SCRIPT_DOING] (page 224, the instructions) again
    private const string Q385 = @"[SCRIPT_START]
SAY 227 NPC
IF RESULT == 1 GOTO MARK1
END

:MARK1
ACCEPT
LINK
END
[SCRIPT_DOING]
SAY 224 NPC
IF RESULT == 1 GOTO WEAPONUP
END

:WEAPONUP
END
[SCRIPT_END]
SAY 225 NPC
SAY 226 ME
IF RESULT == 1 GOTO MARK1
END

:MARK1
DONE
END
";

    [Fact]
    public void A_page_of_the_in_progress_script_is_known_as_such()
    {
        Assert.True(QuestScripts.InDoing(Q385, 224));
        Assert.False(QuestScripts.InDoing(Q385, 227));   // the accept's page
        Assert.False(QuestScripts.InDoing(Q385, 225));   // the hand-in's page
        Assert.False(QuestScripts.InDoing(null, 224));
    }

    [Fact]
    public void A_talk_answered_in_progress_holds_the_quest_until_it_changes()
    {
        using var t = new TestBot();
        t.Tick(2);
        var log = t.Ctx.World.Quests;
        t.Ev(InboundKind.QuestProgress, a: 385, b: 6, c: 0); t.Tick();
        Assert.False(log.TalkStillUndone(385, 0));
        log.TalkedUndone(385, 0);
        Assert.True(log.TalkStillUndone(385, 0));
        t.Ev(InboundKind.QuestProgress, a: 385, b: 6, c: 0); t.Tick();   // the same state sent again: still undone
        Assert.True(log.TalkStillUndone(385, 0));
        Assert.False(log.TalkStillUndone(385, 7));                         // ... its items changed (one bought): not
        t.Ev(InboundKind.QuestProgress, a: 385, b: 8, c: 0); t.Tick();   // the quest moved on
        Assert.False(log.TalkStillUndone(385, 0));
        // a mark saved before items were kept holds until every item objective is met
        log.ImportTalkedUndone(new() { [386] = new long[] { 6, 0 } });
        t.Ev(InboundKind.QuestProgress, a: 386, b: 6, c: 0); t.Tick();
        Assert.True(log.TalkStillUndone(386, 12345));
        Assert.False(log.TalkStillUndone(386, 12345, itemsAllMet: true));
    }

    /// <summary>The hand-in's free-slot check is read from its script (Restless Nus: GET_PLAYER_EMPTY_INVENTORY VAR1, IF VAR1
    /// &lt; 2 GOTO the 'bag full' page).</summary>
    [Fact]
    public void A_hand_in_script_names_the_free_slots_it_needs()
    {
        const string restlessNus = "[SCRIPT_START]\nSAY 10172 NPC\nIF RESULT == 1 GOTO MARK1\nEND\n[SCRIPT_DOING]\nSAY 10179 NPC\nEND\n" +
            "[SCRIPT_END]\nSAY 10177 ME\nSAY 10178 NPC\n\nGET_PLAYER_EMPTY_INVENTORY VAR1\nIF VAR1 < 2 GOTO MARK100\n\nDONE\n\nEND\n\n:MARK100\nSAY 106 NPC\nEND";
        Assert.Equal(2, QuestScripts.HandinFreeSlots(restlessNus));
        Assert.Equal(0, QuestScripts.HandinFreeSlots("[SCRIPT_END]\nSAY 1 NPC\nDONE\nEND"));
        // the same check at the accept (a quest that hands an item out) is not the hand-in's
        Assert.Equal(0, QuestScripts.HandinFreeSlots("[SCRIPT_START]\nGET_PLAYER_EMPTY_INVENTORY VAR1\nIF VAR1 < 1 GOTO X\n[SCRIPT_END]\nDONE"));
        Assert.Equal(0, QuestScripts.HandinFreeSlots(null));
    }

    /// <summary>The in-progress talk outlives a restart: saved, restored into a fresh session before the login list, it
    /// holds the quest while the list brings it back unchanged (L1Cleric re-rode to Hopeless James 2 after every restart).</summary>
    [Fact]
    public void An_in_progress_talk_is_kept_across_a_restart()
    {
        Dictionary<int, long[]> saved;
        using (var t = new TestBot())
        {
            t.Tick(2);
            t.Ev(InboundKind.QuestProgress, a: 6, b: 6, c: 0); t.Tick();
            t.Ctx.World.Quests.TalkedUndone(6, 42);
            saved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, long[]>>(System.Text.Json.JsonSerializer.Serialize(t.Ctx.World.Quests.ExportTalkedUndone()))!;
        }
        using var t2 = new TestBot();
        t2.Ctx.World.Quests.ImportTalkedUndone(saved);
        t2.Tick(2);
        t2.Ev(InboundKind.QuestProgress, a: 6, b: 6, c: 0); t2.Tick();
        Assert.True(t2.Ctx.World.Quests.TalkStillUndone(6, 42), "restored: still undone while the quest is unchanged");
        t2.Ev(InboundKind.QuestProgress, a: 6, b: 8, c: 0); t2.Tick();
        Assert.False(t2.Ctx.World.Quests.TalkStillUndone(6, 42));
    }
}

