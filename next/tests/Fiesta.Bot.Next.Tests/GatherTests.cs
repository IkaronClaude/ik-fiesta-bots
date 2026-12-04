using Fiesta.Bot.Agent;
using Fiesta.Bot.Api;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Gathering a node (herb, ore, wood) as the real client does it (capture AggroAndHerbs, the client's
/// GatheringTask): target it, STOP where we stand, GATHERSTART_REQ {objhandle}; the game answers GATHERSTART_ACK {picker,
/// object, err 0x0B01} and, the gather bar left alone, ends it ~4 s later with GATHERCOMPLETE_ACK {err 0x0B01, object} - the
/// node then drops its items on the ground. Quests whose items come from nodes were never worked: 43 % of the fleet's
/// active quests (2026-12-04).</summary>
public class GatherTests
{
    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    [Fact]
    public void The_gather_acks_decode_as_the_capture_sent_them()
    {
        var sink = new Sink();
        var d = new ItemDecoder();
        d.Decode(0x202E, new byte[] { 0xff, 0xff, 0x39, 0x1f, 0x01, 0x0b }, 0, default!, sink);
        d.Decode(0x2033, new byte[] { 0x01, 0x0b, 0x39, 0x1f }, 0, default!, sink);
        Assert.Equal(InboundKind.GatherStartAck, sink.E[0].Kind);
        Assert.Equal(0x0B01, sink.E[0].A); Assert.Equal(0x1F39, sink.E[0].Handle); Assert.Equal(0xFFFF, sink.E[0].B);
        Assert.Equal(InboundKind.GatherCompleteAck, sink.E[1].Kind);
        Assert.Equal(0x0B01, sink.E[1].A); Assert.Equal(0x1F39, sink.E[1].Handle);
    }

    [Fact]
    public void Gather_kinds_skills_and_tools_come_from_the_client_data()
    {
        // the client's MapMobTypeToGatherType: MT_MINE 8 / MT_BOX_MINE 22 mining, MT_HERB 9 / MT_BOX_HERB 21 herbing, MT_WOOD 10
        Assert.Equal(1, GameRules.GatherKind(8)); Assert.Equal(0, GameRules.GatherKind(9)); Assert.Equal(2, GameRules.GatherKind(10));
        Assert.Equal(0, GameRules.GatherKind(21)); Assert.Equal(1, GameRules.GatherKind(22)); Assert.Equal(-1, GameRules.GatherKind(3));
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var d = new Fiesta.Bot.Services.ClientData(res);
        var herb = d.Gather(0)!.Value; var mine = d.Gather(1)!.Value;
        Assert.Equal(29000, herb.Skill); Assert.Empty(herb.Tools);           // Herbalism, no tool
        Assert.Equal(29001, mine.Skill);                                       // Mining, a pickaxe in the bag
        Assert.Contains(mine.Tools, t => d.Item(t)!.InxName == "Pickaxe");
    }

    /// <summary>The client counts Herbing and WoodCutting as learned whoever we are (Skill::IsLearnProdSkill): herbs,
    /// mushrooms and wood need no skill (operator 2026-12-04); Mining still needs its skill learned.</summary>
    [Fact]
    public void Herbing_and_woodcutting_need_no_learned_skill()
    {
        using var t = new TestBot(new ProdSkillData());
        t.Tick(2);
        Assert.True(GameRules.ProdSkillLearned(t.Ctx, 29000));
        Assert.True(GameRules.ProdSkillLearned(t.Ctx, 29002));
        Assert.False(GameRules.ProdSkillLearned(t.Ctx, 29001));
        t.Ev(InboundKind.SkillLearned, a: 29001);
        t.Tick();
        Assert.True(GameRules.ProdSkillLearned(t.Ctx, 29001));
    }

    [Fact]
    public void A_gather_targets_stops_starts_and_is_done_when_the_game_ends_it()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.EntityAppeared, h: 7993, a: (long)EntityKind.Mob, b: 1, x: 5040, y: 5000);
        t.Tick();
        t.Sent.Clear();
        var act = new ActModule(t.Ctx);
        var a = act.Gather(7993);
        Assert.True(a > 0);
        t.Tick();
        Assert.Equal(new ushort[] { IntentEncoder.OpTarget, IntentEncoder.OpStop, IntentEncoder.OpGatherStart }, t.Sent.Where(o => o is IntentEncoder.OpTarget or IntentEncoder.OpStop or IntentEncoder.OpGatherStart).ToArray());
        t.Ev(InboundKind.GatherStartAck, h: 7993, a: 0x0B01, b: 0xFFFF); t.Tick();
        Assert.True(t.Ctx.Actions.Get(new ActionId(a)).Pending);                     // started: the game has not ended it yet
        Assert.Contains(IntentEncoder.OpGatherComplete, t.Sent);                      // ... and the gather bar is pressed at once
        t.Ev(InboundKind.GatherCompleteAck, h: 7993, a: 0x0B01); t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(new ActionId(a)).State);

        // a start the game refuses (no gather skill, a tool missing, out of reach) is the action's refusal, with its code
        var b = act.Gather(7993);
        t.Tick();
        t.Sent.Clear();
        t.Ev(InboundKind.GatherStartAck, h: 7993, a: 0x0B02, b: 0xFFFF); t.Tick();
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(new ActionId(b)).State);
        Assert.DoesNotContain(IntentEncoder.OpGatherComplete, t.Sent);                // (nothing to end)
    }
}

/// <summary>What drops what, learned from the ground items we see (DROPEDITEM names the mob it fell from): an item no quest
/// row ties to a mob is sourced by the type seen dropping it, at the rate seen (deaths seen over its drops seen).</summary>
public class DropLearningTests
{
    [Fact]
    public void A_seen_dropper_sources_an_item_and_its_rate_is_deaths_over_drops()
    {
        using var t = new TestBot();
        t.Ctx.World.Knowledge = t.Ctx.Knowledge;
        t.Tick(2);
        var q = new QuestsModule(t.Ctx);
        Assert.Equal(-1, q.DropperOf(3048).Mob);
        for (var i = 0; i < 6; i++)
        {
            var h = 3000 + i;
            t.Ev(InboundKind.EntityAppeared, h: h, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Tick();
            t.Ev(InboundKind.EntityDied, h: h, h2: -1); t.Tick();
            if (i % 3 == 0)   // two of the six drop it
            {
                t.Ev(InboundKind.EntityAppeared, h: 4000 + i, h2: h, a: (long)EntityKind.Drop, b: 3048, x: 5050, y: 5000);
                t.Tick();
            }
        }
        var (mob, kpi) = q.DropperOf(3048);
        Assert.Equal(1, mob);
        Assert.Equal(3.0, kpi, 3);                                      // 6 deaths seen / 2 drops
        var ks = (Fiesta.Bot.Services.KnowledgeStore)t.Ctx.Knowledge;
        var json = ks.ExportDrops();
        var ks2 = new Fiesta.Bot.Services.KnowledgeStore(); ks2.ImportDrops(json);
        Assert.Equal(6, ks2.DeathsSeen(1));
        Assert.Contains(ks2.DroppersOf(3048), x => x.Mob == 1 && x.Count == 2);
    }
}

/// <summary>A gather node we can gather sources an item like a mob that drops it (its gathers per item from what was seen),
/// and its 'kill' time is its gather skill's cast time by the client data: quests wanting herbs, wood or ore stood unscored
/// 'needs item(s) no mob drops' although the bots had learned which nodes yield them. Client data is BYO: skipped without it.</summary>
public class GatherSourceTests
{
    [Fact]
    public void A_herb_node_sources_an_item_and_takes_its_gather_skills_cast_time()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var d = new Fiesta.Bot.Services.ClientData(res);
        const int herbNode = 5016;   // a herb node type (a gather type the client maps to herbing)
        Assert.Equal(0, GameRules.GatherKind(d.Mob(herbNode)!.Type));
        using var t = new TestBot(d);
        t.Tick(2);
        var ks = (Fiesta.Bot.Services.KnowledgeStore)t.Ctx.Knowledge;
        for (var i = 0; i < 4; i++) ks.SampleDeathSeen(herbNode);
        ks.SampleDrop(herbNode, 2620); ks.SampleDrop(herbNode, 2620);
        var q = new QuestsModule(t.Ctx);
        var (mob, per) = q.DropperOf(2620);
        Assert.Equal(herbNode, mob);                                     // herbing needs no skill and no tool
        Assert.Equal(2.0, per, 3);                                       // 4 gathers seen / 2 items
        Assert.True(q.GatherSecs(herbNode) > 0, "its gather skill's cast time");
        Assert.Equal(-1, q.GatherSecs(1), 3);                            // not a gather node
    }

    /// <summary>One drop of an item from a node proves its source (its rate is not trusted yet): seen once each from two
    /// herb nodes, herb 2618 read 'needs item(s) no mob drops' - the node search skips nodes whose yields are known (22:03).</summary>
    [Fact]
    public void An_item_seen_once_from_a_node_is_sourced_by_it()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var d = new Fiesta.Bot.Services.ClientData(res);
        using var t = new TestBot(d);
        t.Tick(2);
        ((Fiesta.Bot.Services.KnowledgeStore)t.Ctx.Knowledge).SampleDrop(5016, 2618);
        Assert.Equal(5016, new QuestsModule(t.Ctx).DropperOf(2618).Mob);
    }

    /// <summary>An item no type has been seen dropping is sought at a gather node type we can gather whose yields nobody has
    /// seen (one with a spawn area); once that type's yields are seen (something else), the next such type is asked, and the
    /// search's cost (the types left) falls. Unsourced, L1Archer held nine quests 'needs item(s) no mob drops' (19:43).</summary>
    [Fact]
    public void An_unseen_item_is_sought_at_a_node_type_nobody_has_gathered()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var d = new Fiesta.Bot.Services.ClientData(res);
        var atlas = new Fiesta.Bot.Services.WorldAtlas(res, n => d.Map(n)?.Id ?? -1, d.Maps.Select(m => (m.Id, (double)m.RegenX, (double)m.RegenY)));
        using var t = new TestBot(d, atlas);
        t.Tick(2);
        var q = new QuestsModule(t.Ctx);
        // a type no bot has seen is no target (its client area may span a map round an unwalkable centre: EldPriDn02 5311)
        Assert.Equal(-1, q.DropperOf(2618).Mob);
        var sv = ((Fiesta.Bot.Services.KnowledgeStore)t.Ctx.Knowledge).Survey;
        foreach (var mapId in atlas.SpawnMaps)
            foreach (var a in atlas.SpawnsOn(mapId))
                if (d.Mob(a.MobId) is { } nm && GameRules.GatherTypes.Contains(nm.Type) && d.Map(mapId) is { } mi)
                    sv.SawMob(mi.MapName, a.MobId, 150, a.X, a.Y, 1_000_000);
        // (a new survey sighting reaches the pick with the next drop version: a fresh module asks afresh)
        q = new QuestsModule(t.Ctx);
        var (node, left) = q.DropperOf(2618);
        Assert.True(node >= 0, "no node type to search");
        Assert.Contains(d.Mob(node)!.Type, GameRules.GatherTypes);
        Assert.True(left >= 1);
        Assert.False(q.NodeYieldsSeen(node));
        ((Fiesta.Bot.Services.KnowledgeStore)t.Ctx.Knowledge).SampleDrop(node, 12345);   // it yields something else
        Assert.True(q.NodeYieldsSeen(node));
        var (next, left2) = q.DropperOf(2618);
        Assert.NotEqual(node, next);
        Assert.Equal(left - 1, left2);
        // ... at level 67 only node types on maps of our band (their hostile spawns' mean level within 10 of ours): not the
        // lowest-id type in a beginners' cave (NextA, EchoCave via RouVal01, 19:55)
        t.Ctx.World.Self.Seed("Knight", 1, 1, 67);
        var (hi, _) = q.DropperOf(2618);
        Assert.True(hi >= 0, "no node type in band at 67");
        double Band(int mapId)
        {
            double sum = 0; var n = 0;
            foreach (var a in atlas.SpawnsOn(mapId))
                if (d.Mob(a.MobId) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } m && !GameRules.GatherTypes.Contains(m.Type) && m.Level > 0) { sum += m.Level; n++; }
            return n > 0 ? sum / n : -1;
        }
        Assert.Contains(atlas.SpawnMaps, mapId => atlas.SpawnsOn(mapId).Any(a => a.MobId == hi) && Math.Abs(Band(mapId) - 67) <= GameRules.MobIgnoresLevelGap);
        // ... and the hunt's spot for it is on a map of the band too, not its nearest area (L1Mage, EchoCave, 20:29)
        var spot = new Fiesta.Bot.Api.AtlasModule(t.Ctx).MobSpot(hi);
        if (spot.Map != "") Assert.True(Math.Abs(Band(d.Map(spot.Map)!.Id) - 67) <= GameRules.MobIgnoresLevelGap, $"{spot.Map} is out of band");
        // ... and only on a map where it was seen: seen on one of its in-band maps alone, no other map's area is its spot
        // (node 5314 seen elsewhere, its client area toured on EldSleep01 - 'never seen here', 20:33-20:41)
        var bandMaps = atlas.SpawnMaps.Where(m => atlas.SpawnsOn(m).Any(a => a.MobId == hi) && Math.Abs(Band(m) - 67) <= GameRules.MobIgnoresLevelGap).ToList();
        if (bandMaps.Count >= 2)
        {
            using var t2 = new TestBot(d, atlas);
            t2.Tick(2);
            t2.Ctx.World.Self.Seed("Knight", 1, 1, 67);
            var only = bandMaps[0];
            var sv2 = ((Fiesta.Bot.Services.KnowledgeStore)t2.Ctx.Knowledge).Survey;
            foreach (var a in atlas.SpawnsOn(only)) if (a.MobId == hi) sv2.SawMob(d.Map(only)!.MapName, hi, 150, a.X, a.Y, 1_000_000);
            var s2 = new Fiesta.Bot.Api.AtlasModule(t2.Ctx).MobSpot(hi);
            Assert.True(s2.Map == "" || s2.Map == d.Map(only)!.MapName, $"{s2.Map}: a map where it was never seen");
        }
    }
}

/// <summary>The three production skills by their client names.</summary>
public sealed class ProdSkillData : IClientData
{
    private readonly BurstData _b = new();
    public MobInfoRow? Mob(int id) => _b.Mob(id);
    public ActiveSkillRow? Skill(int id) => id switch
    {
        29000 => BurstData.S1 with { Id = 29000, InxName = "Herbing", Name = "Herbalism" },
        29001 => BurstData.S1 with { Id = 29001, InxName = "Mining", Name = "Mining" },
        29002 => BurstData.S1 with { Id = 29002, InxName = "WoodCutting", Name = "Wood Cutting" },
        _ => _b.Skill(id),
    };
    public ItemInfoRow? Item(int id) => _b.Item(id);
    public MapInfoRow? Map(int id) => _b.Map(id);
    public MapInfoRow? Map(string mapName) => _b.Map(mapName);
    public QuestDef? Quest(int id) => _b.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>A rank's book needs the rank before it (client ActiveSkill DemandSk): NextA bought Whirlwind Attack [02] alone,
/// the game refused it (0x070C) and the family stayed unlearned (22:13-23:31).</summary>
public class SkillDemandTests
{
    [Fact]
    public void A_ranks_prerequisite_is_the_rank_before_it()
    {
        const string res = "Z:/Client2026_Rebalanced/ressystem";
        if (!Directory.Exists(res)) return;
        var d = new Fiesta.Bot.Services.ClientData(res);
        using var t = new TestBot(d);
        var sk = new SkillsModule(t.Ctx);
        var r2 = d.Skill(321)!;
        var need = sk.Demand(321);
        Assert.True(need >= 0, "no prerequisite read");
        var r1 = d.Skill(need)!;
        Assert.Equal(r2.Step - 1, r1.Step);
        Assert.Equal(r2.Family, r1.Family);
    }
}
