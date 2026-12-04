using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>Gear upgrades count both hands as one: a two-hander against everything in the hands, a shield or one-hander
/// over a two-hander together with the bag's best piece for the other hand.</summary>
public class GearTests
{
    private const int OffHand = 10, MainHand = 12, Feet = 19;   // equip slots of the test items, as their ItemInfo rows name them
    private const int Axe = 1, Shield = 2, Sword = 3, GoodSword = 4, Boots = 5, BetterBoots = 6;

    private static ItemInfoRow Gear(int id, string inx, int equip, int weaponType, int wc, int ac = 0, bool twoHand = false, int shieldAc = 0) =>
        new(id, inx, inx, 0, 0, equip, 1, weaponType, 1, 1, 1, 0, "-") { MinWc = wc, MaxWc = wc, Ac = ac, TwoHand = twoHand, ShieldAc = shieldAc };

    private static TestBot Bot()
    {
        var d = new TestData();
        d.Items[Axe] = Gear(Axe, "SteelAxe", MainHand, 5, 115, twoHand: true);
        d.Items[Shield] = Gear(Shield, "WoodShield", OffHand, 0, 0, ac: 40, shieldAc: 40);
        d.Items[Sword] = Gear(Sword, "SunBroadsword", MainHand, 1, 60);
        d.Items[GoodSword] = Gear(GoodSword, "FineSword", MainHand, 1, 90);
        d.Items[Boots] = Gear(Boots, "Boots", Feet, 0, 0, ac: 5);
        d.Items[BetterBoots] = Gear(BetterBoots, "BetterBoots", Feet, 0, 0, ac: 9);
        return new TestBot(d);
    }

    private static void Wear(TestBot t, int slot, int item) => t.Ev(InboundKind.ItemCell, a: 8, b: slot, c: item);

    /// <summary>A ring goes into the empty ring slot: compared with the worn left ring alone, L1Archer kept two rings in its
    /// bag with the right ring slot empty (lv 68, 1,647 HP). With both slots filled, it is weighed against the first.</summary>
    [Fact]
    public void A_ring_is_an_upgrade_while_a_ring_slot_is_empty()
    {
        var d = new TestData();
        d.Items[40] = Gear(40, "PledgeRing", 15, 0, 0) with { Mr = 36 };
        d.Items[41] = Gear(41, "KeeperRing", 15, 0, 0, ac: 10);
        d.Items[42] = Gear(42, "PlainRing", 15, 0, 0, ac: 5);
        using var t = new TestBot(d);
        t.Tick(2);
        Wear(t, 15, 40);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.True(items.IsUpgrade(41), "the right ring slot is empty");
        Wear(t, 16, 41);
        t.Tick();
        Assert.False(items.IsUpgrade(42), "both ring slots worn: weighed against the left one (36 MR)");
    }

    /// <summary>A bag expansion is known by its ChargedEffect family: the permanent Iron Case (AddInventory02_4) sits beside
    /// the table's AddInventory02_1..3 inventory rows; other premium items (an exp card) are not.</summary>
    [Fact]
    public void A_bag_expansion_is_known_by_its_charged_effect_family()
    {
        var d = new TestData();
        d.Items[30101] = new ItemInfoRow(30101, "AddInventory02_4", "Iron Case (Permanent)", 1, 0, 0, 1, 0, 0, 1, 1, 1, "UseSkill");
        d.Items[30102] = new ItemInfoRow(30102, "ExpCard100_1", "EXP Booster", 1, 0, 0, 1, 0, 0, 1, 1, 1, "UseSkill");
        d.Charged.Add(("AddInventory02_1", IClientData.ChargedEffectInventory, 2));
        d.Charged.Add(("ExpCard100_2", 7, 100));
        Assert.True(((IClientData)d).IsBagExpansion(30101));
        Assert.False(((IClientData)d).IsBagExpansion(30102));
        Assert.False(((IClientData)d).IsBagExpansion(99999));
    }

    /// <summary>atlas.mobMaxHp reads the type's MobInfo HP (-1 for an unknown type).</summary>
    [Fact]
    public void Mob_max_hp_comes_from_the_mob_data()
    {
        var d = new TestData();
        using var t = new TestBot(d);
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        Assert.Equal(TestData.M.MaxHp, atlas.MobMaxHp(1));
        Assert.Equal(-1, atlas.MobMaxHp(987654));
    }

    /// <summary>The upkeep rate is the recurring spend: a buy of what is bought once (worn, or not stackable) is counted apart
    /// from potions - a 290,000-cen armour read as hourly upkeep and a stone visit bought nothing (L1Sentinel 19:53).</summary>
    [Fact]
    public void A_gear_buy_is_not_upkeep_and_a_potion_buy_is()
    {
        var d = new TestData();
        d.Items[21] = new ItemInfoRow(21, "Potion", "Potion", 0, 0, 0, 1, 0, 1, 1, 10, 0, "-");
        d.Items[Boots] = Gear(Boots, "Boots", Feet, 0, 0, ac: 5);
        using var t = new TestBot(d);
        t.Ev(InboundKind.SelfMoney, a: 100000);
        t.Tick(2);
        t.Ev(InboundKind.SelfMoney, a: 70000);                                    // 30,000 on boots
        t.Ev(InboundKind.ItemCell, a: 9, b: 0, c: Boots, x: 1);
        t.Tick(2);
        t.Clock.NowMs += 3000; t.Tick();
        t.Ev(InboundKind.SelfMoney, a: 69000);                                    // 1,000 on potions
        t.Ev(InboundKind.ItemCell, a: 9, b: 1, c: 21, x: 5);
        t.Tick(2);
        t.Clock.NowMs += 3000; t.Tick();
        var (spend, stones, oneOff) = t.Ctx.World.Economy.Spend(60, t.Ctx.Now);
        Assert.Equal(0, stones, 6);
        Assert.True(oneOff > 0 && spend > oneOff, $"spend {spend} one-off {oneOff}");
        Assert.Equal(1000.0 / 31000.0, (spend - oneOff) / spend, 6);              // only the potions are upkeep
    }

    /// <summary>items.mergeable: the slots stacking would free - split stacks of a stackable item, not single gear pieces
    /// (L1Archer's full bag held Return Scrolls in five slots and its sort never ran).</summary>
    [Fact]
    public void Mergeable_counts_the_slots_stacking_frees()
    {
        var d = new TestData();
        d.Items[20] = new ItemInfoRow(20, "Scroll", "Scroll", 0, 0, 0, 1, 0, 1, 1, 50, 0, "-");
        d.Items[21] = new ItemInfoRow(21, "Potion", "Potion", 0, 0, 0, 1, 0, 1, 1, 10, 0, "-");
        d.Items[Boots] = Gear(Boots, "Boots", Feet, 0, 0, ac: 5);
        using var t = new TestBot(d);
        t.Tick(2);
        void Put(int slot, int item, int lot) => t.Ev(InboundKind.ItemCell, a: 9, b: slot, c: item, x: (uint)lot);
        Put(0, 20, 1); Put(1, 20, 11); Put(2, 20, 22); Put(3, 20, 1);   // 35 scrolls in 4 slots: 1 slot at 50 a stack
        Put(4, 21, 4); Put(5, 21, 5); Put(6, 21, 9);                     // 18 potions in 3 slots: 2 at 10 a stack
        Put(7, Boots, 1); Put(8, Boots, 1);                              // gear does not stack
        t.Tick();
        Assert.Equal(3 + 1, new Fiesta.Bot.Api.ItemsModule(t.Ctx).Mergeable());
    }
    private static void Bag(TestBot t, int slot, int item) => t.Ev(InboundKind.ItemCell, a: 9, b: slot, c: item, x: 1);

    /// <summary>A route's danger is priced off the tick: the first ask answers 'pending' at once (one search on the tick took
    /// 30-100 ms and ran the plan tick over budget 31 times in an hour, 22:14-23:14), and the job's answer arrives and
    /// stands.</summary>
    [Fact]
    public void A_route_danger_is_priced_off_the_tick()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        var (px, py) = t.Ctx.World.Self.Pos;
        var map = t.Ctx.World.Map.MapName;
        if (string.IsNullOrEmpty(map) || t.Ctx.Data.Map(map) is null) return;
        Assert.Equal(Fiesta.Bot.Api.AtlasModule.RoutePending, atlas.RouteDanger(map, px + 300, py));
        t.TickUntil(() => atlas.RouteDanger(map, px + 300, py) >= 0, 2000);
        Assert.True(atlas.RouteDanger(map, px + 300, py) >= 0, "the job's answer");
    }

    /// <summary>The service-spot answer stands until what it depends on changes, not a 10 s timer (each expiry re-priced
    /// routes inside a 2 ms condition: L1Joker's upkeep layer restarted twice, 02:55-02:59) - an NPC learned since is found
    /// at once.</summary>
    [Fact]
    public void A_service_spot_answer_is_renewed_when_an_npc_is_learned()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        if (t.Ctx.Knowledge is not KnowledgeStore ks) return;
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        const int role = 1 << 20;
        Assert.Equal(-1, atlas.ServiceSpot(role).NpcId);
        var (px, py) = t.Ctx.World.Self.Pos;
        ks.LearnNpcRole(4242, role, t.Ctx.World.Map.MapId, (uint)(px + 100), (uint)py);
        t.TickUntil(() => atlas.ServiceSpot(role).NpcId == 4242, 2000);
        Assert.Equal(4242, atlas.ServiceSpot(role).NpcId);
    }

    /// <summary>A service-spot answer is priced off the tick, in one job over every candidate (on the tick, even one route a
    /// tick took 6-26 ms inside the upkeep's 2 ms conditions and halted NextA's upkeep layer, 15:59:16): the ask returns at
    /// once with the old answer (none yet), and the job's answer - the nearest - arrives and stands.</summary>
    [Fact]
    public void A_service_spot_is_priced_by_a_job_off_the_tick()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(30);
        if (t.Ctx.Knowledge is not KnowledgeStore ks) return;
        var atlas = new Fiesta.Bot.Api.AtlasModule(t.Ctx);
        const int role = 1 << 21;
        var (px, py) = t.Ctx.World.Self.Pos;
        ks.LearnNpcRole(5001, role, t.Ctx.World.Map.MapId, (uint)(px + 900), (uint)py);
        ks.LearnNpcRole(5002, role, t.Ctx.World.Map.MapId, (uint)(px + 300), (uint)py);
        ks.LearnNpcRole(5003, role, t.Ctx.World.Map.MapId, (uint)(px + 600), (uint)py);
        t.Tick();
        var first = atlas.ServiceSpot(role).NpcId;
        Assert.True(first == -1 || first == 5002, $"the first ask answers none (job pending) or the nearest, got {first}");
        t.TickUntil(() => atlas.ServiceSpot(role).NpcId == 5002, 2000);
        Assert.Equal(5002, atlas.ServiceSpot(role).NpcId);   // the nearest
        t.Tick();
        Assert.Equal(5002, atlas.ServiceSpot(role).NpcId);   // and it stands
    }

    /// <summary>A shop's remembered list is judged for us now: never seen -1; seen with nothing we would wear over ours 0;
    /// else the cheapest upgrade's price (NextA rode 4.5 min from its hunt to a smith whose list held nothing for it).</summary>
    [Fact]
    public void A_known_shop_list_says_whether_a_smith_holds_an_upgrade()
    {
        using var t = Bot();
        t.Tick(2);
        if (t.Ctx.Knowledge is not KnowledgeStore ks) return;
        Wear(t, Feet, BetterBoots);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.Equal(-1, items.ShopUpgradePrice(901));            // never opened
        ks.ShopOpened(901, "TestMap", 0, 0);
        ks.ShopSells(901, Boots);                                 // worse than the worn boots
        Assert.Equal(0, items.ShopUpgradePrice(901));
        ks.ShopSells(901, GoodSword);                             // nothing in the main hand: an upgrade
        Assert.Equal(t.Ctx.Data.Item(GoodSword)!.BuyPrice, items.ShopUpgradePrice(901));
    }

    /// <summary>A piece sold for coins (the client's ItemMoney) is no upgrade to buy while the bag lacks them, whatever its
    /// cen price: L1Cleric went back to RouVal01 at each level-up for Safety Boots sold for 3 Iyzel coins, refused 0x020F
    /// 'You cannot trade due to lack of coins.' (04:49, 05:38).</summary>
    [Fact]
    public void A_shop_piece_sold_for_coins_we_lack_is_not_an_upgrade_to_buy()
    {
        using var t = Bot();
        t.Tick(2);
        if (t.Ctx.Knowledge is not KnowledgeStore ks || t.Ctx.Data is not TestData d) return;
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        ks.ShopOpened(902, "TestMap", 0, 0);
        ks.ShopSells(902, GoodSword);                                     // nothing in the main hand: an upgrade
        Assert.Equal(t.Ctx.Data.Item(GoodSword)!.BuyPrice, items.ShopUpgradePrice(902));
        d.Coins[GoodSword] = (Boots, 3);                                  // ... sold for three of an item we do not hold
        var fresh = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.True(fresh.CoinPriced(GoodSword));
        Assert.Equal(0, fresh.ShopUpgradePrice(902));                     // the list holds nothing for us
        Assert.False(fresh.CoinPriced(Boots));                            // a cen-priced piece stays one
    }

    /// <summary>A ring's worth is the stats it grants (GradeItemOption), not its empty ItemInfo numbers: scored 0, no ring or
    /// earring was ever an upgrade and L1Sentinel's slots stayed empty at level 61.</summary>
    [Fact]
    public void A_ring_with_stats_is_an_upgrade_for_an_empty_slot()
    {
        var d = new TestData();
        d.Items[12] = new ItemInfoRow(12, "StrBronzeRing", "Bronze Ring of Bravery", 0, 0, 15, 1, 0, 1, 1, 1, 0, "-");
        using var t = new TestBot(d);
        t.Tick(2);
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.Equal(0, items.UpgradeGain(12));       // nothing in ItemInfo: score 0 - the buy wants a gain above 0
        Assert.False(items.IsUpgrade(12));            // ... and so it is no upgrade either (a smith trip for nothing, 04:36)
        d.StatBonus["StrBronzeRing"] = 1;             // STR +1
        Assert.Equal(1, items.UpgradeGain(12));
        Assert.True(items.IsUpgrade(12));
        Assert.Equal(1, items.GearScore(12));
    }

    [Fact]
    public void The_client_names_the_bronze_rings_stats()
    {
        const string Res = "Z:/Client2026_Rebalanced/ressystem";
        if (!File.Exists(Path.Combine(Res, "GradeItemOption.shn"))) return;
        var c = new ClientData(Res);
        Assert.Equal(1, c.ItemStatBonus("StrBronzeRing"));
    }

    /// <summary>An item's use delay is the cooldown of the skill it is used through (every potion goes through one skill and
    /// shares its delay: drinks 1.2 s apart were refused, L1Archer 02:18-02:21).</summary>
    [Fact]
    public void An_items_use_delay_is_its_use_skills_cooldown()
    {
        var d = new TestData();
        d.Items[8] = new ItemInfoRow(8, "TestPotion", "TestPotion", 0, 0, 0, 1, 0, 1, 1, 1, 0, TestData.S.InxName);
        d.Items[9] = new ItemInfoRow(9, "TestRock", "TestRock", 0, 0, 0, 1, 0, 1, 1, 1, 0, "-");
        using var t = new TestBot(d);
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.Equal(TestData.S.DelayMs, items.UseDelayMs(8));
        Assert.Equal(-1, items.UseDelayMs(9));
    }

    /// <summary>An equip the game answers with a refusal code resolves refused with that code at once (it timed out and was
    /// asked again every 3 s: L1Archer's Steel Crossbow for minutes, 00:10-00:13).</summary>
    [Fact]
    public void A_refused_equip_resolves_refused_with_its_code()
    {
        using var t = Bot();
        Wear(t, Feet, Boots); Bag(t, 0, BetterBoots);
        t.Tick();
        var a = new Fiesta.Bot.Api.ActModule(t.Ctx).Equip(0);
        Assert.True(a > 0);
        t.Tick();
        t.Ev(InboundKind.EquipAck, a: 0x0282);
        t.Tick();
        var r = t.Ctx.Actions.Get(new ActionId(a));
        Assert.Equal(ActionState.Refused, r.State);
        Assert.Equal(0x0282, r.Code);
    }

    /// <summary>A weapon of the kind our learned damage skills want is worth their damage too (their weapon demand): L1Joker
    /// wore Midian Dual Swords with its rank-5 claw lines refused 'R_WEAPON' all evening (20:20).</summary>
    [Fact]
    public void A_weapon_that_lets_our_skills_be_used_outweighs_a_stronger_one_that_does_not()
    {
        const int Duals = 31, Claw = 32, ClawSkill = 9731;
        var inner = new TestData();
        inner.Items[Duals] = Gear(Duals, "TestDuals", MainHand, 17, 100, twoHand: true);   // dual swords (WeaponType 17)
        inner.Items[Claw] = Gear(Claw, "TestClaw", MainHand, 18, 80, twoHand: true);       // a claw (WeaponType 18)
        var skill = TestData.S with { Id = ClawSkill, InxName = "TestClawHit01", Name = "Test Claw Hit", Family = "TestClawHit",
            DemandType = 12, MinWc = 300, MaxWc = 300 };                                   // wants a claw (demand 12)
        using var t = new TestBot(new SkillData(inner, skill));
        Wear(t, MainHand, Duals); Bag(t, 0, Claw);
        t.Ev(InboundKind.SkillLearned, a: ClawSkill);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.True(items.IsUpgrade(Claw));                    // 80 - 100 + 300 of skill damage it lets us use
        Assert.Equal(280, items.UpgradeGain(Claw));
    }

    private sealed class SkillData(TestData inner, ActiveSkillRow extra) : IClientData
    {
        public MobInfoRow? Mob(int id) => inner.Mob(id);
        public ActiveSkillRow? Skill(int id) => id == extra.Id ? extra : inner.Skill(id);
        public ItemInfoRow? Item(int id) => inner.Item(id);
        public MapInfoRow? Map(int id) => inner.Map(id);
        public MapInfoRow? Map(string mapName) => inner.Map(mapName);
        public QuestDef? Quest(int id) => inner.Quest(id);
        public string? Dialog(int id) => null;
        public int ClassFamily(int classId) => 1;
        public string ClassName(int classId) => "";
        public IReadOnlyCollection<QuestDef> Quests => [];
        public string Dir => "";
    }

    [Fact]
    public void A_shield_or_weaker_one_hander_does_not_strip_a_worn_two_hander()
    {
        using var t = Bot();
        Wear(t, MainHand, Axe); Bag(t, 0, Shield); Bag(t, 1, Sword);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.False(items.IsUpgrade(Shield));   // 40 + best other-hand piece 60 = 100 < 115
        Assert.False(items.IsUpgrade(Sword));    // 60 + shield 40 = 100 < 115
        Assert.Equal(-1, items.EquipUpgrade());
        Assert.Equal(-15, items.UpgradeGain(Shield));
    }

    [Fact]
    public void A_better_pair_replaces_the_two_hander()
    {
        using var t = Bot();
        Wear(t, MainHand, Axe); Bag(t, 0, Shield); Bag(t, 1, GoodSword);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.True(items.IsUpgrade(Shield));    // 40 + 90 = 130 > 115
        Assert.Equal(15, items.UpgradeGain(Shield));
    }

    [Fact]
    public void A_two_hander_is_weighed_against_both_hands()
    {
        using var t = Bot();
        Wear(t, MainHand, Sword); Wear(t, OffHand, Shield); Bag(t, 0, Axe);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.True(items.IsUpgrade(Axe));       // 115 > 60 + 40
        Assert.Equal(15, items.UpgradeGain(Axe));

        Wear(t, MainHand, GoodSword);
        t.Tick();
        Assert.False(items.IsUpgrade(Axe));      // 115 < 90 + 40: the pair stays on, no flip-flop
    }

    [Fact]
    public void Other_slots_still_compare_with_the_piece_in_their_own_slot()
    {
        using var t = Bot();
        Wear(t, MainHand, Axe); Wear(t, Feet, Boots); Bag(t, 0, BetterBoots);
        t.Tick();
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.True(items.IsUpgrade(BetterBoots));
        Assert.Equal(4, items.UpgradeGain(BetterBoots));
        Assert.Equal(0, items.EquipUpgrade());
    }
}

/// <summary>Tests that teach the shared map layer attack blocks: never alongside the others (a learned line blocks their
/// targets), each clearing what it taught.</summary>
[CollectionDefinition("AttackLines", DisableParallelization = true)]
public class AttackLinesCollection { }

[Collection("AttackLines")]
public class AttackLineTests
{
    /// <summary>A ranged swing across an attack block is not in reach (the game refuses it as it refuses the skill): the
    /// caller closes in instead of swinging - and the refused starts are no desync (L1Archer, RouTemDn01 02:03).</summary>
    [Fact]
    public void A_bow_swing_across_an_attack_block_is_not_in_reach()
    {
        var d = new TestData();
        d.Items[7] = new ItemInfoRow(7, "TestBow", "TestBow", 0, 0, 10, 1, 2, 1, 1, 1, 0, "-") { MinWc = 50, MaxWc = 50 };
        using var t = new TestBot(d);
        t.Tick(5);
        t.Ctx.Nav.Layer(t.Ctx.World.Map.MapName)!.ClearLearnedAttack();   // the layer is shared: start from nothing learned
        t.Ev(InboundKind.ItemCell, a: 8, b: 10, c: 7);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: (uint)(px + 300), y: (uint)py);
        t.Tick();
        var combat = new Fiesta.Bot.Api.CombatModule(t.Ctx);
        Assert.True(combat.InBashReach(2000));
        t.Ctx.Nav.Layer(t.Ctx.World.Map.MapName)!.LearnAttackLine(px, py, px + 300, py, refused: true);
        Assert.False(combat.InBashReach(2000));
        t.Ctx.Nav.Layer(t.Ctx.World.Map.MapName)!.ClearLearnedAttack();
    }
}

/// <summary>Only combat gear is an upgrade: a pet or a costume piece is premium (operator 2026-12-01) - scored by stats alone, a
/// pet read as an upgrade in its empty slot and L1Mage bought '[Auto] Mini Chick (Permanent)' (05:27). Client data is BYO:
/// skipped without it.</summary>
public class PremiumSlotTests
{
    private const string Res = "Z:/Client2026_Rebalanced/ressystem";
    private const int MiniChick = 60205;

    [Fact]
    public void A_pet_is_never_a_gear_upgrade()
    {
        if (!Directory.Exists(Res)) return;
        var d = new Fiesta.Bot.Services.ClientData(Res);
        Assert.True(d.Item(MiniChick) is { Equip: > 0 } pet && !GameRules.IsGearSlot(pet.Equip), "the Mini Chick is worn in a pet slot");
        using var t = new TestBot(d);
        t.Tick(2);
        t.Ctx.World.Self.Seed("Mage", 1, 16, 42);
        var items = new Fiesta.Bot.Api.ItemsModule(t.Ctx);
        Assert.False(items.IsUpgrade(MiniChick));
        Assert.True(GameRules.IsGearSlot(1) && GameRules.IsGearSlot(7) && GameRules.IsGearSlot(12) && GameRules.IsGearSlot(23));
    }
}
