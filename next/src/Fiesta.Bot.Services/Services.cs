using System.Collections.Concurrent;
using System.Diagnostics;

namespace Fiesta.Bot.Services;

/// <summary>Marks a method as tick-path code checked by the allocation analyzer (FBOT002).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class HotPathAttribute : Attribute;

/// <summary>Marks a member of a tick-path assembly that may block or read wall time (FBOT001 does not apply): code that
/// runs off the tick, or rare tick work (a brain swap).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Property | AttributeTargets.Constructor)]
public sealed class OffTickAttribute : Attribute;

/// <summary>Monotonic clock; the tick reads it once (replayable).</summary>
public interface IClock
{
    /// <summary>Milliseconds since an arbitrary epoch.</summary>
    long NowMs { get; }
    /// <summary>Wall-clock time for display.</summary>
    DateTime UtcNow { get; }
}

/// <summary>Real clock.</summary>
public sealed class SystemClock : IClock
{
    /// <summary>Shared instance.</summary>
    public static readonly SystemClock Instance = new();
    private static readonly long Start = Stopwatch.GetTimestamp();
    /// <inheritdoc/>
    public long NowMs => (long)Stopwatch.GetElapsedTime(Start).TotalMilliseconds;
    /// <inheritdoc/>
    public DateTime UtcNow => DateTime.UtcNow;
    /// <summary>Wall time of a monotonic stamp: the wall clock now less the stamp's age on the monotonic clock. The
    /// monotonic clock does not run while the machine sleeps, so a fixed start anchor fell behind by every sleep: after
    /// the host's machine slept 23:36-08:22 every log line and every wall stamp read 8.75 h early (2026-11-30).</summary>
    public static DateTime ToUtc(long ms) => ToUtc(ms, Instance.NowMs, DateTime.UtcNow);
    /// <summary><see cref="ToUtc(long)"/> against a given monotonic and wall now.</summary>
    public static DateTime ToUtc(long ms, long nowMs, DateTime utcNow) => utcNow.AddMilliseconds(ms - nowMs);
    /// <summary>Unix milliseconds of a monotonic stamp (as <see cref="ToUtc(long)"/>).</summary>
    public static long UnixMs(long ms) => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (ms - Instance.NowMs);
}

/// <summary>A clock the test or the replayer moves.</summary>
public sealed class ManualClock : IClock
{
    /// <summary>Now.</summary>
    public long NowMs { get; set; }
    /// <inheritdoc/>
    public DateTime UtcNow => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(NowMs);
}

/// <summary>Client MobInfo row (the fields the runtime uses).</summary>
public sealed record MobInfoRow(int Id, string InxName, string Name, int Level, int MaxHp, int WalkSpeed, int RunSpeed,
    bool IsNpc, int AbsoluteSize, int WeaponType, int GradeType, int Type, bool IsPlayerSide);

/// <summary>Client ActiveSkill row (the fields the runtime uses).</summary>
public sealed record ActiveSkillRow(int Id, string InxName, string Name, int Step, int Range, int Area, int TargetNumber,
    int CastTimeMs, int DelayMs, int DelayGroup, int DelayGroupMs, int Sp, int Hp, bool IsMovingSkill, int UsableDegree,
    int DemandType, int SkillTargetState, int EffectType, int UseClass, int MinWc, int MaxWc, int MinMa, int MaxMa,
    string Family, string StaNameA, string StaNameB, string StaNameC, string StaNameD)
{
    /// <summary>First special effect (index, value): index 1 = heal amount.</summary>
    public int SpecialIndexA { get; init; }
    /// <summary>Value of the first special effect.</summary>
    public int SpecialValueA { get; init; }
    /// <summary>Maximum rank of the family.</summary>
    public int MaxStep { get; init; }
    /// <summary>ActiveSkill First: who the skill is cast at (the client's TargetType: 0 enemy, 1 me, 2 party, 3 friend, ...).</summary>
    public int First { get; init; }
    /// <summary>ActiveSkill Last: who the skill's effect lands on (TargetType, as <see cref="First"/>).</summary>
    public int Last { get; init; }
    /// <summary>ActiveSkill DemandSoul: souls on the target the skill needs and spends (0 none; the Joker's finishers).</summary>
    public int DemandSoul { get; init; }
    /// <summary>ActiveSkill DemandSk: the InxName of the skill that must be learned before this one ('-' or empty none) - a
    /// rank's book is refused (ITEM_USE 0x070C) while the rank before it is missing.</summary>
    public string DemandSk { get; init; } = "";
    /// <summary>The empower points each category takes at most (ActiveSkill nIMPT and the three columns after it, in the
    /// order of the wire's SKILL_EMPOWER bitfield: damage, SP, keep time, cool time; 0 = not empowerable there).</summary>
    public (int Dmg, int Sp, int Keep, int Cool) EmpowerMax { get; init; }
    /// <summary>What 1-5 cool-time empower points take off the cooldown (ms; the five values of the cool-time group after
    /// the four caps - nT3 and the four columns after it), empty when the file has none. The client takes the value at the
    /// point count off DlyTime when it records a use (Skill::RecordSkillUse): Devastate 20000 - 6000 at 5 points.</summary>
    public int[] EmpowerCool { get; init; } = [];
    /// <summary>What 1-5 keep-time empower points add to the skill's state (ms; the third group of five after the caps:
    /// Devastate 1000-3000), empty when none.</summary>
    public int[] EmpowerKeep { get; init; } = [];
    /// <summary>How long the stun the skill lands lasts (ms): its state StaNameA at StaStrengthA, when that state is a stun
    /// (client data: no-act), the SubAbState row's KeepTime - Devastate's StaBattleBlowStun 5000; 0 for no stun.</summary>
    public int StunKeepMs { get; init; }
    /// <summary>The stun's chance to land (StaSucRateA / 1000).</summary>
    public double StunChance { get; init; }
    /// <summary>The stun with this many keep-time empower points (StunKeepMs plus the group value at that count).</summary>
    public int StunMs(int keepPoints) => StunKeepMs <= 0 ? 0 : StunKeepMs + (keepPoints >= 1 && keepPoints <= EmpowerKeep.Length ? EmpowerKeep[keepPoints - 1] : 0);
    /// <summary>The skill's cooldown with this many cool-time empower points (DlyTime less the group value at that count).</summary>
    public int CooldownMs(int coolPoints) => Math.Max(0, DelayMs - (coolPoints >= 1 && coolPoints <= EmpowerCool.Length ? EmpowerCool[coolPoints - 1] : 0));
}

/// <summary>Client ItemInfo row.</summary>
public sealed record ItemInfoRow(int Id, string InxName, string Name, int Type, int ItemClass, int Equip, int DemandLevel,
    int WeaponType, int SellPrice, int BuyPrice, int MaxLot, int UseClass, string ItemUseSkill)
{
    /// <summary>Fame the item costs in a shop (0 = priced in cen only).</summary>
    public int BuyFame { get; init; }
    /// <summary>Weapon damage range, defence, magic damage range, magic defence (ItemInfo).</summary>
    public int MinWc { get; init; }
    /// <summary>Max weapon damage.</summary>
    public int MaxWc { get; init; }
    /// <summary>A weapon's attack interval as the client data gives it (ItemInfo AtkSpeed, ms between swings; 0 none).</summary>
    public int AtkSpeed { get; init; }
    /// <summary>Defence.</summary>
    public int Ac { get; init; }
    /// <summary>Min magic damage.</summary>
    public int MinMa { get; init; }
    /// <summary>Max magic damage.</summary>
    public int MaxMa { get; init; }
    /// <summary>Magic defence.</summary>
    public int Mr { get; init; }
    /// <summary>What using the item does (ItemUseEffect UseEffectA by InxName): 0 restores HP, 1 restores SP, other
    /// kinds as the table numbers them; -1 when the item has no use effect row.</summary>
    public int UseEffect { get; init; } = -1;
    /// <summary>The amount of <see cref="UseEffect"/> (ItemUseEffect UseValueA).</summary>
    public int UseValue { get; init; }
    /// <summary>A two-handed weapon (ItemInfo TwoHand): worn, it takes both hands, so no shield or second weapon.</summary>
    public bool TwoHand { get; init; }
    /// <summary>Shield defence (ItemInfo ShieldAC); above 0 = a shield, an off-hand piece.</summary>
    public int ShieldAc { get; init; }
}

/// <summary>A client Produce row: the recipe (ProductID = the production skill id), what one cast makes (item, lot),
/// the materials (item id, quantity), and the mastery it trains / needs.</summary>
public sealed record ProduceRow(int Id, string Name, int Product, int Lot, (int Item, int Quantity)[] Raws,
    int MasteryType, int MasteryGain, int NeededMasteryType, int NeededMasteryGain);

/// <summary>Client MapInfo row.</summary>
/// <summary>A MapInfo row. <paramref name="Inside"/> is the InSide column (an indoor map: caves and dungeons, the open
/// Echo Cave field as much as the job change's dungeon - NOT an instance); <paramref name="Kingdom"/> the KingdomMap
/// column (non-zero: a kingdom quest / instanced map).</summary>
public sealed record MapInfoRow(int Id, string MapName, string Name, bool Inside, int RegenX, int RegenY, int Kingdom = 0)
{
    /// <summary>A kingdom quest map by the client's table (KingdomMap column). NOT used to decide "instance": that is the
    /// server's MAP_FIELD_ATTRIBUTE on entry (WorldState); this only keeps such maps out of grind-spot search.</summary>
    public bool IsInstance => Kingdom != 0;
}

/// <summary>A quest definition parsed from QuestData.</summary>
public sealed record QuestDef(int Id, string Name, int MinLevel, int MaxLevel, bool Repeatable, int StartNpc,
    IReadOnlyList<QuestObjectiveDef> Objectives, long Exp, int PrevQuest, int StartClass, int EndClass, string Script)
{
    /// <summary>The quest's QuestReward rows in table order: selectable (2 = one of several to choose), type (0 exp, 1 money,
    /// 2 item), value (exp / money / item id).</summary>
    public IReadOnlyList<(int Selectable, int Type, int Value)> Rewards { get; init; } = [];
    /// <summary>QuestData Q_TYPE (the client's quest kind number) and the item that starts the quest (ItemID, 0 none).</summary>
    public int QType { get; init; }
    /// <summary>The item that starts the quest (QuestData ItemID; 0 none).</summary>
    public int StartItem { get; init; }
    /// <summary>The level the hand-in needs (QuestData EndLevel; 0 none): below it the hand-in NPC only says "come back
    /// when you're level N" (dialog 8941 for quest 121 at level 29).</summary>
    public int EndLevel { get; init; }
    /// <summary>The scenario (instance) the quest is played in (`SCENARIO n` in its [SCRIPT_START], else in its
    /// [SCRIPT_DOING] - the talk to its giver while it is active), -1 none. Such a quest is entered from its giver while
    /// it is active. 'Over Time and Space 3' runs its instance from [SCRIPT_DOING] only: read from the start alone it had
    /// none, its item from the instance read as one with no source and NextA went grinding (2026-12-02 22:43).</summary>
    public int Scenario => _scenario ??= ParseScenario();
    private int? _scenario;
    /// <summary>The items the quest's own scripts hand over while it runs (CREATE_ITEM in its [SCRIPT_START] or
    /// [SCRIPT_DOING]; its [SCRIPT_END] ones are rewards): Milk Delivery 5's three bottles come with the accept.</summary>
    public IReadOnlySet<int> ScriptItems => _scriptItems ??= ParseScriptItems();
    private HashSet<int>? _scriptItems;
    private HashSet<int> ParseScriptItems()
    {
        var set = new HashSet<int>();
        foreach (var section in new[] { "[SCRIPT_START]", "[SCRIPT_DOING]" })
        {
            var s = Script; var a = s.IndexOf(section, StringComparison.Ordinal);
            if (a < 0) continue;
            var b = s.IndexOf("[SCRIPT_", a + section.Length, StringComparison.Ordinal); if (b < 0) b = s.Length;
            foreach (var line in s[a..b].Split('\n'))
            {
                var t = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (t.Length >= 2 && t[0] == "CREATE_ITEM" && int.TryParse(t[1], out var id)) set.Add(id);
            }
        }
        return set;
    }
    private int ParseScenario()
    {
        var start = ScenarioIn("[SCRIPT_START]");
        return start >= 0 ? start : ScenarioIn("[SCRIPT_DOING]");
    }
    private int ScenarioIn(string section)
    {
        var s = Script; var a = s.IndexOf(section, StringComparison.Ordinal);
        if (a < 0) return -1;
        var b = s.IndexOf("[SCRIPT_", a + section.Length, StringComparison.Ordinal); if (b < 0) b = s.Length;
        foreach (var line in s[a..b].Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("SCENARIO ", StringComparison.Ordinal) && int.TryParse(t.AsSpan(9).Trim(), out var n)) return n;
        }
        return -1;
    }

    /// <summary>The server's counter (1-based) for objective i (0-based): its NPCMobList slot + 1. The server keeps one
    /// counter per slot, talk slots included (PLAYER_QUEST_DATA.End_NPCMobCount[5]; observed: quest 83's counter bytes
    /// after 27 credited Bats, 2026-11-30). The old rule 'the kill objectives in order'
    /// read quest 83's counters one slot off: its Bats (slot 1) were done 8/8 while the bot showed 0/8 and hunted them,
    /// and its Zombies (slot 2, 3/8) showed as done. -1 for an objective without a counter.</summary>
    public int CounterOf(int i)
    {
        if (i < 0 || i >= Objectives.Count || Objectives[i].Kind != QuestObjectiveKind.Kill || Objectives[i].Slot < 0) return -1;
        return Objectives[i].Slot + 1;
    }
}

/// <summary>One quest objective.</summary>
public sealed record QuestObjectiveDef(QuestObjectiveKind Kind, int MobId, int ItemId, int Need)
{
    /// <summary>The entry's slot in the quest's NPCMobList (0..4; -1 not from that list): the server keeps one counter per
    /// slot (PLAYER_QUEST_DATA.End_NPCMobCount[5], counted at the matching slot).</summary>
    public int Slot { get; init; } = -1;
}

/// <summary>Objective kinds.</summary>
public enum QuestObjectiveKind : byte { Kill, Collect, Talk, ReachLevel, Other }

/// <summary>Read-only client data (ressystem SHN), loaded once and shared.</summary>
public interface IClientData
{
    /// <summary>A ChargedEffect row by its handle (the id a charged buff names): its InxName, EffectEnum and EffectValue;
    /// null when absent. Inventory rows (<see cref="ChargedEffectInventory"/>) add EffectValue bag pages.</summary>
    (string Inx, int Effect, int Value)? ChargedEffect(int handle) => null;
    /// <summary>The ChargedEffect EffectEnum of the bag expansions (AddInventory01_* add 1 page, AddInventory02_* 2).</summary>
    const int ChargedEffectInventory = 2;
    /// <summary>Every ChargedEffect row (InxName, EffectEnum, EffectValue).</summary>
    IEnumerable<(string Inx, int Effect, int Value)> ChargedEffects() => [];
    /// <summary>Is the item a bag expansion: its InxName belongs to the family (the InxName up to its last '_') of a
    /// ChargedEffect inventory row - the table lists AddInventory02_1..3 (2 pages each), and the permanent Iron Case is
    /// AddInventory02_4 in no table of its own. The game's charged-buff list confirms it after the use. The one premium item
    /// bots use (operator, 2026-12-01).</summary>
    bool IsBagExpansion(int itemId)
    {
        if (Item(itemId)?.InxName is not { Length: > 0 } inx) return false;
        static string Family(string s) { var i = s.LastIndexOf('_'); return i > 0 ? s[..i] : s; }
        var f = Family(inx);
        foreach (var c in ChargedEffects())
            if (c.Effect == ChargedEffectInventory && c.Value > 0 && Family(c.Inx) == f) return true;
        return false;
    }
    /// <summary>MobInfo by id, null if absent (0 is a valid id).</summary>
    MobInfoRow? Mob(int id);
    /// <summary>ActiveSkill by id.</summary>
    ActiveSkillRow? Skill(int id);
    /// <summary>A skill by its InxName (an item's ItemUseSkill names one), null when absent.</summary>
    ActiveSkillRow? SkillByInx(string inxName) => null;
    /// <summary>The stats an item grants beyond its ItemInfo numbers (the client's GradeItemOption by InxName: the five
    /// stat points and the flat weapon / magic bonus) - where rings, necklaces and earrings keep theirs; 0 none.</summary>
    double ItemStatBonus(string inxName) => 0;
    /// <summary>An item sold for a coin currency instead of cen (the client's ItemMoney: the item, the coin item, how many):
    /// the coin's item id (-1 when its row names no item we know) and the count; (-1, 0) when the item is sold for cen.</summary>
    (int Coin, int Lot) CoinPrice(int itemId) => (-1, 0);
    /// <summary>ItemInfo by id.</summary>
    ItemInfoRow? Item(int id);
    /// <summary>MapInfo by id.</summary>
    MapInfoRow? Map(int id);
    /// <summary>MapInfo by short name.</summary>
    MapInfoRow? Map(string mapName);
    /// <summary>Quest by id.</summary>
    QuestDef? Quest(int id);
    /// <summary>QuestDialog text by dialog id.</summary>
    string? Dialog(int id);
    /// <summary>Base class of a class (the first class of its line, from UseClassTypeInfo), -1 unknown.</summary>
    int ClassFamily(int classId);
    /// <summary>Class name.</summary>
    string ClassName(int classId);
    /// <summary>All quests.</summary>
    IReadOnlyCollection<QuestDef> Quests { get; }
    /// <summary>The ressystem directory.</summary>
    string Dir { get; }
}

/// <summary>Client data loaded from a ressystem directory. Tables load lazily, once; rows are immutable.</summary>
public sealed class ClientData : IClientData
{
    private readonly Lazy<Dictionary<int, MobInfoRow>> _mobs;
    private readonly Lazy<Dictionary<int, ActiveSkillRow>> _skills;
    private readonly Lazy<Dictionary<int, ItemInfoRow>> _items;
    private readonly Lazy<(Dictionary<int, MapInfoRow> ById, Dictionary<string, MapInfoRow> ByName)> _maps;
    private readonly Lazy<Dictionary<int, string>> _dialogs;
    private readonly Lazy<Dictionary<int, QuestDef>> _quests;
    private readonly Lazy<Dictionary<long, string>> _texts;
    private readonly Lazy<(int[] Family, string[] Names)> _classes;

    /// <inheritdoc/>
    public string Dir { get; }

    /// <summary>Create over a ressystem directory.</summary>
    public ClientData(string ressystemDir)
    {
        Dir = ressystemDir;
        _texts = new(LoadTexts);
        _mobs = new(LoadMobs);
        _skills = new(LoadSkills);
        _items = new(LoadItems);
        _maps = new(LoadMaps);
        _dialogs = new(LoadDialogs);
        _quests = new(LoadQuests);
        _classes = new(LoadClasses);
        _useClass = new(() => T("UseClassTypeInfo"));
        _gradeOption = new(LoadGradeOptions);
        _coinPrice = new(LoadCoinPrices);
        _mountItems = new(LoadMountItems);
        _mountRows = new(LoadMountRows);
        _produce = new(LoadProduce);
    }

    private Dictionary<int, (string Inx, int Effect, int Value)>? _charged;
    /// <inheritdoc/>
    public IEnumerable<(string Inx, int Effect, int Value)> ChargedEffects() { ChargedEffect(-1); return _charged!.Values; }
    /// <inheritdoc/>
    public (string Inx, int Effect, int Value)? ChargedEffect(int handle)
    {
        if (_charged is null)
        {
            var d = new Dictionary<int, (string, int, int)>();
            if (T("ChargedEffect") is { } t)
                for (var r = 0; r < t.RowCount; r++) d.TryAdd((int)t.Num(r, "Handle"), (t.Str(r, "ItemID") ?? "", (int)t.Num(r, "EffectEnum"), (int)t.Num(r, "EffectValue")));
            _charged = d;
        }
        return _charged.TryGetValue(handle, out var v) ? v : null;
    }

    private readonly Lazy<Dictionary<int, ProduceRow>> _produce;
    /// <summary>A production recipe by its ProductID (= the production skill id), null none.</summary>
    public ProduceRow? Produce(int productId) => _produce.Value.GetValueOrDefault(productId);

    /// <summary>The recipes of a production field (ProduceView id), by ProductID.</summary>
    public IEnumerable<int> RecipesOfField(int mainSkill)
    {
        foreach (var r in _produce.Value.Values) if (ProduceField(r.Id) == mainSkill) yield return r.Id;
    }

    private Dictionary<int, int>? _fieldByMastery;
    /// <summary>The production field (ProduceView id, the main skill a PRODUCTFIELD_REQ names) whose mastery type a recipe
    /// trains, -1 none.</summary>
    public int ProduceField(int productId)
    {
        if (_fieldByMastery is null)
        {
            var d = new Dictionary<int, int>();
            if (T("ProduceView") is { } t) for (var r = 0; r < t.RowCount; r++) d.TryAdd((int)t.Num(r, "MasteryType"), (int)t.Num(r, "ID"));
            _fieldByMastery = d;
        }
        return Produce(productId) is { } p && _fieldByMastery.TryGetValue(p.MasteryType, out var f) ? f : -1;
    }

    private Dictionary<int, ProduceRow> LoadProduce()
    {
        var d = new Dictionary<int, ProduceRow>();
        if (T("Produce") is not { } t) return d;
        var byInx = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var it in _items.Value.Values) byInx.TryAdd(it.InxName, it.Id);
        int Item(string? inx) => inx is { Length: > 0 } and not "-" && byInx.TryGetValue(inx, out var id) ? id : -1;
        for (var r = 0; r < t.RowCount; r++)
        {
            var raws = new List<(int, int)>();
            for (var k = 0; k < 8; k++)
            {
                var q = (int)t.Num(r, "Quantity" + k);
                var it = Item(t.Str(r, "Raw" + k));
                if (q > 0 && it >= 0) raws.Add((it, q));
            }
            var id = (int)t.Num(r, "ProductID");
            d[id] = new ProduceRow(id, Name(t, r, "Name"), Item(t.Str(r, "Product")), Math.Max(1, (int)t.Num(r, "Lot")), raws.ToArray(),
                (int)t.Num(r, "MasteryType"), (int)t.Num(r, "MasteryGain"), (int)t.Num(r, "NeededMasteryType"), (int)t.Num(r, "NeededMasteryGain"));
        }
        return d;
    }

    // SLOWS: an abnormal state whose SubAbState carries the move-speed-down action (SubAbState ActionIndexA..D == 88;
    // e.g. Ice Bolt's StaIceBolt). Found by effect, never by name. (The old Lua drivers' host did the same.)
    private const int SpeedDownAction = 88;
    private HashSet<string>? _slowStates;
    /// <summary>Does the abnormal state (AbState InxName, as a skill's StaNameA names it) slow its target?</summary>
    public bool IsSlowState(string abStateInx)
    {
        if (_slowStates is null)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            var subs = new HashSet<string>(StringComparer.Ordinal);
            if (T("SubAbState") is { } sub)
                for (var r = 0; r < sub.RowCount; r++)
                    foreach (var c in new[] { "ActionIndexA", "ActionIndexB", "ActionIndexC", "ActionIndexD" })
                        if (sub.Col(c) >= 0 && sub.Num(r, c) == SpeedDownAction) { subs.Add(sub.Str(r, "InxName") ?? ""); break; }
            if (T("AbState") is { } ab)
                for (var r = 0; r < ab.RowCount; r++)
                    if (ab.Str(r, "SubAbState") is { Length: > 0 } sn && subs.Contains(sn)) set.Add(ab.Str(r, "InxName") ?? "");
            _slowStates = set;
        }
        return _slowStates.Contains(abStateInx);
    }

    // ROOTS: an abnormal state whose SubAbState carries the no-move action (ActionIndexA..D == 19: every stun and entangle
    // row has it - SubStaBattleBlowStun 19 + 25, SubStaSpiritThornEntangle 19, SubStaQuestEntangle 19 + 25). Found by
    // effect, keyed by the wire's abstate index (AbState AbStataIndex). The job change instance puts StaQuestEntangle on
    // us for its opening speech: a move sent then is dropped without an answer, and our believed position ran ahead of
    // the game's (NextA, Job1_Dn01, 17:46:26).
    private const int NoMoveAction = 19;
    // NO ACT: the action every stun row adds to the no-move one (SubStaBattleBlowStun / SubStaShockBladeStun 19 + 25,
    // SubStaQuestEntangle 19 + 25; a plain entangle, SubStaSpiritThornEntangle, has 19 alone and still lets its holder fight)
    private const int NoActAction = 25;
    // FEAR: the action every fear row carries in place of the stun's no-move one (the *Fear rows - the common fears, the
    // ghost / drain-mind / boss fears - have 38 + 25, no stun row has 38): its holder is walked about at random, often
    // into other mobs (operator 2026-12-01)
    private const int FearAction = 38;
    private Dictionary<int, (bool NoMove, bool NoAct, bool Fear)>? _stateEffects;
    private (bool NoMove, bool NoAct, bool Fear) StateEffect(int abstateIndex)
    {
        if (_stateEffects is null)
        {
            var bySub = new Dictionary<string, (bool, bool, bool)>(StringComparer.Ordinal);
            if (T("SubAbState") is { } sub)
                for (var r = 0; r < sub.RowCount; r++)
                {
                    bool mv = false, act = false, fear = false;
                    foreach (var c in new[] { "ActionIndexA", "ActionIndexB", "ActionIndexC", "ActionIndexD" })
                    {
                        if (sub.Col(c) < 0) continue;
                        var a = sub.Num(r, c);
                        if (a == NoMoveAction) mv = true;
                        if (a == NoActAction) act = true;
                        if (a == FearAction) fear = true;
                    }
                    if ((mv || act || fear) && sub.Str(r, "InxName") is { Length: > 0 } n)
                        bySub[n] = bySub.TryGetValue(n, out var o) ? (o.Item1 || mv, o.Item2 || act, o.Item3 || fear) : (mv, act, fear);
                }
            var d = new Dictionary<int, (bool, bool, bool)>();
            if (T("AbState") is { } ab)
                for (var r = 0; r < ab.RowCount; r++)
                    if (ab.Str(r, "SubAbState") is { Length: > 0 } sn && bySub.TryGetValue(sn, out var e)) d[(int)ab.Num(r, "AbStataIndex")] = e;
            _stateEffects = d;
        }
        return _stateEffects.TryGetValue(abstateIndex, out var v) ? v : (false, false, false);
    }
    private HashSet<int>? _hotStates;
    /// <summary>Is the abnormal state (its wire index) one a heal skill lands (ActiveSkill EffectType 5 with a StaNameA): its
    /// holder is healed while it lasts (Sentinel's Lifeline, a heal over time)?</summary>
    public bool IsHotState(int abstateIndex)
    {
        if (_hotStates is null)
        {
            var set = new HashSet<int>();
            foreach (var sk in Skills)
                if (sk.EffectType == 5 && sk.StaNameA is { Length: > 0 } n && n != "-" && StateIndexByName(n) is >= 0 and var ix) set.Add(ix);
            _hotStates = set;
        }
        return _hotStates.Contains(abstateIndex);
    }
    /// <summary>Is the abnormal state (its wire index) a fear (its holder walked about at random)?</summary>
    public bool IsFearState(int abstateIndex) => StateEffect(abstateIndex).Fear;
    /// <summary>Does the abnormal state (its wire index) keep its holder from moving?</summary>
    public bool IsRootState(int abstateIndex) => StateEffect(abstateIndex).NoMove;
    /// <summary>Does the abnormal state keep its holder from attacking and casting (a stun)?</summary>
    public bool IsNoActState(int abstateIndex) => StateEffect(abstateIndex).NoAct;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _slowByIndex = new();
    /// <summary>Does the abnormal state (its wire index) slow its holder (<see cref="IsSlowState"/>)? Cached per index.</summary>
    public bool IsSlowStateIndex(int abstateIndex) => _slowByIndex.GetOrAdd(abstateIndex, i => AbStateName(i) is { } n && IsSlowState(n));
    private Dictionary<string, int>? _stateIndexByName;
    public int StateIndexByName(string abStateInx)
    {
        if (_stateIndexByName is null)
        {
            var d = new Dictionary<string, int>(StringComparer.Ordinal);
            if (T("AbState") is { } ab)
                for (var r = 0; r < ab.RowCount; r++)
                    if (ab.Str(r, "InxName") is { Length: > 0 } n) d[n] = (int)ab.Num(r, "AbStataIndex");
            _stateIndexByName = d;
        }
        return _stateIndexByName.TryGetValue(abStateInx, out var v) ? v : -1;
    }
    /// <summary>Does the abnormal state (AbState InxName) keep its holder from attacking and casting (a stun, by effect)?</summary>
    public bool IsStunStateName(string abStateInx) => StateIndexByName(abStateInx) is >= 0 and var ix && IsNoActState(ix);
    /// <summary>How long a stun state lasts at a strength (ms): AbState's SubAbState row of that strength, its KeepTime; 0
    /// when the state is not a stun or has no such row.</summary>
    public int StunKeep(string abStateInx, int strength)
    {
        if (abStateInx is not { Length: > 1 } || !IsStunStateName(abStateInx)) return 0;
        if (T("AbState") is not { } ab || T("SubAbState") is not { } sub) return 0;
        string? subName = null;
        for (var r = 0; r < ab.RowCount; r++) if (ab.Str(r, "InxName") == abStateInx) { subName = ab.Str(r, "SubAbState"); break; }
        if (subName is null) return 0;
        for (var r = 0; r < sub.RowCount; r++)
            if (sub.Str(r, "InxName") == subName && (int)sub.Num(r, "Strength") == strength) return (int)sub.Num(r, "KeepTime");
        return 0;
    }

    /// <summary>The AbState row name of a wire index (for logs), null unknown.</summary>
    public string? AbStateName(int abstateIndex)
    {
        if (T("AbState") is not { } ab) return null;
        for (var r = 0; r < ab.RowCount; r++) if ((int)ab.Num(r, "AbStataIndex") == abstateIndex) return ab.Str(r, "InxName");
        return null;
    }

    private ShnTable? T(string name)
    {
        return ClientFiles.LoadTable(Dir, name);
    }

    private readonly Lazy<Dictionary<string, double>> _gradeOption;
    /// <inheritdoc/>
    public double ItemStatBonus(string inxName) => _gradeOption.Value.GetValueOrDefault(inxName);
    /// <inheritdoc/>
    public (int Coin, int Lot) CoinPrice(int itemId) => _coinPrice.Value.TryGetValue(itemId, out var c) ? c : (-1, 0);
    private readonly Lazy<Dictionary<int, (int, int)>> _coinPrice;
    // ItemMoney: IM_ItemIDX (the item's InxName), IM_MoneyIDX (the coin item's InxName), IM_MoneyLot (how many). Safety Boots
    // carry a cen price in ItemInfo (31,500) and are sold for 3 Iyzel coins here: the shop refused L1Cleric's cen at every
    // level-up, 0x020F 'You cannot trade due to lack of coins.' (RouVal01 04:49, 05:38)
    private Dictionary<int, (int, int)> LoadCoinPrices()
    {
        var d = new Dictionary<int, (int, int)>();
        if (T("ItemMoney") is not { } t) return d;
        int item = t.Col("IM_ItemIDX"), coin = t.Col("IM_MoneyIDX"), lot = t.Col("IM_MoneyLot");
        if (item < 0 || coin < 0 || lot < 0) return d;
        var byInx = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var i in _items.Value.Values) if (!string.IsNullOrEmpty(i.InxName)) byInx.TryAdd(i.InxName, i.Id);
        for (var r = 0; r < t.RowCount; r++)
        {
            if (t.Str(r, item) is not { Length: > 0 } inx || !byInx.TryGetValue(inx, out var id)) continue;
            var c = t.Str(r, coin) is { Length: > 0 } ci && byInx.TryGetValue(ci, out var cid) ? cid : -1;
            d.TryAdd(id, (c, (int)t.Num(r, lot)));
        }
        return d;
    }
    private Dictionary<string, double> LoadGradeOptions()
    {
        var d = new Dictionary<string, double>(StringComparer.Ordinal);
        if (T("GradeItemOption") is not { } t) return d;
        int inx = t.Col("ItemIndex");
        var cols = new[] { "STR", "CON", "DEX", "INT", "MEN", "WCPlus", "MAPlus" }.Select(t.Col).Where(c => c >= 0).ToArray();
        if (inx < 0) return d;
        for (var r = 0; r < t.RowCount; r++)
        {
            var key = t.Str(r, inx);
            if (string.IsNullOrEmpty(key)) continue;
            double v = 0;
            foreach (var c in cols) v += t.Num(r, c);
            if (v != 0) d[key] = v;
        }
        return d;
    }

    private string Name(ShnTable t, int row, string col)
    {
        var c = t.Col(col);
        if (c < 0) return "";
        // the US client ships untranslated names as question marks ("?? ??"): no name, the caller falls back to the InxName
        if (t.Str(row, c) is { } s) return s.Contains('?') && s.All(ch => ch == '?' || char.IsWhiteSpace(ch)) ? "" : s;
        var id = t.Num(row, c);   // 2026 tables carry a text id here
        return _texts.Value.TryGetValue(id, out var text) ? text : "";
    }

    private Dictionary<long, string> LoadTexts()
    {
        var d = new Dictionary<long, string>();
        foreach (var n in new[] { "TextData", "TextData2", "TextData3" })
            if (T(n) is { } t)
                for (var r = 0; r < t.RowCount; r++) d.TryAdd(t.Num(r, "eTextID"), t.Str(r, "acString") ?? "");
        return d;
    }

    private Dictionary<int, MobInfoRow> LoadMobs()
    {
        var d = new Dictionary<int, MobInfoRow>();
        if (T("MobInfo") is not { } t) return d;
        for (var r = 0; r < t.RowCount; r++)
        {
            var inx = t.Str(r, "InxName") ?? "";
            var name = Name(t, r, "Name");
            d[(int)t.Num(r, "ID")] = new MobInfoRow((int)t.Num(r, "ID"), inx, name.Length > 0 ? name : inx, (int)t.Num(r, "Level"),
                (int)t.Num(r, "MaxHP"), (int)t.Num(r, "WalkSpeed"), (int)t.Num(r, "RunSpeed"), t.Num(r, "IsNPC") != 0,
                (int)t.Num(r, "AbsoluteSize"), (int)t.Num(r, "WeaponType"), (int)t.Num(r, "GradeType"), (int)t.Num(r, "Type"),
                t.Num(r, "IsPlayerSide") != 0);
        }
        return d;
    }

    /// <summary>Skill family = InxName without its trailing rank digits.</summary>
    public static string FamilyOf(string inx)
    {
        var n = inx.Length;
        while (n > 0 && char.IsDigit(inx[n - 1])) n--;
        return inx[..n];
    }

    private Dictionary<int, ActiveSkillRow> LoadSkills()
    {
        var d = new Dictionary<int, ActiveSkillRow>();
        if (T("ActiveSkill") is not { } t) return d;
        for (var r = 0; r < t.RowCount; r++)
        {
            var inx = t.Str(r, "InxName") ?? "";
            var nm = Name(t, r, "Name");
            int I(string c) => (int)t.Num(r, c);
            d[I("ID")] = new ActiveSkillRow(I("ID"), inx, nm.Length > 0 ? nm : inx, I("Step"), I("Range"), I("Area"), I("TargetNumber"),
                I("CastTime"), I("DlyTime"), I("DlyGroupNum"), I("DlyTimeGroup"), I("SP"), I("HP"), I("IsMovingSkill") != 0,
                I("UsableDegree"), I("DemandType"), I("SkillTargetState"), I("EffectType"), I("UseClass"),
                I("MinWC"), I("MaxWC"), I("MinMA"), I("MaxMA"), FamilyOf(inx),
                t.Str(r, "StaNameA") ?? "-", t.Str(r, "StaNameB") ?? "-", t.Str(r, "StaNameC") ?? "-", t.Str(r, "StaNameD") ?? "-")
            { SpecialIndexA = I("SpecialIndexA"), SpecialValueA = I("SpecialValueA"), MaxStep = I("MaxStep"), First = I("First"), Last = I("Last"),
              DemandSoul = t.Col("DemandSoul") >= 0 ? I("DemandSoul") : 0,
              DemandSk = t.Col("DemandSk") >= 0 ? t.Str(r, "DemandSk") ?? "" : "",
              // (the three after nIMPT carry no name in the file: read by position)
              EmpowerMax = t.Col("nIMPT") is var ei and >= 0 && ei + 3 < t.Columns.Length
                  ? ((int)t.Num(r, ei), (int)t.Num(r, ei + 1), (int)t.Num(r, ei + 2), (int)t.Num(r, ei + 3)) : (0, 0, 0, 0),
              // after the four caps come four groups of five (damage, SP, keep time, cool time): the cool time's is the last
              EmpowerCool = t.Col("nIMPT") is var ci and >= 0 && ci + 23 < t.Columns.Length
                  ? [(int)t.Num(r, ci + 19), (int)t.Num(r, ci + 20), (int)t.Num(r, ci + 21), (int)t.Num(r, ci + 22), (int)t.Num(r, ci + 23)] : [],
              EmpowerKeep = t.Col("nIMPT") is var ki and >= 0 && ki + 18 < t.Columns.Length
                  ? [(int)t.Num(r, ki + 14), (int)t.Num(r, ki + 15), (int)t.Num(r, ki + 16), (int)t.Num(r, ki + 17), (int)t.Num(r, ki + 18)] : [],
              StunKeepMs = StunKeep(t.Str(r, "StaNameA") ?? "-", t.Col("StaStrengthA") >= 0 ? I("StaStrengthA") : 1),
              StunChance = t.Col("StaSucRateA") >= 0 ? I("StaSucRateA") / 1000.0 : 0 };
        }
        return d;
    }

    private Dictionary<int, ItemInfoRow> LoadItems()
    {
        var d = new Dictionary<int, ItemInfoRow>();
        if (T("ItemInfo") is not { } t) return d;
        // ItemUseEffect: InxName -> (UseEffectA, UseValueA)
        var use = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        if (T("ItemUseEffect") is { } ue)
            for (var r = 0; r < ue.RowCount; r++)
                if (ue.Str(r, "ItemIndex") is { Length: > 0 } ix) use.TryAdd(ix, ((int)ue.Num(r, "UseEffectA"), (int)ue.Num(r, "UseValueA")));
        for (var r = 0; r < t.RowCount; r++)
        {
            int I(string c) => (int)t.Num(r, c);
            var inx = t.Str(r, "InxName") ?? "";
            var nm = Name(t, r, "Name");
            var (eff, val) = use.TryGetValue(inx, out var u) ? u : (-1, 0);
            d[I("ID")] = new ItemInfoRow(I("ID"), inx, nm.Length > 0 ? nm : inx, I("Type"), I("Class"), I("Equip"), I("DemandLv"),
                I("WeaponType"), I("SellPrice"), I("BuyPrice"), I("MaxLot"), I("UseClass"), t.Str(r, "ItemUseSkill") ?? "-")
            { BuyFame = t.Col("BuyFame") >= 0 ? I("BuyFame") : 0, MinWc = I("MinWC"), MaxWc = I("MaxWC"), Ac = I("AC"), MinMa = I("MinMA"), MaxMa = I("MaxMA"), Mr = I("MR"), UseEffect = eff, UseValue = val, AtkSpeed = I("AtkSpeed"),
              TwoHand = t.Col("TwoHand") >= 0 && I("TwoHand") != 0, ShieldAc = t.Col("ShieldAC") >= 0 ? I("ShieldAC") : 0 };
        }
        return d;
    }

    private (Dictionary<int, MapInfoRow>, Dictionary<string, MapInfoRow>) LoadMaps()
    {
        var a = new Dictionary<int, MapInfoRow>(); var b = new Dictionary<string, MapInfoRow>(StringComparer.OrdinalIgnoreCase);
        if (T("MapInfo") is not { } t) return (a, b);
        for (var r = 0; r < t.RowCount; r++)
        {
            var m = new MapInfoRow((int)t.Num(r, "ID"), t.Str(r, "MapName") ?? "", Name(t, r, "Name"), t.Num(r, "InSide") != 0,
                (int)t.Num(r, "RegenX"), (int)t.Num(r, "RegenY"), (int)t.Num(r, "KingdomMap"));
            a[m.Id] = m; b.TryAdd(m.MapName, m);
        }
        return (a, b);
    }

    private Dictionary<int, string> LoadDialogs()
    {
        var d = new Dictionary<int, string>();
        if (T("QuestDialog") is not { } t) return d;
        for (var r = 0; r < t.RowCount; r++) d[(int)t.Num(r, "ID")] = t.Str(r, "Dialog") ?? "";
        return d;
    }

    private Dictionary<int, QuestDef> LoadQuests()
    {
        var d = new Dictionary<int, QuestDef>();
        if (T("QuestData") is not { } t || t.Col("Script") < 0) return d;   // the 2016 client's bespoke QuestData: not read yet
        var obj = new Dictionary<int, List<QuestObjectiveDef>>();
        void Add(int q, QuestObjectiveDef o) { if (!obj.TryGetValue(q, out var l)) obj[q] = l = new(); l.Add(o); }
        if (T("QuestEndNpc") is { } en)
        {
            // a quest's rows are its NPCMobList slots in order (disabled rows keep their slot)
            var slot = new Dictionary<int, int>();
            for (var r = 0; r < en.RowCount; r++)
            {
                var qid = (int)en.Num(r, "ID");
                var k = slot.TryGetValue(qid, out var v) ? v : 0;
                slot[qid] = k + 1;
                if (en.Num(r, "IsEnabled") == 0) continue;
                var n = (int)en.Num(r, "Count");
                Add(qid, new QuestObjectiveDef(n > 0 ? QuestObjectiveKind.Kill : QuestObjectiveKind.Talk, (int)en.Num(r, "MobID"), -1, Math.Max(1, n)) { Slot = k });
            }
        }
        // QuestAction: (quest, condition 1 = a kill of mob ConditionTarget) -> (result 1 = the item ResultTarget): the mob
        // that drops a quest's collect item
        var dropper = new Dictionary<(int Quest, int Item), int>();
        if (T("QuestAction") is { } qa)
            for (var r = 0; r < qa.RowCount; r++)
                if (qa.Num(r, "Condition") == 1 && qa.Num(r, "Result") == 1)
                    dropper.TryAdd(((int)qa.Num(r, "ID"), (int)qa.Num(r, "ResultTarget")), (int)qa.Num(r, "ConditionTarget"));
        if (T("QuestEndItem") is { } ei)
            for (var r = 0; r < ei.RowCount; r++)
            {
                int q = (int)ei.Num(r, "ID"), item = (int)ei.Num(r, "ItemID");
                Add(q, new QuestObjectiveDef(QuestObjectiveKind.Collect, dropper.TryGetValue((q, item), out var mob) ? mob : -1, item, (int)ei.Num(r, "Count")));
            }
        var exp = new Dictionary<int, long>();
        var rewards = new Dictionary<int, List<(int, int, int)>>();
        if (T("QuestReward") is { } rw)
            for (var r = 0; r < rw.RowCount; r++)
            {
                var qid = (int)rw.Num(r, "ID");
                if (rw.Num(r, "RewardType") == 0) exp[qid] = rw.Num(r, "Flag");
                if (!rewards.TryGetValue(qid, out var rl)) rewards[qid] = rl = new();
                rl.Add(((int)rw.Num(r, "Selectable"), (int)rw.Num(r, "RewardType"), (int)rw.Num(r, "Flag")));
            }
        for (var r = 0; r < t.RowCount; r++)
        {
            int I(string c) => (int)t.Num(r, c);
            var id = I("ID");
            var name = Dialog(I("NameId"))?.Trim() ?? $"quest {id}";
            d[id] = new QuestDef(id, name, I("LvlStart"), I("LvlEnd"), I("RepeatType") != 0, I("NPCID"),
                obj.TryGetValue(id, out var o) ? o : Array.Empty<QuestObjectiveDef>(), exp.GetValueOrDefault(id), I("PrevQuestID"),
                I("StartClassID"), I("EndClassID"), t.Str(r, "Script") ?? "")
            { Rewards = rewards.TryGetValue(id, out var rr) ? rr : [], QType = I("Q_TYPE"), StartItem = I("ItemID"), EndLevel = I("EndLevel") };
        }
        return d;
    }

    // a class line = the largest contiguous run of classes (at most five) that one UseClassTypeInfo row allows
    private readonly Lazy<ShnTable?> _useClass;
    private readonly Lazy<HashSet<string>> _mountItems;

    /// <summary>Does using this item summon a mount? The client's own tables name those items: MoverItem (ItemIDX, the
    /// mover system) and Riding (ItemID, the older ride system).</summary>
    public bool IsMountItem(int itemId) => Item(itemId) is { } it && _mountItems.Value.Contains(it.InxName);

    private Dictionary<string, (int From, int To)>? _fieldLevels;
    /// <summary>The levels a map admits (the client's FieldLvCondition, its normal mode: Tower01 20-70 - the game's
    /// "The level limit for this area is (20-70)."), null when the map has no limit.</summary>
    /// <summary>The gather kinds (Gather.shn, as the client's GatherInfoTable reads it): per Type (0 herbing, 1 mining, 2
    /// woodcutting) the gather skill a player must know (GatherID, GatherInfoTable::GetSkillIDByType: the first row of the
    /// type) and the tools one of which must be in the bag (NeededTool0-2 of each row, item ids; none for herbing). The
    /// client sends a gather only with that skill learned and, for a type with tools, one of them carried
    /// (GatheringTask::DirectMessage / FindGatherInfo).</summary>
    public (int Skill, int[] Tools)? Gather(int type)
    {
        if (_gather is null)
        {
            var d = new Dictionary<int, (int Skill, List<int> Tools)>();
            if (T("Gather") is { } t)
            {
                var byInx = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var i in _items.Value.Values) if (!string.IsNullOrEmpty(i.InxName)) byInx.TryAdd(i.InxName, i.Id);
                for (var r = 0; r < t.RowCount; r++)
                {
                    var ty = (int)t.Num(r, "Type");
                    if (!d.TryGetValue(ty, out var g)) d[ty] = g = ((int)t.Num(r, "GatherID"), new List<int>());
                    foreach (var c in new[] { "NeededTool0", "NeededTool1", "NeededTool2" })
                        if (t.Str(r, c) is { Length: > 0 } inx && inx != "-" && byInx.TryGetValue(inx, out var id) && !g.Tools.Contains(id)) g.Tools.Add(id);
                }
            }
            _gather = d.ToDictionary(kv => kv.Key, kv => (kv.Value.Skill, kv.Value.Tools.ToArray()));
        }
        return _gather.TryGetValue(type, out var v) ? v : null;
    }
    private Dictionary<int, (int Skill, int[] Tools)>? _gather;

    public (int From, int To)? FieldLevels(string mapName)
    {
        if (_fieldLevels is null)
        {
            var d = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
            if (T("FieldLvCondition") is { } t)
                for (var r = 0; r < t.RowCount; r++)
                    if (t.Str(r, "MapIndex") is { Length: > 0 } m && (t.Num(r, "ModeIDLv") <= 1 || !d.ContainsKey(m)))
                        d[m] = ((int)t.Num(r, "LvFrom"), (int)t.Num(r, "LvTo"));
            _fieldLevels = d;
        }
        return _fieldLevels.TryGetValue(mapName, out var v) ? v : null;
    }

    /// <summary>A mount item's ride, from the client's MoverMain (joined by MoverItem): its run and walk speed in per
    /// mille of our foot speed (Z:/GateTest.pcapng: RunSpeed 2200 rode at 279 raw against 127), the cast before riding
    /// and the cooldown (ms), how long the item lasts (hours, 0 = for good); null for an item that is not a mount of the
    /// mover system.</summary>
    public sealed record MountRow(int RunPermille, int WalkPermille, int CastMs, int CoolMs, int Hours);

    private readonly Lazy<Dictionary<string, MountRow>> _mountRows;

    /// <summary>The ride of a mount item (see <see cref="MountRow"/>), null when it is none.</summary>
    public MountRow? Mount(int itemId) => Item(itemId) is { } it && _mountRows.Value.TryGetValue(it.InxName, out var m) ? m : null;

    private Dictionary<string, MountRow> LoadMountRows()
    {
        var d = new Dictionary<string, MountRow>(StringComparer.Ordinal);
        if (T("MoverMain") is not { } mm || T("MoverItem") is not { } mi) return d;
        var byMover = new Dictionary<string, MountRow>(StringComparer.Ordinal);
        for (var r = 0; r < mm.RowCount; r++)
            if (mm.Str(r, "MoverIDX") is { Length: > 0 } k)
                byMover[k] = new((int)mm.Num(r, "RunSpeed"), (int)mm.Num(r, "WalkSpeed"), (int)mm.Num(r, "CastingTime"), (int)mm.Num(r, "CoolTime"), (int)mm.Num(r, "DurationHour"));
        for (var r = 0; r < mi.RowCount; r++)
            if (mi.Str(r, "ItemIDX") is { Length: > 0 } item && mi.Str(r, "MoverIDX") is { } mover && byMover.TryGetValue(mover, out var row)) d[item] = row;
        return d;
    }

    private HashSet<string> LoadMountItems()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (T("MoverItem") is { } mi) for (var r = 0; r < mi.RowCount; r++) if (mi.Str(r, "ItemIDX") is { Length: > 0 } s) set.Add(s);
        if (T("Riding") is { } rd) for (var r = 0; r < rd.RowCount; r++) if (rd.Str(r, "ItemID") is { Length: > 0 } s) set.Add(s);
        return set;
    }

    /// <summary>May a class use something whose UseClass is this UseClassTypeInfo row (column k = class k)? True when the
    /// table or the row is missing.</summary>
    /// <summary>Does the class requirement leave some class out (UseClassTypeInfo: a 0 in some class column)? An item every
    /// class may use is not one that names a class's own master.</summary>
    public bool ClassRestricted(int useClass)
    {
        if (_useClass.Value is not { } u || useClass < 0) return false;
        var idc = u.Columns.Length > 0 ? 0 : -1;
        for (var r = 0; r < u.RowCount; r++)
            if (u.Num(r, idc) == useClass)
            {
                for (var c = 1; c < u.Columns.Length; c++) if (u.Num(r, c) == 0) return true;
                return false;
            }
        return false;
    }

    public bool ClassAllowed(int useClass, int classId)
    {
        if (_useClass.Value is not { } u || useClass < 0) return true;
        var idc = u.Columns.Length > 0 ? 0 : -1;
        for (var r = 0; r < u.RowCount; r++)
            if (u.Num(r, idc) == useClass) return classId > 0 && classId < u.Columns.Length && u.Num(r, classId) != 0;
        return true;
    }

    private (int[], string[]) LoadClasses()
    {
        var names = new string[64]; var fam = new int[64];
        Array.Fill(names, ""); Array.Fill(fam, -1);
        if (T("ClassName") is { } cn)
            for (var r = 0; r < cn.RowCount; r++) { var id = (int)cn.Num(r, "ClassID"); if (id is >= 0 and < 64) names[id] = cn.Str(r, "acEngName") ?? ""; }
        var best = new int[64];
        if (T("UseClassTypeInfo") is { } u)
        {
            var classCols = Enumerable.Range(1, u.Columns.Length - 1).ToArray();   // column k = class k
            for (var r = 0; r < u.RowCount; r++)
            {
                var set = classCols.Where(c => u.Num(r, c) != 0).ToArray();
                if (set.Length is 0 or > 5) continue;
                var contiguous = set[^1] - set[0] + 1 == set.Length;
                if (!contiguous) continue;
                foreach (var c in set)
                    if (c < 64 && set.Length > best[c]) { best[c] = set.Length; fam[c] = set[0]; }
            }
        }
        return (fam, names);
    }

    /// <inheritdoc/>
    public MobInfoRow? Mob(int id) => _mobs.Value.GetValueOrDefault(id);
    /// <inheritdoc/>
    public ActiveSkillRow? Skill(int id) => _skills.Value.GetValueOrDefault(id);
    /// <inheritdoc/>
    public ActiveSkillRow? SkillByInx(string inxName) => _skillByInx.Value.GetValueOrDefault(inxName);
    private Lazy<Dictionary<string, ActiveSkillRow>>? _skillByInxLazy;
    private Lazy<Dictionary<string, ActiveSkillRow>> _skillByInx => _skillByInxLazy ??= new(() =>
    {
        var d = new Dictionary<string, ActiveSkillRow>(StringComparer.Ordinal);
        foreach (var s in _skills.Value.Values) d.TryAdd(s.InxName, s);
        return d;
    });
    /// <inheritdoc/>
    public ItemInfoRow? Item(int id) => _items.Value.GetValueOrDefault(id);
    /// <summary>Every ItemInfo row (for whole-table questions such as the best piece for a slot; callers cache).</summary>
    public IReadOnlyCollection<ItemInfoRow> AllItems => _items.Value.Values;
    /// <inheritdoc/>
    public MapInfoRow? Map(int id) => _maps.Value.ById.GetValueOrDefault(id);
    /// <inheritdoc/>
    public MapInfoRow? Map(string mapName) => mapName is null ? null : _maps.Value.ByName.GetValueOrDefault(mapName);
    /// <inheritdoc/>
    public QuestDef? Quest(int id) => _quests.Value.GetValueOrDefault(id);
    /// <inheritdoc/>
    public string? Dialog(int id) => _dialogs.Value.GetValueOrDefault(id);
    /// <inheritdoc/>
    public int ClassFamily(int classId) => classId is >= 0 and < 64 ? _classes.Value.Family[classId] : -1;
    /// <inheritdoc/>
    public string ClassName(int classId) => classId is >= 0 and < 64 ? _classes.Value.Names[classId] : "";
    /// <inheritdoc/>
    public IReadOnlyCollection<QuestDef> Quests => _quests.Value.Values;
    /// <summary>All maps.</summary>
    public IReadOnlyCollection<MapInfoRow> Maps => _maps.Value.Item1.Values;
    /// <summary>All skills.</summary>
    public IReadOnlyCollection<ActiveSkillRow> Skills => _skills.Value.Values;
    /// <summary>Item class lookup for the 2026 item-record translation.</summary>
    public int ItemClass(int id) => Item(id)?.ItemClass ?? -1;
    /// <summary>Force-load everything (startup, off the tick).</summary>
    public void Preload() { _ = _mobs.Value; _ = _skills.Value; _ = _items.Value; _ = _maps.Value; _ = _quests.Value; _ = _classes.Value; }
}

/// <summary>Job kinds that run off the tick.</summary>
public enum JobKind : byte { Path, RouteLength, QuestPlan, TravelPlan, SafeSpot, Custom }

/// <summary>Handle to a job.</summary>
public readonly record struct JobTicket(int Value)
{
    /// <summary>Rejected / none.</summary>
    public static readonly JobTicket None = new(-1);
}

/// <summary>Bounded worker pool for off-tick work; completions are posted to the owning bot through a callback.</summary>
public interface IJobScheduler
{
    /// <summary>Submit work; never blocks (rejects with <see cref="JobTicket.None"/> when saturated).</summary>
    JobTicket Submit(int botIndex, JobKind kind, Func<CancellationToken, object?> work, Action<JobTicket, bool>? done = null);
    /// <summary>Result of a completed job, null while pending.</summary>
    object? Result(JobTicket ticket);
    /// <summary>Is the job finished?</summary>
    bool IsDone(JobTicket ticket);
    /// <summary>Cancel if not started.</summary>
    bool Cancel(JobTicket ticket);
    /// <summary>Forget a result (frees it).</summary>
    void Forget(JobTicket ticket);
}

/// <summary>Default job pool: a fixed number of worker threads over a bounded queue.</summary>
public sealed class JobScheduler : IJobScheduler, IDisposable
{
    private sealed class Job { public int Id; public Func<CancellationToken, object?> Work = null!; public Action<JobTicket, bool>? Done; public volatile bool Cancelled; }
    // two lanes with their own workers: paths (a flight's every step waits on one) never queue behind background work -
    // route pricing, quest plans, map warming. In one FIFO, the service-spot pricing jobs (routes of 6-26 ms each, all
    // serialised on the atlas lock) held every worker while L1Cleric's flee paths waited: no move was sent for 8 s under
    // four D_Prisoners and it died (PriDn01 16:16:51-16:17:06)
    private readonly System.Threading.Channels.Channel<Job> _queue;
    private readonly System.Threading.Channels.Channel<Job> _slow;
    private readonly ConcurrentDictionary<int, (bool Done, object? Result)> _results = new();
    private readonly CancellationTokenSource _cts = new();
    private int _next;
    private readonly Thread[] _workers;
    /// <summary>Jobs run.</summary>
    public long Completed;

    /// <summary>Is a job of this kind served by the urgent lane (paths: movement waits on them)?</summary>
    public static bool IsUrgent(JobKind kind) => kind is JobKind.Path or JobKind.SafeSpot;

    /// <summary>Create with workers (the urgent lane), background workers (-1: half as many, at least one) and a queue
    /// bound per lane.</summary>
    public JobScheduler(int workers = 2, int capacity = 4096, int backgroundWorkers = -1)
    {
        var opts = new System.Threading.Channels.BoundedChannelOptions(capacity) { FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait };
        _queue = System.Threading.Channels.Channel.CreateBounded<Job>(opts);
        _slow = System.Threading.Channels.Channel.CreateBounded<Job>(opts);
        var bg = backgroundWorkers > 0 ? backgroundWorkers : Math.Max(1, workers / 2);
        _workers = new Thread[workers + bg];
        for (var i = 0; i < workers + bg; i++)
        {
            var reader = i < workers ? _queue.Reader : _slow.Reader;
            _workers[i] = new Thread(() => Loop(reader)) { IsBackground = true, Name = i < workers ? $"jobs-{i}" : $"jobs-bg-{i - workers}", Priority = ThreadPriority.BelowNormal };
            _workers[i].Start();
        }
    }

    private void Loop(System.Threading.Channels.ChannelReader<Job> reader)
    {
        while (!_cts.IsCancellationRequested)
        {
            Job job;
            try { if (!reader.WaitToReadAsync(_cts.Token).AsTask().GetAwaiter().GetResult()) return; } catch { return; }
            if (!reader.TryRead(out job!)) continue;
            if (job.Cancelled) { _results.TryRemove(job.Id, out _); continue; }
            object? r = null; var ok = true;
            try { r = job.Work(_cts.Token); } catch (Exception e) { r = e; ok = false; }
            _results[job.Id] = (true, r);
            Interlocked.Increment(ref Completed);
            job.Done?.Invoke(new JobTicket(job.Id), ok);
        }
    }

    private readonly ConcurrentDictionary<int, Job> _pending = new();

    /// <inheritdoc/>
    public JobTicket Submit(int botIndex, JobKind kind, Func<CancellationToken, object?> work, Action<JobTicket, bool>? done = null)
    {
        var id = Interlocked.Increment(ref _next);
        var job = new Job { Id = id, Work = work, Done = done };
        _results[id] = (false, null);
        if (!(IsUrgent(kind) ? _queue : _slow).Writer.TryWrite(job)) { _results.TryRemove(id, out _); return JobTicket.None; }
        _pending[id] = job;
        return new JobTicket(id);
    }
    /// <inheritdoc/>
    public object? Result(JobTicket t) => _results.TryGetValue(t.Value, out var r) && r.Done ? r.Result : null;
    /// <inheritdoc/>
    public bool IsDone(JobTicket t) => _results.TryGetValue(t.Value, out var r) && r.Done;
    /// <inheritdoc/>
    public bool Cancel(JobTicket t) { if (_pending.TryRemove(t.Value, out var j)) { j.Cancelled = true; return true; } return false; }
    /// <inheritdoc/>
    public void Forget(JobTicket t) { _results.TryRemove(t.Value, out _); _pending.TryRemove(t.Value, out _); }
    /// <inheritdoc/>
    public void Dispose() { _cts.Cancel(); _queue.Writer.TryComplete(); _slow.Writer.TryComplete(); }
}

/// <summary>An interval estimate learned from observations.</summary>
public sealed record Estimate(double Value, double Low, double High, int Samples)
{
    /// <summary>Standard deviation of the direct samples, -1 when too few carry it (facts learned before the spread
    /// was kept have none until new samples come in).</summary>
    public double Sd { get; init; } = -1;
    /// <summary>Nothing known.</summary>
    public static readonly Estimate Unknown = new(-1, -1, -1, 0);
}

/// <summary>What a mob estimator tracks.</summary>
public enum MobFact : byte
{
    DetectRadius, ChaseRange, Reach, AttackInterval, Armour, MagicResist, HitAvg, HitMax,
    /// <summary>Ms after a mob spawns in view during which skills at it are refused (0x0FCD): the ages of refused casts
    /// (lower bounds). Mob id -1 holds the value over all mobs (for mobs never fought).</summary>
    SpawnRefused,
    /// <summary>The ages after its spawn at which a cast at the mob was taken (upper bounds of the same window).</summary>
    SpawnTaken,
    /// <summary>Ms after our own map entry during which our casts are refused (0x0FC1 "Cannot use the skill right after
    /// logging in."): the ages of refused casts, kept under mob id -1 (a fact about us, not a mob).</summary>
    LoginRefused,
    /// <summary>How far from us a mob's skill hit us (lower bounds): a caster mob's spell range - its melee
    /// <see cref="Reach"/> says nothing of it (MasicStaff: reach 10 u, yet two of them hit a rider for 330 each from range).</summary>
    SpellReach,
    /// <summary>Did a mob the burst predicted to join our fight join it (1) or not (0) within the join window - its mean is the
    /// share of such predictions that came true for the type (JoinWatch).</summary>
    JoinRate,
}

/// <summary>Host-wide learned knowledge (server-only facts estimated from the wire), persisted and shared.</summary>
public interface IKnowledgeStore
{
    /// <summary>Current estimate for a mob fact.</summary>
    Estimate Mob(int mobId, MobFact fact);
    /// <summary>The mob types with at least one sample of a fact (cached; rebuilt when a new type is learned).</summary>
    IReadOnlyList<int> MobsWith(MobFact fact) => Array.Empty<int>();
    /// <summary>Add a lower bound observation (e.g. noticed us at distance d).</summary>
    void ObserveAtLeast(int mobId, MobFact fact, double value);
    /// <summary>Add an upper bound observation (e.g. did not notice us at distance d).</summary>
    void ObserveAtMost(int mobId, MobFact fact, double value);
    /// <summary>Add a direct sample (an interval, a hit).</summary>
    void Sample(int mobId, MobFact fact, double value);
    /// <summary>What a mob type's hits did to one defender (a character): the damage depends on the defender's defence, so
    /// the pooled <see cref="MobFact.HitAvg"/> of every bot is a heavy-armoured bot's number to a mage. Unknown when that
    /// defender took none.</summary>
    Estimate HitOn(int mobId, string defender) => Estimate.Unknown;
    /// <summary>Record a hit a mob type dealt one defender (the pooled HitAvg is sampled too).</summary>
    void SampleHitOn(int mobId, string defender, double dmg) => Sample(mobId, MobFact.HitAvg, dmg);
    /// <summary>How many hits this defender has taken in all (a version: it moves with each new reading).</summary>
    long HitsOn(string defender) => 0;
    /// <summary>The mob types this defender holds hit readings of.</summary>
    IReadOnlyList<int> HitMobsOn(string defender) => Array.Empty<int>();
    /// <summary>Family assist radius.</summary>
    Estimate Assist(int familyId);
    /// <summary>NPC role mask learned from menus.</summary>
    int NpcRole(int npcId);
    /// <summary>Has any bot of the host probed this NPC (a window learned, or its menu answered with no shop)?</summary>
    bool NpcProbed(int npcId) => NpcRole(npcId) != 0;
    /// <summary>Record an NPC role.</summary>
    void LearnNpcRole(int npcId, int roleMask, int mapId, uint x, uint y);
    /// <summary>A click on this NPC from within reach went unanswered: how many such silences the host has seen of it.</summary>
    int NpcSilent(int npcId) => 0;
    /// <summary>Known NPC of a role on a map: (npc mob id, x, y) or null.</summary>
    (int NpcId, uint X, uint Y)? KnownNpc(int roleMask, int mapId);
}

/// <summary>In-memory knowledge store with interval estimators, optionally persisted to a JSON file.</summary>
/// <summary>NPC click statistics shared by a host's bots (the server's behaviour): the round trip of answered clicks and
/// the distance (game-held position to the NPC) the game answered from.</summary>
public sealed class ClickStats
{
    private readonly object _lock = new();
    private readonly double[] _rtt = new double[256], _reach = new double[256];
    private int _rttN, _reachN;
    /// <summary>One answered click.</summary>
    public void Answered(double rttMs, double dist)
    {
        lock (_lock) { _rtt[_rttN++ % _rtt.Length] = rttMs; if (dist >= 0) _reach[_reachN++ % _reach.Length] = dist; }
    }
    /// <summary>Sorted round trips (a copy) and the farthest answered distance (-1 none).</summary>
    public (double[] Rtt, double Reach) Snapshot()
    {
        lock (_lock)
        {
            var a = _rtt[..Math.Min(_rttN, _rtt.Length)]; Array.Sort(a);
            var n = Math.Min(_reachN, _reach.Length); var m = n == 0 ? -1.0 : 0.0;
            for (var i = 0; i < n; i++) m = Math.Max(m, _reach[i]);
            return (a, m);
        }
    }
}

public sealed class KnowledgeStore : IKnowledgeStore
{
    /// <summary>NPC click statistics (host-wide).</summary>
    public ClickStats Clicks { get; } = new();
    /// <summary>What bots have seen on each map (host-wide; the host gives it a folder to persist to).</summary>
    public SurveyStore Survey { get; set; } = new(null);
    private sealed class Acc
    {
        public double Lo = double.NaN, Hi = double.NaN, Sum; public int N, Bounds;
        /// <summary>The latest lower-bound observations (a ring of <see cref="ObsCap"/>): Lo is the largest of them that is
        /// not an outlier, so one bad reading does not hold the bound for good. A Zombie 'saw' NextA from 1145 u (a
        /// chaser kept after a revive, its run starting 1604 u off) while its other sightings sat under 300 u, and every
        /// Zombie of EldCem01 then counted as joining any pull: each one a BACK OFF, the quest given up (07:32-08:01).</summary>
        public double[]? Obs; public int ObsN, ObsAt;
        /// <summary>The spread of the direct samples (its own count: rows saved before it was kept have Sum/N without it).</summary>
        public double SqSum, SqSumSq; public int SqN;
        public const int ObsCap = 64;
        public void AddLow(double v)
        {
            Obs ??= new double[ObsCap];
            Obs[ObsAt] = v; ObsAt = (ObsAt + 1) % ObsCap; if (ObsN < ObsCap) ObsN++;
            Lo = FencedMax(Obs, ObsN);
            UpperFence = ObsN >= FenceMin ? Fence(Obs, ObsN) : double.NaN;
        }
        /// <summary>The upper fence of the readings (NaN below <see cref="FenceMin"/>): kept with each reading, as other
        /// types' few readings are judged by it on every lookup.</summary>
        public double UpperFence = double.NaN;
        /// <summary>The largest of the first n values inside Tukey's upper fence (Q3 + 1.5 IQR); with fewer than four
        /// there is no spread to judge by and the largest stands.</summary>
        public static double FencedMax(double[] o, int n)
        {
            var s = new double[n]; Array.Copy(o, s, n); Array.Sort(s);
            if (n < FenceMin) return s[n - 1];
            var fence = FenceOfSorted(s, n);
            for (var i = n - 1; i >= 0; i--) if (s[i] <= fence) return s[i];
            return s[0];
        }
        /// <summary>Readings needed for a spread to judge an outlier by.</summary>
        public const int FenceMin = 4;
        /// <summary>Tukey's upper fence (Q3 + 1.5 IQR) of the first n values (at least <see cref="FenceMin"/>).</summary>
        public static double Fence(double[] o, int n)
        {
            var s = new double[n]; Array.Copy(o, s, n); Array.Sort(s);
            return FenceOfSorted(s, n);
        }
        // quartiles by linear interpolation between the order statistics: s[3n/4] is the largest value itself for n = 4
        // (and n = 5), so the fence could never leave out the reading it is there to judge - IceViVi's 1140 u stood
        // again as soon as it had four readings (1140, 230, 222, ...: NextM 23:00)
        private static double FenceOfSorted(double[] s, int n) { double q1 = Quantile(s, n, 0.25), q3 = Quantile(s, n, 0.75); return q3 + 1.5 * (q3 - q1); }
        private static double Quantile(double[] s, int n, double p) { var x = (n - 1) * p; var i = (int)x; return i + 1 < n ? s[i] + (x - i) * (s[i + 1] - s[i]) : s[n - 1]; }
        public Estimate Get()
        {
            if (N == 0 && Bounds == 0) return Estimate.Unknown;
            var v = N > 0 ? Sum / N : !double.IsNaN(Lo) && !double.IsNaN(Hi) ? (Lo + Hi) / 2 : !double.IsNaN(Lo) ? Lo : Hi;
            var sd = SqN >= 2 ? Math.Sqrt(Math.Max(0, SqSumSq / SqN - (SqSum / SqN) * (SqSum / SqN))) : -1;
            return new Estimate(v, double.IsNaN(Lo) ? v : Lo, double.IsNaN(Hi) ? v : Hi, N + Bounds) { Sd = sd };
        }
    }
    private readonly ConcurrentDictionary<(int, MobFact), Acc> _mob = new();
    // the hits each defender took, per mob type (see IKnowledgeStore.HitOn); the count per defender is its version
    private readonly ConcurrentDictionary<(string, int), Acc> _hitOn = new();
    private readonly ConcurrentDictionary<string, long> _hitsOn = new();
    private readonly ConcurrentDictionary<string, (long At, int[] Ids)> _hitMobsOn = new();
    /// <inheritdoc/>
    public Estimate HitOn(int mobId, string defender)
    {
        if (!_hitOn.TryGetValue((defender, mobId), out var a)) return Estimate.Unknown;
        lock (a) return a.Get();
    }
    /// <inheritdoc/>
    public void SampleHitOn(int mobId, string defender, double dmg)
    {
        Sample(mobId, MobFact.HitAvg, dmg);
        if (string.IsNullOrEmpty(defender)) return;
        var a = _hitOn.GetOrAdd((defender, mobId), _ => new Acc());
        lock (a)
        {
            a.Sum += dmg; a.N++; a.SqSum += dmg; a.SqSumSq += dmg * dmg; a.SqN++;
            a.Lo = double.IsNaN(a.Lo) ? dmg : Math.Min(a.Lo, dmg);
            a.Hi = double.IsNaN(a.Hi) ? dmg : Math.Max(a.Hi, dmg);
        }
        _hitsOn.AddOrUpdate(defender, 1, (_, n) => n + 1);
    }
    /// <inheritdoc/>
    public long HitsOn(string defender) => _hitsOn.GetValueOrDefault(defender);
    /// <inheritdoc/>
    public IReadOnlyList<int> HitMobsOn(string defender)
    {
        var v = HitsOn(defender);
        if (_hitMobsOn.TryGetValue(defender, out var c) && c.At == v) return c.Ids;
        var ids = _hitOn.Keys.Where(k => k.Item1 == defender).Select(k => k.Item2).ToArray();
        _hitMobsOn[defender] = (v, ids);
        return ids;
    }
    private readonly ConcurrentDictionary<int, Acc> _assist = new();
    private readonly ConcurrentDictionary<int, (int Mask, int Map, uint X, uint Y)> _npc = new();

    /// <inheritdoc/>
    private readonly Dictionary<MobFact, (int Count, int[] Ids)> _mobsWith = new();
    /// <inheritdoc/>
    public IReadOnlyList<int> MobsWith(MobFact fact)
    {
        var n = _mob.Count;
        lock (_mobsWith)
        {
            if (_mobsWith.TryGetValue(fact, out var c) && c.Count == n) return c.Ids;
            var ids = _mob.Keys.Where(k => k.Item2 == fact && k.Item1 >= 0).Select(k => k.Item1).ToArray();
            _mobsWith[fact] = (n, ids);
            return ids;
        }
    }
    public Estimate Mob(int mobId, MobFact fact)
    {
        if (!_mob.TryGetValue((mobId, fact), out var a)) return Estimate.Unknown;
        if (mobId == PooledMob || !_mob.TryGetValue((PooledMob, fact), out var pool)) lock (a) return a.Get();
        lock (pool) lock (a) return FencedByPool(a, pool);
    }

    /// <summary>The mob id under which a fact is pooled over every mob type (sight, chase distance: most mob types are
    /// alike, so the pool is the prior for a type with few readings of its own).</summary>
    public const int PooledMob = -1;

    // A type with too few lower bounds of its own to judge an outlier by (Acc.FencedMax needs four) is judged by the
    // pool's fence instead: its largest reading inside the fence of all mobs' readings, else the pool's bound. An IceViVi
    // 'saw' NextM from 1140 u once (its other sighting 230 u, all mobs 266 u): every IceViVi in view then counted as
    // joining every fight on EldCem01 - 'ttd 1.3 s' at 412 HP against one Bat (16 dps), BACK OFF, a kite that a PigBat
    // kept pace with, and 14 deaths without a cast in an hour (21:32-22:21). Four readings of its own decide for itself.
    private static Estimate FencedByPool(Acc a, Acc pool)
    {
        var e = a.Get();
        if (a.N > 0 || a.Obs is null || a.ObsN >= Acc.FenceMin || double.IsNaN(pool.UpperFence)) return e;
        var fence = pool.UpperFence;
        var lo = double.NaN;
        for (var i = 0; i < a.ObsN; i++) if (a.Obs[i] <= fence && (double.IsNaN(lo) || a.Obs[i] > lo)) lo = a.Obs[i];
        if (double.IsNaN(lo)) lo = pool.Lo;
        if (lo == e.Low) return e;
        var v = !double.IsNaN(a.Hi) ? (lo + a.Hi) / 2 : lo;
        return new Estimate(v, lo, double.IsNaN(a.Hi) ? v : a.Hi, e.Samples) { Sd = e.Sd };
    }

    /// <summary>The learned mob facts as TSV (mob, fact, lo, hi, sum, n, bounds): what each mob type hits for, how often,
    /// how far it sees. Kept across restarts - each restart used to wipe them, and the bots relearned every hit by taking
    /// it (NextM fought four Marlones 'not measured yet' and died, 01:23).</summary>
    public string ExportMobs()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new System.Text.StringBuilder();
        foreach (var ((mob, fact), a) in _mob)
            lock (a)
            {
                sb.Append(string.Create(inv, $"{mob}\t{fact}\t{a.Lo:R}\t{a.Hi:R}\t{a.Sum:R}\t{a.N}\t{a.Bounds}\t"));
                for (var i = 0; i < a.ObsN; i++) { if (i > 0) sb.Append(';'); sb.Append(a.Obs![i].ToString("R", inv)); }
                sb.Append(string.Create(inv, $"\t{a.SqN};{a.SqSum:R};{a.SqSumSq:R}"));
                sb.Append('\n');
            }
        // the hits per defender: '@defender', mob, lo, hi, sum, n, spread (older readers skip these lines)
        foreach (var ((who, mob), a) in _hitOn)
            lock (a) sb.Append(string.Create(inv, $"@{who}\t{mob}\t{a.Lo:R}\t{a.Hi:R}\t{a.Sum:R}\t{a.N}\t{a.SqN};{a.SqSum:R};{a.SqSumSq:R}\n"));
        return sb.ToString();
    }
    /// <summary>Load facts written by <see cref="ExportMobs"/> (unknown fact names and bad lines are skipped).</summary>
    public void ImportMobs(string tsv)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var line in tsv.Split('\n'))
        {
            var p = line.Trim('\r').Split('\t');
            if (p.Length >= 7 && p[0].StartsWith('@') && int.TryParse(p[1], out var hm)
                && double.TryParse(p[2], System.Globalization.NumberStyles.Float, inv, out var hlo) && double.TryParse(p[3], System.Globalization.NumberStyles.Float, inv, out var hhi)
                && double.TryParse(p[4], System.Globalization.NumberStyles.Float, inv, out var hsum) && int.TryParse(p[5], out var hn) && p[6].Split(';') is { Length: 3 } hq
                && int.TryParse(hq[0], out var hqn) && double.TryParse(hq[1], System.Globalization.NumberStyles.Float, inv, out var hqs) && double.TryParse(hq[2], System.Globalization.NumberStyles.Float, inv, out var hqss))
            {
                var who = p[0][1..];
                _hitOn[(who, hm)] = new Acc { Lo = hlo, Hi = hhi, Sum = hsum, N = hn, SqN = hqn, SqSum = hqs, SqSumSq = hqss };
                _hitsOn.AddOrUpdate(who, hn, (_, n) => n + hn);
                continue;
            }
            if (p.Length < 7 || !int.TryParse(p[0], out var mob) || !Enum.TryParse<MobFact>(p[1], out var f)) continue;
            if (!double.TryParse(p[2], System.Globalization.NumberStyles.Float, inv, out var lo) || !double.TryParse(p[3], System.Globalization.NumberStyles.Float, inv, out var hi)
                || !double.TryParse(p[4], System.Globalization.NumberStyles.Float, inv, out var sum) || !int.TryParse(p[5], out var n) || !int.TryParse(p[6], out var b)) continue;
            var acc = new Acc { Lo = lo, Hi = hi, Sum = sum, N = n, Bounds = b };
            // the lower-bound observations (older files have none: their Lo stands until new observations come in)
            if (p.Length > 7 && p[7].Length > 0)
                foreach (var o in p[7].Split(';'))
                    if (double.TryParse(o, System.Globalization.NumberStyles.Float, inv, out var ov)) acc.AddLow(ov);
            // the samples' spread (older files have none)
            if (p.Length > 8 && p[8].Split(';') is { Length: 3 } q && int.TryParse(q[0], out var qn)
                && double.TryParse(q[1], System.Globalization.NumberStyles.Float, inv, out var qs) && double.TryParse(q[2], System.Globalization.NumberStyles.Float, inv, out var qss))
            { acc.SqN = qn; acc.SqSum = qs; acc.SqSumSq = qss; }
            _mob[(mob, f)] = acc;
        }
    }
    /// <inheritdoc/>
    public void ObserveAtLeast(int mobId, MobFact fact, double value)
    {
        var a = _mob.GetOrAdd((mobId, fact), _ => new Acc());
        lock (a) { a.AddLow(value); a.Bounds++; }
    }
    /// <inheritdoc/>
    public void ObserveAtMost(int mobId, MobFact fact, double value)
    {
        var a = _mob.GetOrAdd((mobId, fact), _ => new Acc());
        lock (a) { a.Hi = double.IsNaN(a.Hi) ? value : Math.Min(a.Hi, value); a.Bounds++; }
    }
    /// <inheritdoc/>
    public void Sample(int mobId, MobFact fact, double value)
    {
        var a = _mob.GetOrAdd((mobId, fact), _ => new Acc());
        lock (a)
        {
            a.Sum += value; a.N++;
            a.SqSum += value; a.SqSumSq += value * value; a.SqN++;
            a.Lo = double.IsNaN(a.Lo) ? value : Math.Min(a.Lo, value);
            a.Hi = double.IsNaN(a.Hi) ? value : Math.Max(a.Hi, value);
        }
    }
    /// <inheritdoc/>
    public Estimate Assist(int familyId) => _assist.TryGetValue(familyId, out var a) ? a.Get() : Estimate.Unknown;
    /// <summary>Add an assist sample.</summary>
    public void SampleAssist(int familyId, double d) { var a = _assist.GetOrAdd(familyId, _ => new Acc()); lock (a) { a.Sum += d; a.N++; } }
    /// <inheritdoc/>
    public int NpcRole(int npcId) => _npc.TryGetValue(npcId, out var r) ? r.Mask : 0;
    private readonly ConcurrentDictionary<int, int> _npcSilent = new();
    /// <inheritdoc/>
    public int NpcSilent(int npcId) => _npcSilent.AddOrUpdate(npcId, 1, (_, n) => n + 1);
    /// <inheritdoc/>
    public bool NpcProbed(int npcId) => _npc.ContainsKey(npcId);
    /// <inheritdoc/>
    public void LearnNpcRole(int npcId, int roleMask, int mapId, uint x, uint y)
    {
        // the version moves only when what we know changes (a new NPC, a new role, another map): an NPC seen again is no
        // news, and the service-spot answers keyed on it stay valid
        if (!_npc.TryGetValue(npcId, out var o) || (o.Mask | roleMask) != o.Mask || o.Map != mapId) Interlocked.Increment(ref _npcVersion);
        _npc.AddOrUpdate(npcId, (roleMask, mapId, x, y), (_, o2) => (o2.Mask | roleMask, mapId, x, y));
    }
    private int _npcVersion;
    /// <summary>Changes whenever the known NPCs (their roles or maps) change.</summary>
    public int NpcVersion => Volatile.Read(ref _npcVersion);
    /// <summary>Every NPC with a learned role (any map).</summary>
    public IEnumerable<(int NpcId, int Mask, int Map, uint X, uint Y)> KnownNpcs() => _npc.Select(kv => (kv.Key, kv.Value.Mask, kv.Value.Map, kv.Value.X, kv.Value.Y));
    /// <inheritdoc/>
    public (int NpcId, uint X, uint Y)? KnownNpc(int roleMask, int mapId)
    {
        foreach (var kv in _npc) if ((kv.Value.Mask & roleMask) != 0 && kv.Value.Map == mapId) return (kv.Key, kv.Value.X, kv.Value.Y);
        return null;
    }
    // ---- what NPC shops sell, as their opened lists showed it (host-wide): npc mob id -> where, and the items
    private readonly ConcurrentDictionary<int, (string Map, uint X, uint Y, HashSet<int> Items)> _shops = new();
    /// <summary>A shop list opened by an NPC (mob id) on a map: the list replaces what was known of that NPC.</summary>
    public void ShopOpened(int npcId, string map, uint x, uint y) { _shops[npcId] = (map, x, y, new HashSet<int>()); Interlocked.Increment(ref _shopVersion); }
    private int _shopVersion;
    /// <summary>Changes with every change to the shop catalogue (a list opened or read, an item found coin-priced): what is
    /// derived from it is rebuilt only when this moves.</summary>
    public int ShopVersion => Volatile.Read(ref _shopVersion);
    /// <summary>One item of the NPC's opened list.</summary>
    public void ShopSells(int npcId, int itemId) { if (_shops.TryGetValue(npcId, out var s)) { lock (s.Items) if (s.Items.Add(itemId)) Interlocked.Increment(ref _shopVersion); } }
    // items a shop refused to sell for cen (0x020F "lack of coins": a coin currency), kept apart from the opened lists
    // so a reopened list does not bring them back; persisted with the catalogue (NextM travelled to Rou for the same
    // coin-priced mount after every host restart: the mark lived in the brain's session state)
    private readonly ConcurrentDictionary<(int Npc, int Item), byte> _coinPriced = new();
    /// <summary>The NPC's shop refused this item for lack of coins: it is not sold for cen.</summary>
    public void ShopCoinPriced(int npcId, int itemId) { _coinPriced[(npcId, itemId)] = 1; Interlocked.Increment(ref _shopVersion); }
    /// <summary>Is this item at this NPC known to be sold for coins only?</summary>
    public bool IsCoinPriced(int npcId, int itemId) => _coinPriced.ContainsKey((npcId, itemId));
    /// <summary>Has anyone read this NPC's shop list (its items are known)?</summary>
    public bool ShopRead(int npcId) => _shops.ContainsKey(npcId);
    /// <summary>Every (npc, map, x, y, item) a seen shop sells.</summary>
    public IEnumerable<(int NpcId, string Map, uint X, uint Y, int ItemId)> ShopOffers()
    {
        foreach (var kv in _shops)
        {
            int[] items; lock (kv.Value.Items) items = kv.Value.Items.ToArray();
            foreach (var i in items) yield return (kv.Key, kv.Value.Map, kv.Value.X, kv.Value.Y, i);
        }
    }
    /// <summary>A shop we have read that sells the item for cen (not known coin-priced): its NPC, one on <paramref name="map"/>
    /// when any; -1 none. Indexed per <see cref="ShopVersion"/> (a scan of every list per ask is ~6k offers).</summary>
    public int SellerOf(int itemId, string? map)
    {
        var idx = _sellers;
        if (idx is null || _sellersVersion != ShopVersion)
        {
            var v = ShopVersion;
            var d = new Dictionary<int, List<(int Npc, string Map)>>();
            foreach (var o in ShopOffers())
            {
                if (IsCoinPriced(o.NpcId, o.ItemId)) continue;
                if (!d.TryGetValue(o.ItemId, out var l)) d[o.ItemId] = l = new List<(int, string)>(2);
                l.Add((o.NpcId, o.Map));
            }
            _sellers = idx = d; _sellersVersion = v;
        }
        if (!idx.TryGetValue(itemId, out var list) || list.Count == 0) return -1;
        foreach (var (npc, m) in list) if (map is not null && m == map) return npc;
        return list[0].Npc;
    }
    private Dictionary<int, List<(int Npc, string Map)>>? _sellers; private int _sellersVersion = -1;
    // ---- what drops what, as seen (host-wide, every bot's view): a ground item names the mob or gather node it fell from
    // (DROPEDITEM dropmobhandle). Items no quest row ties to a mob are sourced by it: NextA's Weak Teeth 1 wants Beast
    // Dogtooth, which no QuestData row names a mob for (2026-12-04)
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<int, int>> _droppers = new();
    private int _dropVersion;
    /// <summary>Changes with every new (dropper, item) pair.</summary>
    public int DropVersion => Volatile.Read(ref _dropVersion);
    /// <summary>A mob type (MobInfo id) dropped the item.</summary>
    public void SampleDrop(int mobId, int itemId)
    {
        if (mobId < 0 || itemId <= 0) return;
        var d = _droppers.GetOrAdd(itemId, _ => new ConcurrentDictionary<int, int>());
        var n = d.AddOrUpdate(mobId, 1, (_, v) => v + 1);
        if (n == 1) Interlocked.Increment(ref _dropVersion);
    }
    /// <summary>Has any drop of this mob type been seen (a gather node whose yields are known)? Kept per DropVersion.</summary>
    public bool DropsSeenFrom(int mobId)
    {
        var v = DropVersion;
        var y = _yielders;
        if (y is null || _yieldersVersion != v)
        {
            y = new HashSet<int>();
            foreach (var d in _droppers.Values) foreach (var m in d.Keys) y.Add(m);
            _yielders = y; _yieldersVersion = v;
        }
        return y.Contains(mobId);
    }
    private volatile HashSet<int>? _yielders; private int _yieldersVersion = -1;
    /// <summary>The mob types seen dropping the item, with how many times.</summary>
    public IEnumerable<(int Mob, int Count)> DroppersOf(int itemId)
    {
        if (!_droppers.TryGetValue(itemId, out var d)) yield break;
        foreach (var kv in d) yield return (kv.Key, kv.Value);
    }
    // ... and the deaths of each type seen by the same views: a drop's rate is its drops over these
    private readonly ConcurrentDictionary<int, int> _deathsSeen = new();
    /// <summary>A mob of this type died in view (any killer).</summary>
    public void SampleDeathSeen(int mobId) { if (mobId >= 0) _deathsSeen.AddOrUpdate(mobId, 1, (_, v) => v + 1); }
    /// <summary>Deaths of the type seen.</summary>
    public int DeathsSeen(int mobId) => _deathsSeen.GetValueOrDefault(mobId);
    /// <summary>Serialise the drops seen (JSON: item -> mob -> count; key -1: mob -> deaths seen).</summary>
    public string ExportDrops()
    {
        var d = _droppers.ToDictionary(k => k.Key, k => k.Value.ToDictionary(m => m.Key, m => m.Value));
        d[-1] = _deathsSeen.ToDictionary(k => k.Key, k => k.Value);
        return System.Text.Json.JsonSerializer.Serialize(d);
    }
    /// <summary>Load the drops seen (JSON from <see cref="ExportDrops"/>).</summary>
    public void ImportDrops(string json)
    {
        try
        {
            var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, Dictionary<int, int>>>(json);
            foreach (var (item, mobs) in d ?? new())
            {
                if (item == -1) { foreach (var (mob, n) in mobs) _deathsSeen.AddOrUpdate(mob, n, (_, v) => Math.Max(v, n)); continue; }
                var c = _droppers.GetOrAdd(item, _ => new ConcurrentDictionary<int, int>());
                foreach (var (mob, n) in mobs) c.AddOrUpdate(mob, n, (_, v) => Math.Max(v, n));
            }
            Interlocked.Increment(ref _dropVersion);
        }
        catch (System.Text.Json.JsonException) { }
    }
    /// <summary>One shop's list as last read (empty when never read): ShopOffers copies every shop's list on each call.</summary>
    public int[] ShopItemsOf(int npcId)
    {
        if (!_shops.TryGetValue(npcId, out var s)) return [];
        lock (s.Items) return s.Items.ToArray();
    }
    /// <summary>Serialise the shop catalogue (JSON).</summary>
    public string ExportShops() => System.Text.Json.JsonSerializer.Serialize(_shops.Select(k => { lock (k.Value.Items) return new { npc = k.Key, map = k.Value.Map, x = k.Value.X, y = k.Value.Y, items = k.Value.Items.ToArray(), coins = _coinPriced.Keys.Where(c => c.Npc == k.Key).Select(c => c.Item).ToArray() }; }));
    /// <summary>Load the shop catalogue (JSON from <see cref="ExportShops"/>).</summary>
    public void ImportShops(string json)
    {
        try
        {
            foreach (var e in System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray())
            {
                var npc = e.GetProperty("npc").GetInt32();
                _shops[npc] = (e.GetProperty("map").GetString() ?? "", e.GetProperty("x").GetUInt32(), e.GetProperty("y").GetUInt32(),
                    e.GetProperty("items").EnumerateArray().Select(i => i.GetInt32()).ToHashSet());
                if (e.TryGetProperty("coins", out var coins)) foreach (var c in coins.EnumerateArray()) _coinPriced[(npc, c.GetInt32())] = 1;
            }
        }
        catch (System.Text.Json.JsonException) { }
        Interlocked.Increment(ref _shopVersion);
    }

    /// <summary>Snapshot for persistence and the knowledge endpoint.</summary>
    public object Snapshot(int mobId) => Enum.GetValues<MobFact>().ToDictionary(f => f.ToString(), f => Mob(mobId, f));

    /// <summary>Serialise NPC roles (JSON).</summary>
    public string ExportNpcs() => System.Text.Json.JsonSerializer.Serialize(_npc.Select(k => new { id = k.Key, mask = k.Value.Mask, map = k.Value.Map, x = k.Value.X, y = k.Value.Y }));
    /// <summary>Load NPC roles (JSON from <see cref="ExportNpcs"/>).</summary>
    public void ImportNpcs(string json)
    {
        try
        {
            foreach (var e in System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray())
                _npc[e.GetProperty("id").GetInt32()] = (e.GetProperty("mask").GetInt32(), e.GetProperty("map").GetInt32(), e.GetProperty("x").GetUInt32(), e.GetProperty("y").GetUInt32());
        }
        catch (System.Text.Json.JsonException) { }
    }
}
