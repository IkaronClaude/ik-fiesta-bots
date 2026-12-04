// The Lua helper library (API_SPEC section 2). The [LuaFn] source generator binds these; every function runs on the
// bot's tick thread during the brain step. Return conventions: -1 / nil for "none" (0 is a valid id).
using System.Buffers.Binary;
using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Fiesta.Bot.Services.Logging;

namespace Fiesta.Bot.Api;

/// <summary>Skill tags derived from client ActiveSkill columns (no per-skill table): Damage = a weapon or magic damage
/// value; Heal = effect type 5 (heal amount in SpecialValueA when SpecialIndexA is 1); Aoe = an area with more than
/// one target; Buff/Debuff = an abstate the skill lands on a friend / an enemy (ActiveSkill Last); Self = cast at
/// ourselves (First); Moving = castable while moving; Stun = an enemy state that stops its holder acting (by effect).</summary>
public static class SkillTags
{
    // the client's TargetType values in ActiveSkill First / Last
    private const int TargetEnemy = 0, TargetMe = 1;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> Cache = new();
    /// <summary>Tag mask of a skill.</summary>
    public static int Of(IClientData data, int id)
    {
        if (Cache.TryGetValue(id, out var t)) return t;
        var s = data.Skill(id);
        var m = 0;
        if (s is not null)
        {
            var dmg = s.MaxWc > 0 || s.MaxMa > 0;
            var heal = s.EffectType == 5;
            var sta = s.StaNameA is not ("-" or "") ? s.StaNameA : "";
            if (dmg && !heal) m |= (int)SkillTag.Damage;
            if (heal) m |= (int)SkillTag.Heal;
            if (s.Area > 0 && s.TargetNumber > 1) m |= (int)SkillTag.Aoe;
            // who it is cast at / lands on comes from the skill's own target columns (First / Last), never its range: melee
            // skills all have Range 0 and are cast at an enemy
            if (s.First == TargetMe) m |= (int)SkillTag.Self;
            if (s.IsMovingSkill) m |= (int)SkillTag.Moving;
            // a state landing on an enemy is a debuff (Concussive Charge: no damage, stuns its enemy target), else a buff
            if (sta.Length > 0) m |= s.Last == TargetEnemy ? (int)SkillTag.Debuff : (int)SkillTag.Buff;
            if (sta.Length > 0 && s.Last == TargetEnemy && data is ClientData sd && sd.IsStunStateName(sta)) m |= (int)SkillTag.Stun;
            if (sta.Length > 0 && data is ClientData cd && cd.IsSlowState(sta)) m |= (int)SkillTag.Slow;
            if (s.EffectType == 8) m |= (int)SkillTag.Dispel;
        }
        Cache[id] = m;
        return m;
    }
}

/// <summary>Lua module `self`: our character.</summary>
[LuaModule("self")]
public sealed partial class SelfModule(AgentContext ctx) : ApiModule(ctx)
{
    private SelfState S => Ctx.World.Self;
    /// <summary>Our zone handle, -1 before zone entry.</summary>
    [LuaFn] public int Handle() => S.Handle;
    /// <summary>Character name.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string Name() => S.Name;
    /// <summary>ClassName id.</summary>
    [LuaFn] public int ClassId() => S.ClassId;
    /// <summary>Base class of our class line (from client data).</summary>
    [LuaFn] public int ClassFamily() => S.ClassFamily;
    /// <summary>Level.</summary>
    [LuaFn] public int Level() => S.Level;
    /// <summary>Experience.</summary>
    [LuaFn] public long Exp() => S.Exp;
    /// <summary>Experience needed for the next level (cumulative).</summary>
    [LuaFn] public long ExpNext() => S.NextExp;
    /// <summary>The current level's exp span (next level's start minus this level's start), -1 unknown.</summary>
    [LuaFn] public long ExpSpan() => S.NextExp > S.PrevExp ? S.NextExp - S.PrevExp : -1;
    /// <summary>Exp earned into the current level (what a death can take at most).</summary>
    [LuaFn] public long ExpIntoLevel() => Math.Max(0, S.Exp - S.PrevExp);
    /// <summary>Current HP.</summary>
    [LuaFn] public double Hp() => S.Hp;
    /// <summary>Max HP.</summary>
    [LuaFn] public double MaxHp() => S.MaxHp;
    /// <summary>HP percent.</summary>
    [LuaFn] public double HpPct() => S.HpPct;
    /// <summary>Current SP.</summary>
    [LuaFn] public double Sp() => S.Sp;
    /// <summary>Max SP.</summary>
    [LuaFn] public double MaxSp() => S.MaxSp;
    /// <summary>SP percent.</summary>
    [LuaFn] public double SpPct() => S.SpPct;
    /// <summary>Believed position.</summary>
    [LuaFn] public (double X, double Y) Pos() => S.Pos;
    /// <summary>Is a state on us that stops us acting (a stun, a fear: its no-act action in the client data)?</summary>
    [LuaFn] public bool Disabled() => GameRules.Stunned(Ctx);
    /// <summary>Map short name.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string Map() => Ctx.World.Map.MapName;
    /// <summary>Map id.</summary>
    [LuaFn] public int MapId() => Ctx.World.Map.MapId;
    /// <summary>HP soul stones held.</summary>
    [LuaFn] public int HpStones() => S.HpStones;
    /// <summary>SP soul stones held.</summary>
    [LuaFn] public int SpStones() => S.SpStones;
    /// <summary>Soul stone capacity (HP, SP; -1 unknown).</summary>
    [LuaFn] public (long Hp, long Sp) MaxStones() => S.MaxStones;
    /// <summary>Unspent stat points.</summary>
    [LuaFn] public int StatPoints() => S.StatPoints;
    /// <summary>Fame (-1 unknown).</summary>
    [LuaFn] public long Fame() => S.Fame;
    /// <summary>Resting in the tent now (pitched and acked)?</summary>
    [LuaFn] public bool InTent() => S.TentPitched;
    /// <summary>Damage per second of the damage over time ticking on us now (0 none).</summary>
    [LuaFn] public double DotDps() => S.DotDps(Ctx.Now);
    /// <summary>Ms until the damage over time ticking on us ends (int.MaxValue unknown, 0 none).</summary>
    [LuaFn] public long DotLeftMs() => S.DotLeftMs(Ctx.Now);
    /// <summary>Instance map?</summary>
    [LuaFn] public bool IsInstance() => Ctx.World.Map.IsInstance;
    /// <summary>Facing unit vector.</summary>
    [LuaFn] public (double Dx, double Dy) Facing() => S.Facing;
    /// <summary>Moving now?</summary>
    [LuaFn] public bool Moving() => Ctx.Move.Moving || Ctx.Move.Planning;
    /// <summary>Casting now?</summary>
    [LuaFn] public bool Casting() => Ctx.Combat.Casting(Ctx.Now);
    /// <summary>Mounted?</summary>
    [LuaFn] public bool Mounted() => S.Mounted;
    /// <summary>Dead?</summary>
    [LuaFn] public bool Dead() => S.Dead;
    /// <summary>Hit or hitting within 8 s.</summary>
    [LuaFn] public bool InCombat() => S.InCombat(Ctx.Now);
    /// <summary>Milliseconds since a hit last landed on us (-1 never).</summary>
    /// <summary>Ms since something hit us, -1 never. A damage-over-time tick is no hit: NextA, diseased for 259 s
    /// (StaMob3Disease3), pitched and folded its tent 8 times in Eld, every tick read as 'attacked while resting'
    /// (11:57-11:59).</summary>
    [LuaFn] public double LastHitMs() => S.LastStruckAt < 0 ? -1 : Ctx.Now - S.LastStruckAt;
    /// <summary>Money (seeded at zone entry, never unknown).</summary>
    [LuaFn] public long Money() => S.Money;
    /// <summary>Free bag slots.</summary>
    [LuaFn] public int BagFree() => Ctx.World.Bag.Free;
    /// <summary>Bag size.</summary>
    [LuaFn] public int BagSize() => Ctx.World.Bag.Size;
    /// <summary>Run speed (units/s).</summary>
    [LuaFn] public double RunSpeed() => S.RunSpeed;
    /// <summary>Abstate present?</summary>
    [LuaFn] public bool HasAbstate(int id) => S.HasAbstate(id, Ctx.Now);
    /// <summary>Slowed or rooted right now (an active abnormal state whose client data cuts our speed or stops us):
    /// running away or kiting then loses ground, the fight is the better bet.</summary>
    [LuaFn]
    public bool Slowed()
    {
        if (Ctx.Data is not Fiesta.Bot.Services.ClientData cd) return false;
        for (var i = 0; i < S.AbstateCount; i++)
        {
            var (id, until) = S.AbstateAt(i);
            if (until <= Ctx.Now) continue;
            if (cd.IsSlowStateIndex(id) || cd.IsRootState(id)) return true;
        }
        return false;
    }
    /// <summary>Time left (ms) of the stasis the game put on us with the last revive (we are not attacked while it holds),
    /// 0 none.</summary>
    [LuaFn] public long ReviveGuardMs() { var id = S.ReviveGuardState; if (id < 0) return 0; var v = S.AbstateLeftMs(id, Ctx.Now); return v < 0 ? 0 : v == long.MaxValue ? int.MaxValue : v; }
    /// <summary>Abstate time left (ms), -1 absent.</summary>
    [LuaFn] public long AbstateLeftMs(int id) { var v = S.AbstateLeftMs(id, Ctx.Now); return v == long.MaxValue ? int.MaxValue : v; }
    /// <summary>Displayed stat (not decoded yet: -1).</summary>
    [LuaFn] public double Stat(int statId) => S.Stat(statId);
}

/// <summary>Lua module `ents`: entities in view.</summary>
[LuaModule("ents")]
public sealed partial class EntsModule(AgentContext ctx) : ApiModule(ctx)
{
    private WorldState W => Ctx.World;
    private int Slot(int h) => W.Entities.SlotOf(h);
    private int Collect(double r, int mask, Span<int> dest)
    {
        var (x, y) = W.Self.Pos;
        var n = W.Grid.Query(x, y, r < 0 ? 4000 : r, (EntityKind)mask, W, Ctx.Now, dest);
        for (var i = 0; i < n; i++) dest[i] = W.Entities.HandleOf(dest[i]);
        return n;
    }
    /// <summary>Handles within r, nearest first (mask default HUNTABLE).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok, Alloc = Alloc.Iterator)]
    public LuaIter Near(double r, int mask = 0) { var s = Ctx.Scratch(1024); var n = Collect(r, mask, s); return ApiScope.Iter(s[..n]); }
    /// <summary>Count within r.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)] public int Count(double r, int mask = 0) => Collect(r, mask, Ctx.Scratch(1024));
    /// <summary>Is the entity on a move that leads away from us (still moving, its leg ending more than
    /// <see cref="MovingAwayMargin"/> farther from us than where it is now)? A pull chases it and it does not close: L1Joker
    /// and L1Cleric went for SilverySlimes, SkelWarriors and SkelArchers 560-714 u off that walked away at ~100 u/s,
    /// dropped them 'not closing', rode back to the zone and did it again, 21 go / work rounds in 10 min (RouTemDn01 18:43).</summary>
    [LuaFn]
    public bool MovingAway(int h)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0) return false;
        var (vx, vy) = W.Entities.Velocity(sl, Ctx.Now);
        if (vx == 0 && vy == 0) return false;
        var (x, y) = W.Entities.Pos(sl, Ctx.Now); var (ex, ey) = W.Entities.LegEnd(sl); var (px, py) = W.Self.Pos;
        return MoveController.Dist(px, py, ex, ey) > MoveController.Dist(px, py, x, y) + MovingAwayMargin;
    }
    /// <summary>How much farther a leg must end for its mob to be moving away (bot behaviour: past a step's jitter).</summary>
    public const double MovingAwayMargin = 50;
    /// <summary>Nearest matching handle, -1 none.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int Nearest(int mask = 0, double r = -1)
    {
        var (x, y) = W.Self.Pos;
        var s = W.Grid.Nearest(x, y, r, (EntityKind)mask, W, Ctx.Now);
        return s < 0 ? -1 : W.Entities.HandleOf(s);
    }
    /// <summary>Write handles within r into a caller-owned table; returns n.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public LuaIter Fill(LuaTableArg tbl, double r, int mask = 0) { var s = Ctx.Scratch(1024); var n = Collect(r, mask, s); return ApiScope.Iter(s[..n]); }
    /// <summary>Handle in view?</summary>
    [LuaFn] public bool Exists(int h) => Slot(h) >= 0;
    /// <summary>Kind bits (with Alive / Aggro / Huntable), 0 when not in view.</summary>
    [LuaFn] public int Kind(int h) { var s = Slot(h); return s < 0 ? 0 : (int)W.KindOf(s, Ctx.Now); }
    /// <summary>Mob id, -1 for non-mobs.</summary>
    [LuaFn] public int MobId(int h) { var s = Slot(h); return s < 0 ? -1 : W.Entities.MobId(s); }
    /// <summary>Name (players by name, mobs by MobInfo).</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string? Name(int h) { var s = Slot(h); return s < 0 ? null : W.Entities.NameOf(s); }
    /// <summary>Level (-1 unknown).</summary>
    [LuaFn] public int Level(int h) { var s = Slot(h); return s < 0 ? -1 : W.Entities.Level(s); }
    /// <summary>MobInfo grade type (-1 unknown).</summary>
    [LuaFn] public int Grade(int h) { var s = Slot(h); return s < 0 ? -1 : Ctx.Data.Mob(W.Entities.MobId(s))?.GradeType ?? -1; }
    /// <summary>HP (-1 unknown).</summary>
    [LuaFn] public double Hp(int h) { var s = Slot(h); return s < 0 ? -1 : W.Entities.Hp(s); }
    /// <summary>Max HP (-1 unknown).</summary>
    [LuaFn] public double MaxHp(int h) { var s = Slot(h); return s < 0 ? -1 : W.Entities.MaxHp(s); }
    /// <summary>HP percent (-1 unknown).</summary>
    [LuaFn] public double HpPct(int h) { var s = Slot(h); if (s < 0) return -1; var m = W.Entities.MaxHp(s); return m > 0 ? W.Entities.Hp(s) * 100 / m : -1; }
    /// <summary>Position extrapolated along the last move.</summary>
    [LuaFn] public (double X, double Y) Pos(int h) { var s = Slot(h); return s < 0 ? (-1, -1) : W.Entities.Pos(s, Ctx.Now); }
    /// <summary>Straight-line distance from us (-1 not in view).</summary>
    [LuaFn] public double Dist(int h) { var s = Slot(h); if (s < 0) return -1; var (x, y) = W.Entities.Pos(s, Ctx.Now); return MoveController.Dist(x, y, W.Self.Pos.X, W.Self.Pos.Y); }
    /// <summary>Walkable route length: not computed synchronously in this runtime (-1); use nav.path.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)] public double RouteDist(int h) => -1;
    /// <summary>Facing (nil, nil when never moved).</summary>
    [LuaFn] public (double Dx, double Dy) Facing(int h) { var s = Slot(h); return s >= 0 && W.Entities.Facing(s) is { } f ? f : (0, 0); }
    /// <summary>Velocity (units/s).</summary>
    [LuaFn] public (double Vx, double Vy) Velocity(int h) { var s = Slot(h); return s < 0 ? (0, 0) : W.Entities.Velocity(s, Ctx.Now); }
    /// <summary>Position after ms along the current leg.</summary>
    [LuaFn] public (double X, double Y) PredictPos(int h, int ms) { var s = Slot(h); return s < 0 ? (-1, -1) : W.Entities.Pos(s, Ctx.Now + ms); }
    /// <summary>Dead (corpses stay listed until removed).</summary>
    [LuaFn] public bool IsDead(int h) { var s = Slot(h); return s >= 0 && W.Entities.IsDead(s); }
    /// <summary>A gather object (herb, flower, tree: the client's gather MobInfo types) - it never attacks or sees us.</summary>
    [LuaFn] public bool IsGather(int h) { var s = Slot(h); return s >= 0 && GameRules.IsGather(Ctx, s); }
    /// <summary>Who it targets, -1 unknown.</summary>
    [LuaFn] public int TargetOf(int h) { var s = Slot(h); return s < 0 ? -1 : W.Entities.TargetOf(s); }
    /// <summary>Hit us or targets us (confident).</summary>
    [LuaFn] public bool IsAggroOnUs(int h) { var s = Slot(h); return s >= 0 && (W.KindOf(s, Ctx.Now) & EntityKind.Aggro) != 0; }
    /// <summary>Milliseconds since h last gave up on us - turned back home out of our sight (the leash learner) - and has not
    /// hit or targeted us since; -1 when it has not. A mob running home is no fight: L1Cleric followed a GoblinMage that had
    /// just turned back after a 1,804 u chase, 17 s on foot into its camp, five on it, dead (EldGbl01 02:39:59-02:40:28).</summary>
    [LuaFn]
    public long GaveUpMs(int h)
    {
        var s = Slot(h); if (s < 0) return -1;
        var e = W.Entities; var gave = e.LastGaveUpAt(s);
        if (gave < 0 || e.LastHitUsAt(s) > gave || (e.TargetOf(s) == W.Self.Handle && e.LastTargetAt(s) > gave)) return -1;
        return Ctx.Now - gave;
    }
    /// <summary>Is the entity under a state that stops it attacking and casting (a stun, by its effect)? Stunning one
    /// that already is wastes the stun.</summary>
    [LuaFn]
    public bool Stunned(int h)
    {
        var s = Slot(h);
        if (s < 0 || Ctx.Data is not Fiesta.Bot.Services.ClientData cd) return false;
        var e = W.Entities;
        for (var i = 0; i < e.AbstateCount(s); i++)
        {
            var (id, end) = e.Abstate(s, i);
            if (end > Ctx.Now && cd.IsNoActState(id)) return true;
        }
        return false;
    }
    /// <summary>How long it stays unable to act (its longest stun-like state still running), ms; 0 none. A mount summon
    /// (a cast a hit cancels) fits inside it.</summary>
    [LuaFn]
    public double StunLeftMs(int h)
    {
        var s = Slot(h);
        if (s < 0 || Ctx.Data is not Fiesta.Bot.Services.ClientData cd) return 0;
        var e = W.Entities; long left = 0;
        for (var i = 0; i < e.AbstateCount(s); i++)
        {
            var (id, end) = e.Abstate(s, i);
            if (end > Ctx.Now && cd.IsNoActState(id)) left = Math.Max(left, end - Ctx.Now);
        }
        return left;
    }
    /// <summary>Ms since it last hit us, -1 never.</summary>
    [LuaFn] public long LastHitUsMs(int h) { var s = Slot(h); if (s < 0) return -1; var t = W.Entities.LastHitUsAt(s); return t < 0 ? -1 : Ctx.Now - t; }
    /// <summary>Body size.</summary>
    [LuaFn] public double Body(int h) { var s = Slot(h); return s < 0 ? -1 : W.Entities.BodyOf(s); }
    /// <summary>First position observed.</summary>
    [LuaFn] public (double X, double Y) SpawnPos(int h) { var s = Slot(h); return s < 0 ? (-1, -1) : W.Entities.SpawnPos(s); }
    /// <summary>Where it was last damaged (leash origin), -1,-1 never.</summary>
    [LuaFn] public (double X, double Y) LastHitPos(int h) { var s = Slot(h); return s >= 0 && W.Entities.LastHitPos(s) is { } p ? p : (-1, -1); }
}

/// <summary>Lua module `threat`: aggro and danger estimates over the entities in view.</summary>
[LuaModule("threat")]
public sealed partial class ThreatModule(AgentContext ctx) : ApiModule(ctx)
{
    private WorldState W => Ctx.World;
    private int Count(EntityKind mask, double r) { var (x, y) = W.Self.Pos; return W.Grid.Query(x, y, r, mask, W, Ctx.Now, Ctx.Scratch(1024)); }
    /// <summary>Mobs aggroed on us.</summary>
    [LuaFn] public int OnUs() => Count(EntityKind.Mob | EntityKind.Aggro | EntityKind.Alive, 2500);
    /// <summary>Mobs on us whose type's hits on this character (or its attack interval) were never measured: the burst prices
    /// them by their level band's typical one, a guess.</summary>
    [LuaFn]
    public int UnmeasuredOnUs()
    {
        var s = Ctx.Scratch(1024); var (x, y) = W.Self.Pos;
        var n = W.Grid.Query(x, y, 2500, EntityKind.Mob | EntityKind.Aggro | EntityKind.Alive, W, Ctx.Now, s);
        var k = 0;
        for (var i = 0; i < n; i++)
        {
            var mob = W.Entities.MobId(s[i]);
            if (mob < 0) continue;
            if (Ctx.Hits.Of(Ctx, mob).Samples == 0 || Ctx.Fact(mob, MobFact.AttackInterval).Samples == 0) k++;
        }
        return k;
    }
    /// <summary>Expected damage/s from aggressors (learned hit / interval, -1 unknown).</summary>
    [LuaFn]
    public double IncomingDps()
    {
        var s = Ctx.Scratch(1024); var (x, y) = W.Self.Pos;
        var n = W.Grid.Query(x, y, 2500, EntityKind.Mob | EntityKind.Aggro | EntityKind.Alive, W, Ctx.Now, s);
        double sum = 0;
        for (var i = 0; i < n; i++)
        {
            var mob = W.Entities.MobId(s[i]);
            var hit = Ctx.Hits.Of(Ctx, mob); var iv = Ctx.Knowledge.Mob(mob, MobFact.AttackInterval);
            sum += hit.Samples > 0 ? hit.Value / Math.Max(0.5, (iv.Samples > 0 ? iv.Value : 2000) / 1000.0) : 0;
        }
        return sum;
    }
    /// <summary>Expected damage/s one mob deals us: its type's learned hit / interval, else the measured types of its level
    /// band and grade on average (Burst.LevelPrior); -1 when neither is known yet.</summary>
    [LuaFn]
    public double Dps(int h)
    {
        var s = W.Entities.SlotOf(h);
        if (s < 0) return -1;
        var mob = W.Entities.MobId(s);
        var hit = Ctx.Hits.Of(Ctx, mob); var iv = Ctx.Knowledge.Mob(mob, MobFact.AttackInterval);
        if (hit.Samples > 0) return hit.Value / Math.Max(0.5, (iv.Samples > 0 ? iv.Value : 2000) / 1000.0);
        var lv = W.Entities.Level(s); if (lv <= 0) lv = Ctx.Data.Mob(mob)?.Level ?? -1;
        var (pd, _) = Fiesta.Bot.Api.Burst.LevelPrior(Ctx, lv, Ctx.Data.Mob(mob)?.GradeType ?? -1);
        return pd > 0 ? pd : -1;
    }
    /// <summary>HP/s we can recover (soul stones only so far; -1 unknown).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)] public double SustainableHps() => W.Self.HpStones > 0 ? W.Self.MaxHp * 0.05 : 0;
    /// <summary>The fight is lost: the drain net of what we can heal would kill us within <paramref name="ttdS"/> seconds,
    /// and the attackers would not die first (within <paramref name="killFirst"/> of that time). The old Lua drivers'
    /// outmatched() (OUTMATCH_TTD_S 15, KILL_FIRST_MARGIN 0.6): "time to die before time to kill" alone sent bots
    /// running from fights they were winning (NextA fled at 79 % HP, 00:57).</summary>
    [LuaFn]
    public bool Outmatched(double ttdS = 15, double killFirst = 0.6)
    {
        var dps = IncomingDps() - SustainableHps();
        if (dps <= 0) return false;
        var ttd = W.Self.Hp / dps;
        if (ttd >= ttdS) return false;
        var mine = Ctx.Combat.DpsOut(Ctx.Now);
        double hpLeft = 0; var s = Ctx.Scratch(1024); var (x, y) = W.Self.Pos;
        var n = W.Grid.Query(x, y, 2500, EntityKind.Mob | EntityKind.Aggro | EntityKind.Alive, W, Ctx.Now, s);
        for (var i = 0; i < n; i++) hpLeft += Math.Max(0, W.Entities.Hp(s[i]));
        var ttk = mine > 0 ? hpLeft / mine : double.MaxValue;
        return ttk >= ttd * killFirst;
    }
    /// <summary>Other live mobs within r of h.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int PackAround(int h, double r)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0) return 0;
        var (x, y) = W.Entities.Pos(sl, Ctx.Now);
        var n = W.Grid.Query(x, y, r, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, Ctx.Scratch(1024));
        return Math.Max(0, n - 1);
    }
    /// <summary>Mobs whose detect circle the straight walk to h crosses (unknown detect radius = not counted).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int WouldWake(int h)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0) return 0;
        var (tx, ty) = W.Entities.Pos(sl, Ctx.Now); var (px, py) = W.Self.Pos;
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query((tx + px) / 2, (ty + py) / 2, MoveController.Dist(tx, ty, px, py) / 2 + 600, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        var c = 0;
        for (var i = 0; i < n; i++)
        {
            if (s[i] == sl || (W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) != 0) continue;
            var (mx, my) = W.Entities.Pos(s[i], Ctx.Now);
            if (SegDist(px, py, tx, ty, mx, my) < MobSight.Detect(Ctx, W.Entities.MobId(s[i]))) c++;
        }
        return c;
    }
    private static double SegDist(double ax, double ay, double bx, double by, double px, double py)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        var t = l2 <= 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0, 1);
        return MoveController.Dist(ax + t * dx, ay + t * dy, px, py);
    }
    /// <summary>Target picker score: distance + 300 per mob it would wake + 200 per pack member (lower is better).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public double PullCost(int h)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0) return -1;
        var (x, y) = W.Entities.Pos(sl, Ctx.Now);
        return MoveController.Dist(x, y, W.Self.Pos.X, W.Self.Pos.Y) + 300 * WouldWake(h) + 200 * PackAround(h, 300);
    }
    /// <summary>First-hit damage if we engage h (its pack's average hits).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public double BurstIfEngaged(int h)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0) return 0;
        var hit = Ctx.Hits.Of(Ctx, W.Entities.MobId(sl));
        return (hit.Samples > 0 ? hit.Value : 0) * (1 + PackAround(h, 300));
    }
    /// <summary>Is (x,y) inside h's aggro shape (detect circle offset 0.4 r along its facing; an unmeasured type sees like the pooled estimate)?</summary>
    [LuaFn]
    public bool InAggroShape(int h, double x, double y)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0 || GameRules.IsGather(Ctx, sl)) return false;
        var (cx, cy, r) = DetectCircle(sl);
        return MoveController.Dist(cx, cy, x, y) < r;
    }
    /// <summary>The prior detect radius of a mob type not measured yet.</summary>
    public const double DetectPrior = MobSight.DetectPrior;
    /// <summary>Share of the detect radius the circle's centre sits ahead of the mob along its facing (the game's sight
    /// centre: a cone-like view, ~1.4 r ahead, ~0.6 r behind).</summary>
    public const double SightAhead = MobSight.SightAhead;
    // a mob's detect circle: radius r (learned, else the prior) centred SightAhead * r ahead along its facing; with the
    // facing unknown, a circle of (1 + SightAhead) r round the mob, which holds the shape for every facing
    private (double Cx, double Cy, double R) DetectCircle(int sl) => MobSight.Circle(Ctx, sl);
    /// <summary>Detect radius estimate, -1 unknown.</summary>
    [LuaFn] public double DetectRadius(int h) { var sl = W.Entities.SlotOf(h); return sl < 0 ? -1 : MobSight.Detect(Ctx, W.Entities.MobId(sl)); }

    /// <summary>Where to stand to pull h out of its group alone (operator 2026-12-02: "walk in such a way you only aggro 1-2
    /// enemies of the group, right at the edge of detect range"): a point <paramref name="reach"/> from h (the edge of its
    /// sight for a melee pull, our range for a caster) on ground we can walk to, outside the sight - any facing - of every
    /// other mob that would notice us and is not on us yet, whose straight way from where we stand crosses none of those
    /// sights: the nearest such point; else the one waking the fewest. Walked straight at, a pull crossed the sights of the
    /// pack around its target and the fight with all of them was lost or fled (MasicStaff pairs, Goblin Camp's packs, the
    /// Foxes: L1Mage, NextA, L1Cleric, 2026-12-02). Returns the point and how many others it wakes; (-1, -1, -1) none.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y, int Wakes) PullPoint(int h, double reach)
    {
        var sl = W.Entities.SlotOf(h);
        if (sl < 0 || !(reach > 0) || double.IsInfinity(reach)) return (-1, -1, -1);
        var (tx, ty) = W.Entities.Pos(sl, Ctx.Now); var (px, py) = W.Self.Pos;
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query(tx, ty, reach + PullScan, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        Span<(double X, double Y, double R)> c = stackalloc (double, double, double)[PullOthersMax];
        var cn = 0;
        for (var i = 0; i < n && cn < c.Length; i++)
        {
            var o = s[i];
            if (o == sl || (W.KindOf(o, Ctx.Now) & EntityKind.Aggro) != 0 || !MobSight.Notices(Ctx, o) || GameRules.IsGather(Ctx, o)) continue;
            c[cn++] = MobSight.Circle(Ctx, o, anyFacing: true);
        }
        var mesh = Ctx.Nav.Mesh(W.Map.MapName);
        var (sx, sy) = BlockLayer.ToTile(px, py);
        double bx = -1, by = -1, bd = double.MaxValue; var bw = int.MaxValue;
        for (var k = 0; k < PullAngles; k++)
        {
            var a = 2 * Math.PI * k / PullAngles;
            double x = tx + reach * Math.Cos(a), y = ty + reach * Math.Sin(a);
            if (x < 0 || y < 0) continue;
            if (mesh is not null) { var (gx, gy) = BlockLayer.ToTile(x, y); if (!PathSearch.Reachable(mesh, sx, sy, gx, gy)) continue; }
            var wakes = 0;
            for (var j = 0; j < cn; j++)
                if (MoveController.Dist(c[j].X, c[j].Y, x, y) < c[j].R || SegDist(px, py, x, y, c[j].X, c[j].Y) < c[j].R) wakes++;
            var d = MoveController.Dist(px, py, x, y);
            if (wakes < bw || (wakes == bw && d < bd)) { bx = x; by = y; bw = wakes; bd = d; }
        }
        return bw == int.MaxValue ? (-1, -1, -1) : (bx, by, bw);
    }
    /// <summary>Directions round the target a pull point is looked for in (bot behaviour).</summary>
    public const int PullAngles = 24;
    /// <summary>How far past the pull ring other mobs are looked at (their sight reaches in from there; bot behaviour).</summary>
    public const double PullScan = 1500;
    /// <summary>At most this many other mobs are weighed for a pull point (the nearest the grid returns).</summary>
    public const int PullOthersMax = 64;
    /// <summary>Distance until h gives up the chase, -1 unknown.</summary>
    [LuaFn]
    public double LeashLeft(int h)
    {
        var sl = W.Entities.SlotOf(h); if (sl < 0) return -1;
        var chase = MobSight.ChaseRange(Ctx, W.Entities.MobId(sl));
        if (chase < 0) return -1;
        // measured from its chase anchor: where it was last hit, else its home (EntityTable.ChaseAnchor)
        var (ax, ay) = W.Entities.ChaseAnchor(sl);
        var (x, y) = W.Entities.Pos(sl, Ctx.Now);
        return GameRules.LeashLeft(x, y, ax, ay, chase);
    }
    /// <summary>Family assist radius, -1 unknown.</summary>
    [LuaFn] public double AssistRadius(int h) => -1;
    /// <summary>A point within r that we can walk to (a path exists and is at most <see cref="SafeDetour"/> times the
    /// straight distance) with no known aggro shape covering it (ring search, nearest ring first); -1,-1 none.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) SafeSpot(double r)
    {
        // asked by the rest check on every tick, and each answer is up to 64 points against every mob in view and up to
        // SafeSpotSearches path searches: the same answer stands for SafeSpotCacheMs while we stand near where it was found
        // (L1Archer and L1Cleric's survival ticks over budget in RouCos03's camp, 23:00)
        var (qx, qy) = W.Self.Pos;
        if (r == _safeR && W.Map.MapId == _safeMap && Ctx.Now - _safeAt < SafeSpotCacheMs && MoveController.Dist(qx, qy, _safeQx, _safeQy) < SafeSpotCacheMove)
            return _safe;
        _safe = SafeSpotNow(r); _safeR = r; _safeMap = W.Map.MapId; _safeAt = Ctx.Now; _safeQx = qx; _safeQy = qy;
        return _safe;
    }
    private (double X, double Y) _safe = (-1, -1); private double _safeR = -1, _safeQx, _safeQy; private int _safeMap = -1; private long _safeAt = long.MinValue / 2;
    /// <summary>A spot for a rest: as <see cref="SafeSpot"/>, and clear of the spawn areas of every hostile type that would
    /// notice us, by its sight (any facing) - mobs respawn there, and a tent in their sight is broken off: L1Joker's rest at
    /// 52 % on EldPri02 ended 22 s in when a MiniLips came from 118 u (21:42:27-49). -1,-1 none.</summary>
    /// <remarks>Clear: the spot is also outside every hostile spawn area's sight (false: only the live mobs are cleared - the
    /// farther fallback). A walk for the respawns' sight alone is worth it only to a clear one: L1Mage walked to three
    /// live-clear spots in EldCem02's Ghost spawn and pitched in its sight anyway (22:22:42-54).</remarks>
    /// <remarks>npcClear: the spot also lies farther than this from every NPC and gate in view (the tent's own rule: the
    /// game refuses one near them). Without it the tent's walk clear of a gate took L1Sentinel3 off the respawn-clear spot it
    /// was walking to, 180 u short, into an ArchonJuinor spawn's sight - the tent folded 20 s later (Urg 22:48:09-38).</remarks>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y, bool Clear) RestSpot(double r, double npcClear = 0)
    {
        var (qx, qy) = W.Self.Pos;
        if (r == _restR && npcClear == _restNpc && W.Map.MapId == _restMap && Ctx.Now - _restAt < SafeSpotCacheMs && MoveController.Dist(qx, qy, _restQx, _restQy) < SafeSpotCacheMove)
            return (_rest.X, _rest.Y, _restClear);
        // ... and farther when nothing near is clear: in a dense grind no spot within r cleared even the live mobs, the tent
        // went up in a watcher's sight and folded seconds later (NextA 21:52:39, an ArchonJuinor 89 u later; L1Joker 21:52:18).
        // Twice the reach, clear of the respawns first, else of the live mobs only (each search bounded by SafeSpotSearches)
        _rest = SafeSpotNow(r, spawns: true, npcClear: npcClear);
        if (_rest.X < 0) _rest = SafeSpotNow(2 * r, spawns: true, npcClear: npcClear);
        _restClear = _rest.X >= 0;
        if (_rest.X < 0) _rest = SafeSpotNow(2 * r, npcClear: npcClear);
        _restR = r; _restNpc = npcClear; _restMap = W.Map.MapId; _restAt = Ctx.Now; _restQx = qx; _restQy = qy;
        return (_rest.X, _rest.Y, _restClear);
    }
    private (double X, double Y) _rest = (-1, -1); private double _restR = -1, _restQx, _restQy; private int _restMap = -1; private long _restAt = long.MinValue / 2;
    private bool _restClear; private double _restNpc = -1;
    // the spawn areas of this map whose type would notice us, each with its sight round it (any facing), for one search
    private readonly List<(double X, double Y, double HalfW, double HalfH, double Sight)> _respawn = new();
    private void FillRespawn()
    {
        _respawn.Clear();
        foreach (var a in Ctx.Atlas.SpawnsOn(W.Map.MapId))
        {
            if (Ctx.Data.Mob(a.MobId) is not { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } mi || GameRules.GatherTypes.Contains(mi.Type)) continue;
            if (mi.Level + GameRules.MobIgnoresLevelGap < W.Self.Level) continue;   // it would not set on us
            _respawn.Add((a.X, a.Y, a.HalfW, a.HalfH, MobSight.Detect(Ctx, a.MobId) * (1 + MobSight.SightAhead)));
        }
    }
    /// <summary>Does a spawn area of a hostile type that would notice us have where we stand in its sight (any facing)? A tent
    /// pitched there is broken by the next respawn, with no live mob in view when it goes up: L1Mage's four rests on
    /// EldCem02's Ghost grind each ended when a new Ghost came from 22-218 u (22:14:44-22:15:45).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public bool RespawnSeesHere()
    {
        FillRespawn();
        var (x, y) = W.Self.Pos;
        return InRespawnSight(x, y);
    }
    private bool InRespawnSight(double x, double y)
    {
        foreach (var (ax, ay, hw, hh, sight) in _respawn)
        {
            double dx = Math.Max(0, Math.Abs(x - ax) - hw), dy = Math.Max(0, Math.Abs(y - ay) - hh);
            if (dx * dx + dy * dy < sight * sight) return true;
        }
        return false;
    }
    /// <summary>How long a safe-spot answer stands (bot behaviour).</summary>
    public const long SafeSpotCacheMs = 1000;
    /// <summary>How far we may move before a safe-spot answer is asked again (bot behaviour).</summary>
    public const double SafeSpotCacheMove = 50;
    /// <summary>How many NPCs and gates a spot search keeps clear of (bot behaviour: a town square has fewer in reach).</summary>
    private const int MaxSpotNpcs = 32;
    private (double X, double Y) SafeSpotNow(double r, bool spawns = false, double npcClear = 0)
    {
        if (spawns) FillRespawn();
        // the spot used to be checked walkable at its end only: NextA's flee targets were refused "goal not near walkable
        // ground" / "no path" by the pathfinder and it stood 26 s under two skeletons until it died (RouTemDn01 17:27).
        // Now: the spot's region must be in our connected component of the nav mesh (O(1)), and the first few such
        // spots get a real path search, taken only when the walk is not a long detour round a wall.
        var mesh = Ctx.Nav.Mesh(W.Map.MapName);
        if (mesh is null) return (-1, -1);
        var (px, py) = W.Self.Pos;
        var (ptx, pty) = BlockLayer.ToTile(px, py);
        var ours = mesh.RegionAt(ptx, pty);
        if (ours < 0) return (-1, -1);
        var comp = mesh.Component[ours];
        var s = Ctx.Scratch(1024);
        // the chasers (what is on us): the spot must lie farther from each than we are now, and past where each gives up
        // (its chase distance from where its chase began). The nearest clear spot used to be taken in any direction, 225 u
        // off: NextM's mounted flee re-aimed 8 times in 6 s inside EldCem01's bats, back and forth past its chasers, and
        // died at 100 % -> 0 HP (09:58:24-09:58:30); in RouVal02's Marlone camp it hopped between clear spots until 9
        // were on it (09:20)
        var n = W.Grid.Query(px, py, r + 800, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        Span<double> cxs = stackalloc double[MaxChasers], cys = stackalloc double[MaxChasers], cd = stackalloc double[MaxChasers];
        Span<double> axs = stackalloc double[MaxChasers], ays = stackalloc double[MaxChasers], lim = stackalloc double[MaxChasers];
        var c = 0; var need = 0.0;
        for (var i = 0; i < n && c < MaxChasers; i++)
        {
            if ((W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) == 0) continue;
            var (mx, my) = W.Entities.Pos(s[i], Ctx.Now);
            cxs[c] = mx; cys[c] = my; cd[c] = MoveController.Dist(mx, my, px, py);
            var (ax, ay) = W.Entities.ChaseAnchor(s[i]);
            axs[c] = ax; ays[c] = ay; lim[c] = MobSight.ChaseRange(Ctx, W.Entities.MobId(s[i]));
            // the shortest run that leaves its leash circle (we are inside it while it chases)
            if (lim[c] >= 0) need = Math.Max(need, lim[c] - MoveController.Dist(ax, ay, px, py) + GameRules.PlayerBody);
            c++;
        }
        // rings from the nearest distance that can clear every leash out to r past it (r alone with no leash known)
        double lo = Math.Max(r / 4, need), hi = Math.Max(r, lo + r * 3 / 4);
        // the NPCs and gates a tent must keep clear of (npcClear > 0)
        Span<double> nxs = stackalloc double[MaxSpotNpcs], nys = stackalloc double[MaxSpotNpcs];
        var nc = 0;
        if (npcClear > 0)
        {
            var nn = W.Grid.Query(px, py, hi + npcClear, EntityKind.Npc | EntityKind.Gate, W, Ctx.Now, s);
            for (var i = 0; i < nn && nc < MaxSpotNpcs; i++) { (nxs[nc], nys[nc]) = W.Entities.Pos(s[i], Ctx.Now); nc++; }
        }
        if (hi > r || npcClear > 0) n = W.Grid.Query(px, py, hi + 800, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        var searches = 0;
        for (var ring = 1; ring <= 4; ring++)
            for (var k = 0; k < 16; k++)
            {
                var a = k * Math.PI / 8; var d = lo + (hi - lo) * (ring - 1) / 3;
                double x = px + Math.Cos(a) * d, y = py + Math.Sin(a) * d;
                var ok = true;
                for (var j = 0; j < c && ok; j++)
                    if (MoveController.Dist(cxs[j], cys[j], x, y) <= cd[j]
                        || (lim[j] >= 0 && MoveController.Dist(axs[j], ays[j], x, y) <= lim[j])) ok = false;
                if (!ok) continue;
                var (tx, ty) = BlockLayer.ToTile(x, y);
                var reg = mesh.RegionAt(tx, ty);
                if (reg < 0 || mesh.Component[reg] != comp) continue;
                for (var j = 0; j < nc && ok; j++)
                    if (MoveController.Dist(nxs[j], nys[j], x, y) <= npcClear) ok = false;
                if (!ok) continue;
                for (var i = 0; i < n && ok; i++)
                {
                    if ((W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) != 0) continue;   // the chasers: judged above
                    // a herb or a tree sees nothing: counted, NextA's tent read 'WOOD1 can see this spot and no safe spot is in
                    // reach' 7 times in 10 min (EldCem01 21:44-21:54), and rests were refused beside flowers
                    if (GameRules.IsGather(Ctx, s[i])) continue;
                    var (cx, cy, rad) = DetectCircle(s[i]);
                    if (MoveController.Dist(cx, cy, x, y) < rad) ok = false;
                }
                if (!ok) continue;
                if (spawns && InRespawnSight(x, y)) continue;
                if (searches++ >= SafeSpotSearches) return (-1, -1);
                var path = PathSearch.Find(mesh, px, py, x, y);
                if (path.Status != PathStatus.Ready || path.Partial || path.Length > SafeDetour * d) continue;
                if (PathWakesMobs(path, px, py, s, n)) continue;
                return (x, y);
            }
        return (-1, -1);
    }
    /// <summary>Where to fight <paramref name="target"/> (a mob that disables us: its fear walks us at random, often into
    /// other mobs): a walkable spot within r, reached without a detour or waking a mob on the way, as far as it can be from
    /// every other mob's sight, and among those the one walls close in most (a corner keeps the fear's walk short). The
    /// target follows us there (operator 2026-12-01: fight Robo pushed into a corner as far from other mobs as possible;
    /// after a fear drag it right back). Our own spot is a candidate; (-1, -1) when none is walkable.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) AnchorSpot(int target, double r)
    {
        var mesh = Ctx.Nav.Mesh(W.Map.MapName);
        if (mesh is null) return (-1, -1);
        var (px, py) = W.Self.Pos;
        var (ptx, pty) = BlockLayer.ToTile(px, py);
        var ours = mesh.RegionAt(ptx, pty);
        if (ours < 0) return (-1, -1);
        var comp = mesh.Component[ours];
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query(px, py, r + 1500, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        double bx = px, by = py, best = AnchorScore(mesh, s, n, target, px, py);
        var searches = 0;
        Span<(double X, double Y, double S)> cand = stackalloc (double, double, double)[64];
        var cn = 0;
        for (var ring = 1; ring <= 4; ring++)
            for (var k = 0; k < 16; k++)
            {
                var a = k * Math.PI / 8; var d = r * ring / 4;
                double x = px + Math.Cos(a) * d, y = py + Math.Sin(a) * d;
                var (tx, ty) = BlockLayer.ToTile(x, y);
                var reg = mesh.RegionAt(tx, ty);
                if (reg < 0 || mesh.Component[reg] != comp) continue;
                var sc = AnchorScore(mesh, s, n, target, x, y);
                if (sc > best && cn < cand.Length) cand[cn++] = (x, y, sc);
            }
        // the best first, each checked walkable without a detour or a fresh mob woken on the way
        for (var pass = 0; pass < cn && searches < SafeSpotSearches; pass++)
        {
            var bi = -1;
            for (var i = 0; i < cn; i++) if (cand[i].S > best && (bi < 0 || cand[i].S > cand[bi].S)) bi = i;
            if (bi < 0) break;
            var (x, y, sc) = cand[bi]; cand[bi].S = double.NegativeInfinity;
            searches++;
            var path = PathSearch.Find(mesh, px, py, x, y);
            if (path.Status != PathStatus.Ready || path.Partial || path.Length > SafeDetour * MoveController.Dist(px, py, x, y)) continue;
            if (PathWakesMobs(path, px, py, s, n)) continue;
            bx = x; by = y; best = sc;
            break;
        }
        return (bx, by);
    }
    // a spot's worth for the anchor: its clearance from the nearest other mob's sight (capped at AnchorClearEnough, past
    // which more distance buys nothing) plus AnchorClearEnough / 8 for each of 8 directions walled within AnchorWallProbe
    // (a full ring of walls is worth being clear of every sight)
    private double AnchorScore(Fiesta.Bot.Services.NavMesh mesh, Span<int> mobs, int n, int target, double x, double y)
    {
        var g = AnchorClearEnough;
        for (var i = 0; i < n; i++)
        {
            if (W.Entities.HandleOf(mobs[i]) == target || GameRules.IsGather(Ctx, mobs[i])) continue;
            var (cx, cy, rad) = DetectCircle(mobs[i]);
            g = Math.Min(g, MoveController.Dist(cx, cy, x, y) - rad);
        }
        var w = 0;
        for (var k = 0; k < 8; k++)
        {
            var a = k * Math.PI / 4;
            var (tx, ty) = BlockLayer.ToTile(x + Math.Cos(a) * AnchorWallProbe, y + Math.Sin(a) * AnchorWallProbe);
            if (mesh.RegionAt(tx, ty) < 0) w++;
        }
        return g + w * AnchorClearEnough / 8.0;
    }
    /// <summary>Clearance from every other mob's sight past which a fight spot is clear enough (bot behaviour).</summary>
    public const double AnchorClearEnough = 600;
    /// <summary>How far a wall may be to close a direction in for the anchor's corner (bot behaviour: about a fear's few
    /// steps).</summary>
    public const double AnchorWallProbe = 150;

    // does the walk pass inside the detect radius of a mob that is not on us yet? (the ones on us are what we run from;
    // running past a fresh one drags it along too - operator: the escape must not run through other enemies)
    private bool PathWakesMobs(PathResult path, double px, double py, Span<int> mobs, int n)
    {
        double ax = px, ay = py;
        foreach (var (wx, wy) in path.Waypoints)
        {
            for (var i = 0; i < n; i++)
            {
                if ((W.KindOf(mobs[i], Ctx.Now) & EntityKind.Aggro) != 0 || GameRules.IsGather(Ctx, mobs[i])) continue;
                var (cx, cy, rad) = DetectCircle(mobs[i]);
                // a mob we outrun (mounted) only catches us inside its catch circle - a rider may pass the rest
                rad = Math.Min(rad, MobSight.CatchRadius(Ctx, mobs[i], rad));
                if (SegmentDist(cx, cy, ax, ay, wx, wy) < rad) return true;
            }
            ax = wx; ay = wy;
        }
        return false;
    }
    private static double SegmentDist(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        var t = l2 <= 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0, 1);
        return MoveController.Dist(px, py, ax + t * dx, ay + t * dy);
    }
    /// <summary>Is (x,y) inside the sight of a mob in view that the burst backs off from (its fight, its pack joining, kills
    /// us first)? Mobs of type <paramref name="except"/> (the one we came for), mobs already on us, mobs that would not
    /// notice us and gather objects are not judged. The verdicts are taken once per tick for the mobs in view.
    /// NextA's hunt walked to a FlyingStaff spot 200 u from a KingStaff and four MasicStaffs it had seen 18 s before -
    /// the burst had just refused that very FlyingStaff for those MasicStaffs - and fled from them (EldCem01 21:07:26-38).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public bool SpotHeld(double x, double y, int except, bool swings)
    {
        if (Ctx.Now - _heldAt >= HeldRefreshMs || _heldSwings != swings || W.Map.MapId != _heldMap || _heldWant != except) RefreshHeld(swings, except);
        for (var i = 0; i < _heldN; i++)
            if (_heldMob[i] != except && MoveController.Dist(_heldX[i], _heldY[i], x, y) < _heldR[i]) return true;
        return false;
    }
    /// <summary>The mob in view whose burst refusal holds (x,y) (as <see cref="SpotHeld"/>); -1 none.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int SpotHeldBy(double x, double y, int except, bool swings)
    {
        if (Ctx.Now - _heldAt >= HeldRefreshMs || _heldSwings != swings || W.Map.MapId != _heldMap || _heldWant != except) RefreshHeld(swings, except);
        for (var i = 0; i < _heldN; i++)
            if (_heldMob[i] != except && MoveController.Dist(_heldX[i], _heldY[i], x, y) < _heldR[i]) return _heldH[i];
        return -1;
    }
    /// <summary>Of the held circles covering (x,y) (<see cref="SpotHeldBy"/>), one of a mob that beats us one on one and keeps
    /// pace with us at our speed now (its MobInfo run speed at least ours) - the roamer a grind on foot must leave before it
    /// notices us; -1 none. SpotHeldBy names only the first circle covering the spot: an EarthSpider's, while Robo's (its
    /// walk over a kill counted) covered L1Mage's EldCem02 ring too, and it was noticed and killed (08:10-08:12).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int StrongRoamerAt(double x, double y, int except, bool swings)
    {
        if (Ctx.Now - _heldAt >= HeldRefreshMs || _heldSwings != swings || W.Map.MapId != _heldMap || _heldWant != except) RefreshHeld(swings, except);
        var vb = W.Self.RunSpeed;
        for (var i = 0; i < _heldN; i++)
        {
            if (_heldMob[i] == except || MoveController.Dist(_heldX[i], _heldY[i], x, y) >= _heldR[i]) continue;
            if (!Fiesta.Bot.Api.Burst.OneOnOne(Ctx, _heldMob[i]).Stronger) continue;
            var vm = Ctx.Data.Mob(_heldMob[i]) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
            if (vb > 0 && vm >= vb) return _heldH[i];
        }
        return -1;
    }
    private void RefreshHeld(bool swings, int want)
    {
        _heldAt = Ctx.Now; _heldSwings = swings; _heldMap = W.Map.MapId; _heldWant = want; _heldN = 0;
        // how long one kill of the type we came for keeps us on a spot (our seconds per HP point times its HP): the walk a
        // roamer that beats us can make into sight meanwhile (below)
        // ... and for a grind (no wanted type: it fights its band) our recent kill time over every type. Left at 0, Robo's reach
        // was its sight alone (~200 u) and L1Mage's grind left the zone with Robo 202 u off - noticed a second later, dead in
        // 4 s (EldCem02 04:13:57-04:14:02)
        var stay = want >= 0 && Ctx.Data.Mob(want) is { MaxHp: > 0 } wm ? Fiesta.Bot.Api.Burst.Sph(Ctx) * wm.MaxHp
            : Math.Max(0, W.Economy.RecentAnyKillMs / 1000.0);
        var s = Ctx.Scratch(1024); var (px, py) = W.Self.Pos;
        var n = W.Grid.Query(px, py, HeldView, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        for (var i = 0; i < n && _heldN < MaxHeld; i++)
        {
            var sl = s[i];
            if ((W.KindOf(sl, Ctx.Now) & EntityKind.Aggro) != 0 || !MobSight.Notices(Ctx, sl)) continue;
            var mob = W.Entities.MobId(sl);
            if (Ctx.Data.Mob(mob) is not { } mi || GameRules.GatherTypes.Contains(mi.Type)) continue;
            var p = Fiesta.Bot.Api.Burst.Decide(Ctx, W.Entities.HandleOf(sl), swings);
            if (p.Commit) continue;
            var (cx, cy, r) = MobSight.Circle(Ctx, sl);
            // ... a mob that beats us one on one holds what its roaming reaches while we fight there: its sight for any
            // facing plus its walk (client data) over one kill. Held by its facing sight alone, quest 95's spot 900 u from a
            // roaming WereBearFighter (lv 46, kills L1Archer in 6 s) was free; L1Archer walked there, the bear walked in and
            // it died in a second - its third death to that type in Goblin Camp (EldGbl01 07:35:00-22)
            if (stay > 0 && mi.WalkSpeed > 0 && Fiesta.Bot.Api.Burst.OneOnOne(Ctx, mob).Stronger)
            {
                (cx, cy, r) = MobSight.Circle(Ctx, sl, anyFacing: true);
                r += mi.WalkSpeed * stay;
            }
            _heldX[_heldN] = cx; _heldY[_heldN] = cy; _heldR[_heldN] = r; _heldMob[_heldN] = mob; _heldH[_heldN] = W.Entities.HandleOf(sl);
            _heldN++;
        }
    }
    private long _heldAt = long.MinValue / 2; private bool _heldSwings; private int _heldN, _heldMap = -1, _heldWant = int.MinValue;
    /// <summary>How long the held-spot verdicts stand (bot behaviour): each refresh runs the burst for every noticing mob in
    /// view; refreshed every tick it took L1Archer's and L1Cleric's hunt ticks over budget in RouCos03's camp (23:00).</summary>
    public const long HeldRefreshMs = 1000;
    private readonly double[] _heldX = new double[MaxHeld], _heldY = new double[MaxHeld], _heldR = new double[MaxHeld];
    private readonly int[] _heldMob = new int[MaxHeld], _heldH = new int[MaxHeld];
    /// <summary>Mobs one held-spot check judges (bot behaviour: more than a view holds of noticing mobs).</summary>
    public const int MaxHeld = 48;
    /// <summary>How far round us the held-spot check looks (bot behaviour: the burst's own query radius).</summary>
    public const double HeldView = 2500;
    /// <summary>A safe spot is no escape when the walk to it is longer than this times the straight distance: the escape
    /// runs nearly straight (operator), not round a wall or back through the pack.</summary>
    public const double SafeDetour = 1.25;
    /// <summary>Path searches one safe-spot query may spend (a flee is rare; each search is one A* over the regions).</summary>
    public const int SafeSpotSearches = 6;
    /// <summary>Chasers a safe-spot query judges (bot behaviour: more than ever chase one bot at once).</summary>
    public const int MaxChasers = 16;
}

/// <summary>Lua module `combat`.</summary>
[LuaModule("combat")]
public sealed partial class CombatModule(AgentContext ctx) : ApiModule(ctx)
{
    /// <summary>The HP % below which the brain keeps its heal over time running in a fight (its survive.hotDue line): the
    /// fight's burst credits the HoT from when the fight takes us under it (CombatStats.HotLinePct).</summary>
    [LuaFn] public void HotLine(double pct) => Ctx.World.Fight.HotLinePct = pct;
    /// <summary>The fight judgement's measured paces: our kill time and the damage taken, each real over the model (1 until
    /// measured: CombatStats.KillPaceFactor / IncomingPaceFactor). A quest given up on flights is re-tried once they moved in
    /// our favour (plan.lua).</summary>
    [LuaFn] public (double Kill, double Incoming) Paces() => (Ctx.World.Fight.KillPaceFactor, Ctx.World.Fight.IncomingPaceFactor);
    /// <summary>The type caught us on a kite: it is never kited again and its one-on-one strength stands (Burst.Kites).</summary>
    [LuaFn] public bool MarkNoKite(int mobId) { if (mobId < 0) return false; Ctx.World.Fight.MarkNoKite(mobId); return true; }
    /// <summary>Forget every 'caught us on a kite' mark (they were learned with a kite skill that stopped us).</summary>
    [LuaFn] public int ClearNoKite() => Ctx.World.Fight.ClearNoKite();
    /// <summary>How many times this type's hits have rooted us (the economy record's Roots).</summary>
    [LuaFn] public int Roots(int mobId) => mobId < 0 ? 0 : Ctx.World.Economy.Mob(mobId).Roots;
    /// <summary>May a fight with this type be a kite (Burst.Kites): the kite skill learned, never caught us on one, no spell
    /// reach past its swing, never rooted / stunned / feared us.</summary>
    [LuaFn] public bool Kites(int mobId) => mobId >= 0 && Fiesta.Bot.Api.Burst.Kites(Ctx, mobId);
    /// <summary>Why this type is no kite ('' when it is one): the reason and its measure (Burst.KiteRefusal).</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string KiteRefusal(int mobId) => mobId < 0 ? "" : Fiesta.Bot.Api.Burst.KiteRefusal(Ctx, mobId) ?? "";
    private WorldState W => Ctx.World;
    /// <summary>Are we clearly faster than h (its run speed from MobInfo over ours below MobSight.OutrunRatio) and out of
    /// its reach (its learned swing or spell reach, MobSight.Reach)? A rider passes such a mob: it may see us, it cannot
    /// catch us. Speed alone said so of a D_GoblinMage (reach 552 u, hits ~600) at 246 u: L1Cleric rode on past it and its
    /// hits (450, 494, ...) killed it in 5 s (GblDn01 23:34:16-21).</summary>
    [LuaFn]
    public bool Outruns(int h)
    {
        if (!Faster(h)) return false;
        var s = W.Entities.SlotOf(h);
        var (px, py) = W.Self.Pos; var (mx, my) = W.Entities.Pos(s, Ctx.Now);
        return MoveController.Dist(px, py, mx, my) > MobSight.Reach(Ctx, W.Entities.MobId(s)) + GameRules.PlayerBody;
    }
    /// <summary>Seconds before h, running straight at us, has us in its reach where we stand (its MobInfo run speed, its
    /// learned swing / spell reach); 0 when it already has, +inf when it does not run. A summon (the mount) standing still
    /// is safe when every chaser needs longer than the cast: a flight on foot from slower mobs opens that gap - L1Archer fled
    /// 26 s on foot from three that were 10-15 u/s slower and died, its mount never asked for (EldPri01 03:19:49-03:20:16).</summary>
    [LuaFn]
    public double ReachesUsInS(int h)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return double.PositiveInfinity;
        var mob = W.Entities.MobId(s);
        var vm = Ctx.Data.Mob(mob) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
        var (px, py) = W.Self.Pos; var (mx, my) = W.Entities.Pos(s, Ctx.Now);
        var gap = MoveController.Dist(px, py, mx, my) - MobSight.Reach(Ctx, mob) - GameRules.PlayerBody;
        if (gap <= 0) return 0;
        return vm > 0 ? gap / vm : double.PositiveInfinity;
    }
    /// <summary>Do we ride past h (a trip goes on, no fight): faster than it (Faster) and either out of its reach (Outruns)
    /// or through its reach before its next attack - crossing its whole reach at our speed takes less than its attack
    /// interval (learned, else its level band's). A melee mob at contact is crossed in a fraction of a second: L1Sentinel3 got
    /// off for a slower KaraTempler at 120 u on its trip to a 432k hand-in, fought the pack that came and died (EldPri01
    /// 03:10:07-03:11:37). A caster's long reach is not: a D_GoblinMage (reach 552 u) is why Outruns asks the reach.</summary>
    [LuaFn]
    public bool RidesPast(int h)
    {
        if (!Faster(h)) return false;
        if (Outruns(h)) return true;
        var s = W.Entities.SlotOf(h); var mob = W.Entities.MobId(s);
        // ... and never through the reach of a type that has stunned or rooted us: one hit stops the ride, and a mob met fresh
        // swings as it arrives, not an interval later - L1Joker rode through EldGbl01's goblin camp past a WereBearFighter
        // ('it cannot catch us'), a WereBear's hit stunned it 5 s in the saddle, the goblins came and it died (09:49:08-15)
        var rec = W.Economy.Mob(mob);
        if (rec.DisabledMs > 0 || rec.MaxDisableMs > 0 || rec.Roots > 0 || Ctx.Team.IsDisabler(mob)) return false;
        var crossS = 2 * (MobSight.Reach(Ctx, mob) + GameRules.PlayerBody) / Math.Max(1, W.Self.RunSpeed);
        var iv = Ctx.Fact(mob, MobFact.AttackInterval);
        var ivMs = iv.Samples > 0 && iv.Value > 0 ? iv.Value
            : Ctx.Data.Mob(mob) is { } mi ? Fiesta.Bot.Api.Burst.IntervalPrior(Ctx, mi.Level, mi.GradeType) : -1;
        return ivMs > 0 && crossS < ivMs / 1000.0;
    }
    /// <summary>Do we ride AWAY from h: faster than it (Faster) and the leg we ride now leads away from it (it stands behind or
    /// beside the way, not ahead). Riding on then leaves its reach in a moment, whatever that reach - RidesPast asks the other
    /// case, crossing a reach ahead. Asked as RidesPast alone, L1Cleric's trip north out of EldPriDn01 was given up for a
    /// 670 u flee hop the same way with an Incubus behind it; the hop stopped, the Incubus caught up and hit, and the flight
    /// cancelled the trip out 8 times in 4 min (15:45:58-15:49:19).</summary>
    [LuaFn]
    public bool RidesAway(int h)
    {
        if (!Faster(h) || Ctx.Move.LegTarget is not { } leg) return false;
        var s = W.Entities.SlotOf(h); if (s < 0) return false;
        var (px, py) = W.Self.Pos; var (mx, my) = W.Entities.Pos(s, Ctx.Now);
        double lx = leg.X - px, ly = leg.Y - py, hx = mx - px, hy = my - py;
        return lx * lx + ly * ly > 1 && lx * hx + ly * hy <= 0;
    }
    /// <summary>Are we clearly faster than h (its run speed from MobInfo over ours below MobSight.OutrunRatio), wherever it
    /// stands? A flight rides AWAY from such a mob even from inside its reach - out of it in a moment, where getting off to
    /// fight a lost burst is the death: L1Archer, mounted, met a lv-70 RedStonie at contact (in its reach, so not 'outrun'),
    /// got off, cast at it, fled on foot 1.6 s later and died under it and an ElfKnightSoul (EldPriDn01 01:49:46-51).
    /// (Riding ON past along a trip stays with Outruns: the route may lead deeper into its reach.)</summary>
    [LuaFn]
    public bool Faster(int h)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return false;
        var vb = W.Self.RunSpeed;
        var vm = Ctx.Data.Mob(W.Entities.MobId(s)) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
        return vb > 0 && vm > 0 && vm / vb < MobSight.OutrunRatio;
    }
    /// <summary>Would we be clearly faster than h on foot - our foot run speed (SelfState.FootRunSpeed, the last measured off
    /// the mount) against its MobInfo run speed, below MobSight.OutrunRatio - even while in the saddle? The kite asks it before
    /// it gets off for a train behind the saddle (escape.lua: a kite on foot works only against what we outrun on foot).</summary>
    [LuaFn]
    public bool FasterOnFoot(int h)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return false;
        var vb = W.Self.Mounted ? W.Self.FootRunSpeed : W.Self.RunSpeed;
        var vm = Ctx.Data.Mob(W.Entities.MobId(s)) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
        return vb > 0 && vm > 0 && vm / vb < MobSight.OutrunRatio;
    }
    /// <summary>Does h keep pace with us (its run speed from MobInfo at least ours)? Such a mob stays on us through a run
    /// on foot - an EarthSpider (133 against our 120) hit L1Cleric at full rate through a 45 s flight (EldCem02 11:42:38).</summary>
    [LuaFn]
    public bool KeepsPace(int h)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return false;
        var vb = W.Self.RunSpeed;
        var vm = Ctx.Data.Mob(W.Entities.MobId(s)) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
        return vb > 0 && vm > 0 && vm >= vb;
    }
    /// <summary>Does h run faster than we do (its MobInfo run speed above ours)? Not a pace-keeper: no straight run sheds it,
    /// it closes in and swings - L1Joker's flight on foot from GoblinCaptains (127 against our 120) read 'keeps pace' while
    /// one caught it and stunned it 5 s mid-run (EldGbl01 22:52:35).</summary>
    [LuaFn]
    public bool Outpaces(int h)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return false;
        var vb = W.Self.RunSpeed;
        var vm = Ctx.Data.Mob(W.Entities.MobId(s)) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
        return vb > 0 && vm > vb;
    }
    /// <summary>Auto-attack reach against h: (body + weapon reach) * 1.25.</summary>
    [LuaFn] public double BashReach(int h) { var s = W.Entities.SlotOf(h); return s < 0 ? -1 : GameRules.Attackable(Ctx, s) + GameRules.ClientSlack; }
    /// <summary>The client's attackable distance to h: where it walks to (this - 1) before swinging.</summary>
    [LuaFn] public double Attackable(int h) { var s = W.Entities.SlotOf(h); return s < 0 ? -1 : GameRules.Attackable(Ctx, s); }
    /// <summary>The client's skillable distance for a skill on h: where it walks to (this - 1) before casting.</summary>
    [LuaFn] public double Skillable(int skill, int h) { var s = W.Entities.SlotOf(h); return GameRules.Skillable(Ctx, Ctx.Data.Skill(skill), s); }
    /// <summary>Skill reach against h.</summary>
    [LuaFn] public double SkillReach(int skill, int h) { var s = W.Entities.SlotOf(h); return GameRules.Skillable(Ctx, Ctx.Data.Skill(skill), s) + GameRules.ClientSlack; }
    /// <summary>Within reach to bash h: the start reach (body + weapon reach) when not already bashing h, the keep reach
    /// ((body + weapon reach) * 1.25) while a swing stream on h runs.</summary>
    [LuaFn]
    public bool InBashReach(int h)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return false;
        var (x, y) = W.Entities.Pos(s, Ctx.Now);
        var keep = Ctx.Combat.Bashing && Ctx.Combat.BashTarget == h;
        var reach = GameRules.Attackable(Ctx, s) + (keep ? GameRules.ClientSlack : GameRules.SwingStartSlack);
        // the game just refused swing starts on h from where we stood (its position of h differs from ours while h
        // moves): count it in reach only well inside, so the caller closes in instead of restarting from the edge
        if (!keep && Ctx.Combat.RefusedTarget == h && Ctx.Now - Ctx.Combat.RefusedAt < 5000) reach *= 0.6;
        // a ranged swing across an attack block is not in reach: the caller closes in until the line clears
        return MoveController.Dist(x, y, W.Self.Pos.X, W.Self.Pos.Y) <= reach && GameRules.SwingLineClear(Ctx, s);
    }
    /// <summary>The reach to start a swing on h (body + weapon reach).</summary>
    [LuaFn] public double BashStartReach(int h) { var s = W.Entities.SlotOf(h); return s < 0 ? -1 : GameRules.Attackable(Ctx, s) + GameRules.SwingStartSlack; }
    /// <summary>Line of fire to h (attack-block layer).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)] public bool Los(int h) { var s = W.Entities.SlotOf(h); if (s < 0) return false; var (x, y) = W.Entities.Pos(s, Ctx.Now); return GameRules.LineOfFire(Ctx.Nav.Layer(W.Map.MapName), W.Self.Pos.X, W.Self.Pos.Y, x, y); }
    /// <summary>Our selection.</summary>
    [LuaFn] public int Target() => Ctx.Combat.Target;
    /// <summary>Battle mode asserted.</summary>
    [LuaFn] public bool BattleMode() => W.Self.BattleMode;
    /// <summary>Auto-attacking.</summary>
    [LuaFn] public bool Bashing() => Ctx.Combat.Bashing;
    /// <summary>Auto-attack target, -1 none.</summary>
    [LuaFn] public int BashTarget() => Ctx.Combat.BashTarget;
    /// <summary>Ms since our last landed swing, -1 none.</summary>
    [LuaFn] public long LastSwingMs() => Ctx.Combat.LastSwingAt < 0 ? -1 : Ctx.Now - Ctx.Combat.LastSwingAt;
    /// <summary>Ms until our running swing is over (the game refuses a mount while it runs, 0x10C3), 0 none.</summary>
    [LuaFn] public long SwingLeftMs() => Ctx.Combat.SwingLeftMs(Ctx);
    /// <summary>Our damage/s over the current fight.</summary>
    [LuaFn] public double DpsOut() => Ctx.Combat.DpsOut(Ctx.Now);
    /// <summary>Casts the game started (its cast start for us) and casts it refused, since the bot started: a fight's
    /// count is the difference across the fight.</summary>
    [LuaFn] public (int Started, int Refused) CastCounts() => ((int)Ctx.Combat.CastsStarted, (int)Ctx.Combat.CastsRefused);
    /// <summary>The burst decision for target h (Burst.Decide): commit?, time to kill and to die (s, inf = never), the
    /// first skill of the plan (-1 none: swings only / nothing). <paramref name="swings"/>: this character auto-attacks.</summary>
    /// <summary>Does a mob type beat us one on one at our full HP (Burst.OneOnOne): stronger?, our time to kill it and its
    /// time to kill us (s; -1 when not measured yet).</summary>
    [LuaFn] public (bool Stronger, double Ttk, double Ttd) OneOnOne(int mobId) => Fiesta.Bot.Api.Burst.OneOnOne(Ctx, mobId);
    [LuaFn] public (bool Commit, double Ttk, double Ttd, int First) Burst(int h, bool swings = false)
    { var p = Decided(h, swings, false, true); return (p.Commit, p.TtkS, p.TtdS, p.FirstSkill); }
    /// <summary>The burst decision for target h fought from (x,y) - a pull point (threat.pullPoint): who joins and when each
    /// attacker arrives judged from there. Not memoised (asked once per target and pull point).</summary>
    [LuaFn] public (bool Commit, double Ttk, double Ttd) BurstAt(int h, bool swings, double x, double y)
    { var p = Fiesta.Bot.Api.Burst.Decide(Ctx, h, swings, fightX: x, fightY: y); return (p.Commit, p.TtkS, p.TtdS); }

    // the burst decision once per (target, form) per tick: the world does not change within a tick, and the brain asks it
    // of the same mobs several times a tick (the aggro pick, the pull pick, the clear-win check). Each costs 0.2-0.34 ms
    // among ten mobs; asked per candidate and again per check, L1Cleric's combat layer overran its 2 ms budget three
    // times in 14 s in a ValDn01 pack, halted, and the bot died with no combat logic running (04:22:51-54)
    private long _burstTick = long.MinValue;
    private readonly Dictionary<long, Fiesta.Bot.Api.Burst.Plan> _burstMemo = new();
    internal Fiesta.Bot.Api.Burst.Plan Decided(int h, bool swings, bool atContact, bool joiners)
    {
        if (_burstTick != Ctx.Now) { _burstTick = Ctx.Now; _burstMemo.Clear(); }
        var key = ((long)h << 3) | (swings ? 1L : 0) | (atContact ? 2L : 0) | (joiners ? 4L : 0);
        if (_burstMemo.TryGetValue(key, out var p)) return p;
        p = Fiesta.Bot.Api.Burst.Decide(Ctx, h, swings, atContact: atContact, joiners: joiners);
        _burstMemo[key] = p;
        return p;
    }
    /// <summary>The burst decision as if we stood within reach of h already (no walk in): the fight itself. An infinite
    /// ttk from <see cref="Burst"/> says only that we die first, the walk included; this asks whether the fight is ever
    /// ours. A melee bot never walks up to a mob it refuses, so a 'beyond us' judged within its swing reach was never
    /// judged: L1Cleric (lv 21, 450 HP) stood 3 min by quest 38's Mara (lv 19 elite, 5458 HP) (RouCos03 21:45-21:48).</summary>
    /// <para><paramref name="joiners"/> false: the type alone, one on one - what 'beyond us' asks. With the joiners a dense
    /// camp read every type of it 'beyond us' (L1Archer marked 8 types of RouCos03 at level 21 and pulled nothing).</para>
    [LuaFn] public (bool Commit, double Ttk, double Ttd, int First) BurstAtContact(int h, bool swings = false, bool joiners = true)
    { var p = Decided(h, swings, true, joiners); return (p.Commit, p.TtkS, p.TtdS, p.FirstSkill); }
    /// <summary>The burst decision on the fight already on us: what has us (targets us, hits us) and the target, no joiner
    /// predicted. The flee's question - is the fight we are in lost - not the pull's: a predicted joiner made L1Archer flee
    /// at 100 % HP from a LittleLizardMan at 24 % that was on it (RouCos03 22:36:40).</summary>
    [LuaFn] public (bool Commit, double Ttk, double Ttd, int First) BurstOnUs(int h, bool swings = false)
    { var p = Decided(h, swings, false, false); return (p.Commit, p.TtkS, p.TtdS, p.FirstSkill); }
    /// <summary>A desync re-sync is under way (a step out and back that makes the game re-send where it holds us and the
    /// target): the melee's own walk and swing requests wait for it.</summary>
    [LuaFn] public bool Resyncing() => Ctx.Combat.Resyncing;
    /// <summary>The burst plan as text for a log line: the verdict, why, and the planned sequence (allocates: call it
    /// only when logging).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)] public string BurstText(int h, bool swings = false)
    {
        var sb = new System.Text.StringBuilder(); var on = new System.Text.StringBuilder();
        var p = Fiesta.Bot.Api.Burst.Decide(Ctx, h, swings, sb, on);
        // (the pack's end too: 'COMMIT: ttk 7.1 s vs ttd 8.8 s' on a Nox with four joining did not say when the fight would
        // be over, and L1Cleric fell to 2 % in it - Urg 12:28:45)
        return $"{(p.Commit ? "COMMIT" : "BACK OFF")} ({p.Why}): ttk {p.TtkS:0.0} s, all dead {p.AllDeadS:0.0} s vs ttd {p.TtdS:0.0} s{(p.UnknownAttackers > 0 ? $", {p.UnknownAttackers} attacker(s) not measured yet" : "")}; dps from [{on}]; plan{sb}";
    }
    /// <summary>Seconds to die at the incoming dps (-1 none incoming).</summary>
    [LuaFn] public double TimeToDie() { var dps = ((ThreatModule)ApiScope.Modules![ThreatModule.__ModuleIndex]).IncomingDps(); return dps <= 0 ? -1 : W.Self.Hp / dps; }
    /// <summary>Kills this session.</summary>
    /// <summary>Our kills of every type over the economy record's life - monotonic across relogs and host restarts (rounds
    /// are measured as differences of it).</summary>
    [LuaFn] public int Kills() => W.Economy.TotalKills;
    /// <summary>The HP stone's cooldown as measured (the shortest gap between two of our stones, ms; -1 not measured yet).</summary>
    [LuaFn] public double StoneGapMs() => W.Fight.StoneGap;
    /// <summary>HP an HP stone restores as measured (its uncapped heals' mean), 0 not measured yet.</summary>
    [LuaFn] public double StoneHeal() => W.Fight.StoneHeal.N > 0 ? W.Fight.StoneHeal.Mean : 0;
    /// <summary>Is an HP stone's heal on its way (taken by the game, its HP not come yet)?</summary>
    [LuaFn] public bool StoneLanding() => W.Fight.StoneLanding(Ctx.Now);
    /// <summary>Ms until the next HP stone can be used by the measured gap (0 ready, -1 gap not measured yet).</summary>
    [LuaFn] public double StoneWaitMs()
    {
        var f = W.Fight;
        if (f.StoneGap < 0) return -1;
        return f.LastStoneAt < 0 ? 0 : Math.Max(0, f.StoneGap - (Ctx.Now - f.LastStoneAt));
    }
}

/// <summary>Lua module `skills`.</summary>
[LuaModule("skills")]
public sealed partial class SkillsModule(AgentContext ctx) : ApiModule(ctx)
{
    private IClientData D => Ctx.Data;
    private SkillBook B => Ctx.World.Skills;

    /// <summary>Skills we are behind on: skill families where a buyable skill book (ItemInfo row named like an
    /// ActiveSkill row, a BuyPrice, demand level at most ours) for our class teaches a higher rank than the highest we
    /// know (a family we lack entirely counts too; production lines left out - no damage / heal / buff / debuff / slow /
    /// stun tag, the Spell Scroll and Recipe tiers - they are a choice of field, not power).
    /// Cached per (level, learned count); each recompute logs the families and ranks behind.</summary>
    [LuaFn]
    public int Behind()
    {
        var lv = Ctx.World.Self.Level; var known = B.Learned.Count; var cls = Ctx.World.Self.ClassId; var fame = Ctx.World.Self.Fame;
        // the class is part of the key: a promotion opens the new class's skills at the same level (NextA, 19:27:28)
        if (_behindLv == lv && _behindKnown == known && _behindClass == cls && _behindFame == fame) return _behind;
        var n = 0; var nClass = 0;
        if (Ctx.Data is ClientData cd)
        {
            var byInx = cd.Skills.GroupBy(x => x.InxName).ToDictionary(g => g.Key, g => g.First());
            var top = new Dictionary<string, ActiveSkillRow>();
            var book = new Dictionary<string, ItemInfoRow>();
            foreach (var i in cd.AllItems)
                // a book priced in fame we do not have is not ours to buy yet (Vitality [02] kept NextA touring every skill
                // master of three maps after level 34, 10:05-10:24, none selling it to us)
                if (i.BuyPrice > 0 && i.DemandLevel <= lv && (fame < 0 || i.BuyFame <= fame) && i.InxName is { Length: > 0 } && byInx.TryGetValue(i.InxName, out var sk)
                    && cd.Produce(sk.Id) is null && (SkillTags.Of(cd, sk.Id) & PowerTags) != 0 && cd.ClassAllowed(sk.UseClass, Ctx.World.Self.ClassId) != false
                    && (!top.TryGetValue(sk.Family, out var t) || sk.Step > t.Step))
                { top[sk.Family] = sk; book[sk.Family] = i; }
            var parts = new List<string>();
            foreach (var (fam, sk) in top)
            {
                var have = HighestRank(fam);
                var haveStep = have >= 0 ? D.Skill(have)?.Step ?? 0 : 0;
                if (sk.Step > haveStep)
                {
                    n++; parts.Add($"{sk.Name} {haveStep}->{sk.Step}");
                    if (book.TryGetValue(fam, out var bk) && cd.ClassRestricted(bk.UseClass)) nClass++;
                }
            }
            // (a Note: it is worked out once per level / skill learned / class / fame, and it is what sends a bot touring
            // masters - L1Sentinel3 asked every NPC of Eld for 'our books' at 61 and nothing in the tail said which, 02:00)
            Ctx.Log.Text(LogCategory.Script, LogLevel.Note, $"skills behind at level {lv}: {n} [{string.Join(", ", parts)}]", CallingLayer);
        }
        _behindLv = lv; _behindKnown = known; _behindClass = cls; _behindFame = fame; _behind = n; _behindClassOnly = nClass;
        return n;
    }
    /// <summary>Of <see cref="Behind"/>, the families whose book is for some classes only (ClientData.ClassRestricted): the
    /// books a class's skill master sells. A book every class reads names no master - 'Fire Elixirs [01]' (no shop list we
    /// know sells it) sent L1Archer on a 4-min tour of eight never-asked NPCs on Urg and Eld at level 66 while a 308k
    /// hand-in waited a minute away (22:27:47-22:31:28), and L1Joker before it.</summary>
    [LuaFn] public int BehindClass() { Behind(); return _behindClassOnly; }
    private int _behindClassOnly;
    private int _behindLv = -1, _behindKnown = -1, _behindClass = -1, _behind;
    private long _behindFame = -1;
    /// <summary>The tags of a skill that adds power (a production line - scrolls, recipes of any tier - has none).</summary>
    internal const int PowerTags = (int)(SkillTag.Damage | SkillTag.Heal | SkillTag.Buff | SkillTag.Debuff | SkillTag.Slow | SkillTag.Stun);
    /// <summary>Learned?</summary>
    [LuaFn] public bool Has(int id) => B.Has(id);
    /// <summary>The skill that must be learned before this one (client ActiveSkill DemandSk), -1 none. NextA bought Whirlwind
    /// Attack [02] with no [01] learned: the game refused the book (0x070C) and the family stayed unlearned at level 68
    /// ('skills behind: Whirlwind Attack [02] 0->2', 22:13-23:31).</summary>
    [LuaFn] public int Demand(int id) => D.Skill(id) is { DemandSk: { Length: > 0 } inx } && inx != "-" && D.SkillByInx(inx) is { } p ? p.Id : -1;
    /// <summary>Learned skills (highest rank per family) with all tags of the mask.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On, Alloc = Alloc.Iterator)]
    public LuaIter List(int mask = 0)
    {
        var s = Ctx.Scratch(1024); var n = 0;
        var learned = B.Learned;
        for (var i = 0; i < learned.Count && n < s.Length; i++)
        {
            var id = learned[i];
            if (mask != 0 && (SkillTags.Of(D, id) & mask) != mask) continue;
            if (HighestRank(D.Skill(id)?.Family) != id) continue;
            s[n++] = id;
        }
        return ApiScope.Iter(s[..n]);
    }
    private int HighestRank(string? family)
    {
        if (family is null) return -1;
        int best = -1, bestStep = -1;
        var learned = B.Learned;
        for (var i = 0; i < learned.Count; i++)
            if (D.Skill(learned[i]) is { } r && r.Family == family && r.Step > bestStep) { bestStep = r.Step; best = r.Id; }
        return best;
    }
    /// <summary>The usable skill with the tags that has the highest expected damage (or heal) against the target.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)]
    public int Best(int mask, int target)
    {
        var best = -1; double bestV = -1;
        var learned = B.Learned;
        for (var i = 0; i < learned.Count; i++)
        {
            var id = learned[i];
            if ((SkillTags.Of(D, id) & mask) != mask || GameRules.CanUse(Ctx, id, target) != CanUseReason.Ok) continue;
            var sk = D.Skill(id)!;
            var v = (double)Math.Max(sk.MaxWc + sk.MaxMa, sk.SpecialIndexA == 1 ? sk.SpecialValueA : 0);
            if (v > bestV) { bestV = v; best = id; }
        }
        return best;
    }
    /// <summary>The generic, objective check: learned, cooldown (+ group), SP, HP, state, mount, cast bar, range with
    /// body and tolerance, line of fire. Global alias `canUse`.</summary>
    [LuaFn(GlobalAlias = "canUse")] public bool CanUse(int id, int target) => GameRules.CanUse(Ctx, id, target) == CanUseReason.Ok;
    /// <summary>First failing check (skills.R_* code) and its text.</summary>
    [LuaFn(Alloc = Alloc.Small)]
    public (int Code, string Text) WhyNot(int id, int target) { var r = GameRules.CanUse(Ctx, id, target); return ((int)r, r.ToString()); }
    /// <summary>Cooldown and group only.</summary>
    [LuaFn] public bool Ready(int id) => B.ReadyInMs(id, D.Skill(id)?.DelayGroup ?? 0, Ctx.Now) == 0;
    /// <summary>Ms until ready.</summary>
    [LuaFn] public long ReadyInMs(int id) => B.ReadyInMs(id, D.Skill(id)?.DelayGroup ?? 0, Ctx.Now);
    /// <summary>SP and HP cost.</summary>
    [LuaFn] public (int Sp, int Hp) Cost(int id) => D.Skill(id) is { } s ? (s.Sp, s.Hp) : (-1, -1);
    /// <summary>Cast time (ms).</summary>
    [LuaFn] public int CastTimeMs(int id) => D.Skill(id)?.CastTimeMs ?? -1;
    /// <summary>Cooldown (ms).</summary>
    [LuaFn] public int CooldownMs(int id) => D.Skill(id)?.DelayMs ?? -1;
    /// <summary>Range (raw data value).</summary>
    [LuaFn] public int Range(int id) => D.Skill(id)?.Range ?? -1;
    /// <summary>Area (raw data value).</summary>
    [LuaFn] public int Area(int id) => D.Skill(id)?.Area ?? -1;
    /// <summary>The most targets the skill lands on (ActiveSkill TargetNumber), -1 unknown.</summary>
    [LuaFn] public int Targets(int id) => D.Skill(id)?.TargetNumber ?? -1;
    /// <summary>Castable while moving.</summary>
    [LuaFn] public bool IsMoving(int id) => D.Skill(id)?.IsMovingSkill ?? false;
    /// <summary>Cast on the run: a moving skill (IsMovingSkill) with no cast time. One with a cast time stops us at its start
    /// whatever its moving flag (operator 2026-12-04: Multi-Shot, IsMovingSkill 1 and a 1,450 ms cast, 'stops you at cast
    /// start kinda like fighter moves') - picked as the archer's kite skill for it, every cast of it stood the kite still.</summary>
    [LuaFn] public bool OnTheRun(int id) => D.Skill(id) is { IsMovingSkill: true, CastTimeMs: <= 0 };
    /// <summary>Has all tags of the mask.</summary>
    [LuaFn] public bool HasTag(int id, int tag) => (SkillTags.Of(D, id) & tag) == tag;
    /// <summary>Tag mask.</summary>
    [LuaFn] public int Tags(int id) => SkillTags.Of(D, id);
    /// <summary>Family id (the lowest skill id of the family that we know), -1 unknown.</summary>
    [LuaFn] public int Family(int id) => D.Skill(id) is { } s ? id - (s.Step - 1) : -1;
    /// <summary>Rank (step) within the family.</summary>
    [LuaFn] public int Rank(int id) => D.Skill(id)?.Step ?? -1;
    /// <summary>Highest learned rank of the family of a skill id, -1 none.</summary>
    [LuaFn] public int HighestRank(int familyOrSkill) => HighestRank(D.Skill(familyOrSkill)?.Family);
    /// <summary>Expected heal amount (heal skills).</summary>
    [LuaFn] public double HealAmount(int id) => D.Skill(id) is { SpecialIndexA: 1 } s ? s.SpecialValueA : 0;
    /// <summary>The skill's name (ActiveSkill Name), "" unknown: for log lines.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string Name(int id) => D.Skill(id)?.Name ?? "";
    /// <summary>The abnormal state the skill lands on its target (ActiveSkill StaNameA, as the wire numbers it), -1 none:
    /// a heal over time or a buff is on us while that state is (self.abstateLeftMs).</summary>
    [LuaFn]
    public int State(int id)
    {
        if (D.Skill(id) is not { } s || s.StaNameA is "-" or "" || D is not Fiesta.Bot.Services.ClientData cd) return -1;
        return cd.StateIndexByName(s.StaNameA);
    }
    /// <summary>How far a skill carries its caster (special index 25 in the client's ActiveSkill: Blink, Light Jump, the
    /// teleport charm, Advent), 0 when it does not. Measured: Advent (300) took L1Sentinel 279 u along the line to its target
    /// 39 u away - through it and on (EldPri01 05:42:45).</summary>
    [LuaFn] public double MovesUs(int id) => D.Skill(id) is { SpecialIndexA: 25 } s ? s.SpecialValueA : 0;
    /// <summary>Damage estimate (the skill's damage values; armour not applied yet).</summary>
    [LuaFn] public double DamageEstimate(int id, int h) => D.Skill(id) is { } s ? (s.MinWc + s.MaxWc + s.MinMa + s.MaxMa) / 2.0 : 0;
    /// <summary>Empower levels (not decoded yet: zeros).</summary>
    [LuaFn] public (int Dmg, int Sp, int Dur, int Cd) Empower(int id) => B.Empower(id);
    /// <summary>The empower points each category of the skill takes at most (client ActiveSkill: damage, SP, keep time,
    /// cool time; 0 = not empowerable there).</summary>
    [LuaFn] public (int Dmg, int Sp, int Dur, int Cd) EmpowerMax(int id) => D.Skill(id) is { } s ? s.EmpowerMax : (0, 0, 0, 0);
    /// <summary>Free empower points, -1 not seen yet.</summary>
    [LuaFn] public int FreeEmpower() => B.FreeEmpower;
}

/// <summary>Lua module `act`: actions return an action id at once (-1 = rejected; act.lastRejection() says why).</summary>
[LuaModule("act")]
public sealed partial class ActModule(AgentContext ctx) : ApiModule(ctx)
{
    private readonly Intent[] _one = new Intent[1];
    private int Id(ActionId a) => a.Value;
    private int One(ActionKind k, long a0, long a1, in Intent i) { _one[0] = i; return Ctx.Actions.Issue(k, CallingLayer, a0, a1, _one).Value; }
    /// <summary>Cast at an object (target/mode/face/stop sequencing included).</summary>
    [LuaFn] public int Cast(int skill, int h) => Id(Ctx.Combat.Cast(skill, h, CallingLayer, Ctx));
    /// <summary>As <see cref="Cast"/>, on a run of our own (a kite, a flight): a moving skill is not stopped for because the leg
    /// heads the target's way (only the client's own walk into range stops for it).</summary>
    [LuaFn] public int CastOnRun(int skill, int h) => Id(Ctx.Combat.Cast(skill, h, CallingLayer, Ctx, onRun: true));
    /// <summary>Ground cast.</summary>
    [LuaFn] public int CastAt(int skill, double x, double y) => Id(Ctx.Combat.CastAt(skill, x, y, CallingLayer, Ctx));
    /// <summary>Auto-attack h (walk into bash reach first).</summary>
    [LuaFn] public int Bash(int h) => Id(Ctx.Combat.Bash(h, CallingLayer, Ctx));
    /// <summary>Stop auto-attack.</summary>
    [LuaFn] public int StopBash() => Id(Ctx.Combat.StopBash(CallingLayer, Ctx));
    /// <summary>Select h.</summary>
    [LuaFn] public int Target(int h) => Id(Ctx.Combat.SetTarget(h, CallingLayer, Ctx));
    /// <summary>Clear the selection.</summary>
    [LuaFn] public int Untarget() => One(ActionKind.Untarget, 0, 0, IntentEncoder.Untarget(-1));
    /// <summary>Walk to (x,y) along a path (job); resolves on arrival / failure.</summary>
    [LuaFn] public int MoveTo(double x, double y, double within = 20) => Id(Ctx.Move.Order(new MoveOrder(x, y, true, within, ActionId.None), Ctx, CallingLayer));
    /// <summary>Kept for older brains: a pathfinder walk that arrives within 5 units (there are no straight-line walks).</summary>
    [LuaFn] public int MoveDirect(double x, double y) => Id(Ctx.Move.Order(new MoveOrder(x, y, true, 5, ActionId.None), Ctx, CallingLayer));
    /// <summary>Follow h at a distance: walks to its current position (re-issue each tick to keep following).</summary>
    [LuaFn]
    public int Follow(int h, double dist)
    {
        var s = Ctx.World.Entities.SlotOf(h);
        if (s < 0) return Id(Ctx.Actions.Refuse(ActionKind.Follow, CallingLayer, LocalRefusal.InvalidTarget));
        var (x, y) = Ctx.World.Entities.Pos(s, Ctx.Now);
        return Id(Ctx.Move.Order(new MoveOrder(x, y, true, dist, ActionId.None), Ctx, CallingLayer));
    }
    /// <summary>Stop and commit the position.</summary>
    [LuaFn] public int Stop() { if (Ctx.Actions.Preempted(CallingLayer, Resource.Movement)) return Id(Ctx.Actions.Refuse(ActionKind.Stop, CallingLayer, LocalRefusal.Preempted)); Ctx.Move.Stop(Ctx); return Id(Ctx.Actions.Issue(ActionKind.Stop, CallingLayer, 0, 0, [])); }
    /// <summary>Mount (uses the mount item).</summary>
    [LuaFn]
    public int Mount()
    {
        var slot = Mounts.FindMount(Ctx);
        if (slot < 0) return Id(Ctx.Actions.Refuse(ActionKind.Mount, CallingLayer, LocalRefusal.InvalidTarget));
        if (Ctx.Actions.Preempted(CallingLayer, Resource.Movement)) return Id(Ctx.Actions.Refuse(ActionKind.Mount, CallingLayer, LocalRefusal.Preempted));
        // the mount's cooldown since we got off (MoverMain CoolTime, 3-10 s): inside it the game refuses the summon 0x10C2,
        // and a 3 s retry asked six times in a row (L1Sentinel, L1Joker 19:3x)
        if (MountCoolLeftMs(slot) > 0) return Id(Ctx.Actions.Refuse(ActionKind.Mount, CallingLayer, LocalRefusal.NotReady));
        // ... and after a 'still in a fight' refusal (0x10C3), a short doubling hold (Self.MountHoldUntil)
        if (Ctx.Now < Ctx.World.Self.MountHoldUntil) return Id(Ctx.Actions.Refuse(ActionKind.Mount, CallingLayer, LocalRefusal.NotReady));
        // the summon is a cast: stand still first (a walking leg cancels it); the trip re-plans and its legs wait for the
        // mount (MoveController.StartLeg)
        if (Ctx.Move.Moving) Ctx.Move.Stop(Ctx);
        return One(ActionKind.Mount, slot, 0, IntentEncoder.UseItem((byte)slot, 9, -1));
    }
    private long MountCoolLeftMs(int slot)
    {
        var at = Ctx.World.Self.DismountedAt;
        if (at < 0 || (Ctx.Data as ClientData)?.Mount(Ctx.World.Bag.At(slot).ItemId) is not { CoolMs: > 0 } m) return 0;
        return Math.Max(0, m.CoolMs - (Ctx.Now - at));
    }
    /// <summary>Milliseconds until our mount can be summoned again (its cooldown since we got off), 0 ready, -1 no mount.</summary>
    [LuaFn] public double MountReadyMs() { var slot = Mounts.FindMount(Ctx); return slot < 0 ? -1 : Math.Max(MountCoolLeftMs(slot), Math.Max(0, Ctx.World.Self.MountHoldUntil - Ctx.Now)); }
    /// <summary>Our mount's summon cast (ms, from its riding data), -1 no mount.</summary>
    [LuaFn]
    public double MountCastMs()
    {
        var slot = Mounts.FindMount(Ctx);
        return slot < 0 || (Ctx.Data as ClientData)?.Mount(Ctx.World.Bag.At(slot).ItemId) is not { } m ? -1 : m.CastMs;
    }
    /// <summary>Our mount's cooldown after we get off it (ms, from its riding data: the game refuses a summon until it
    /// passes), -1 no mount.</summary>
    [LuaFn]
    public double MountCoolMs()
    {
        var slot = Mounts.FindMount(Ctx);
        return slot < 0 || (Ctx.Data as ClientData)?.Mount(Ctx.World.Bag.At(slot).ItemId) is not { } m ? -1 : m.CoolMs;
    }
    /// <summary>Dismount (procedure).</summary>
    [LuaFn] public int Dismount() => Id(Ctx.Procedures.Start(new DismountProcedure(), ActionKind.Dismount, CallingLayer, Ctx));
    /// <summary>Use the item in a bag slot.</summary>
    [LuaFn] public int Use(int slot) => One(ActionKind.UseItem, slot, Ctx.World.Bag.At(slot).ItemId, IntentEncoder.UseItem((byte)slot, 9, -1));
    /// <summary>Use the first bag slot holding an item id.</summary>
    [LuaFn] public int UseItem(int itemId) { var s = Ctx.World.Bag.Find(itemId); return s < 0 ? Id(Ctx.Actions.Refuse(ActionKind.UseItem, CallingLayer, LocalRefusal.InvalidTarget)) : Use(s); }
    /// <summary>Buy n HP (sp = false) or SP soul stones from the open soul stone window; resolves on the new total.</summary>
    [LuaFn]
    public int BuyStones(bool sp, int n)
    {
        Span<byte> b = stackalloc byte[2]; b[0] = (byte)n; b[1] = (byte)(n >> 8);
        return One(ActionKind.BuyStones, sp ? 1 : 0, n, IntentEncoder.Raw(sp ? IntentEncoder.OpStoneBuySp : IntentEncoder.OpStoneBuyHp, b, -1));
    }
    /// <summary>Equip the item in a bag slot; resolves when it lands in its equipment slot.</summary>
    [LuaFn]
    public int Equip(int slot)
    {
        Span<byte> b = stackalloc byte[1]; b[0] = (byte)slot;
        return One(ActionKind.Equip, slot, Ctx.World.Bag.At(slot).ItemId, IntentEncoder.Raw(IntentEncoder.OpEquip, b, -1));
    }
    /// <summary>Spend empower points on a skill (EMPOWALLOC_REQ): this many more in damage, SP, keep time, cool time;
    /// resolves on its ack, and the allocation the bot keeps grows when it is done.</summary>
    [LuaFn]
    public int Empower(int skill, int dmg, int sp, int keep, int cool)
    {
        // EMPOWALLOC_REQ {skill u16, plus SKILL_EMPOWER, minus SKILL_EMPOWER}; plus = damage | sp << 4 | keep << 8 | cool << 12
        var plus = (dmg & 0xF) | (sp & 0xF) << 4 | (keep & 0xF) << 8 | (cool & 0xF) << 12;
        Span<byte> b = stackalloc byte[6];
        b[0] = (byte)skill; b[1] = (byte)(skill >> 8); b[2] = (byte)plus; b[3] = (byte)(plus >> 8); b[4] = 0; b[5] = 0;
        Ctx.Log.Log(Fiesta.Bot.Services.Logging.LogCategory.Combat, Fiesta.Bot.Services.Logging.LogLevel.Note,
            $"empower: skill {skill} +damage {dmg} +sp {sp} +keep {keep} +cool {cool} (EMPOWALLOC_REQ plus 0x{plus:X4})");
        Ctx.World.Skills.PendingEmpower[skill] = plus;
        return One(ActionKind.Empower, skill, plus, IntentEncoder.Raw(IntentEncoder.OpEmpowAlloc, b, -1));
    }
    /// <summary>Spend one stat point (0 Str, 1 End, 2 Dex, 3 Int, 4 Spr); resolves on the server's ack.</summary>
    [LuaFn]
    public int StatPoint(int stat)
    {
        Span<byte> b = stackalloc byte[1]; b[0] = (byte)stat;
        return One(ActionKind.StatPoint, stat, 0, IntentEncoder.Raw(IntentEncoder.OpStatPoint, b, -1));
    }
    /// <summary>Soul stone prices / caps from the last stone window (-1 never seen): hpPrice, hpCap, spPrice, spCap.</summary>
    [LuaFn] public (int HpPrice, int HpCap, int SpPrice, int SpCap) StonePrices() { var p = Ctx.World.Npc.StonePrices; return (p.HpPrice, p.HpCap, p.SpPrice, p.SpCap); }
    /// <summary>Rest in the tent (the client's "home" button: stop, PITCHTENT_REQ): HP and SP come back while it stands;
    /// the character cannot act. Acked on 0x0A81, refused with why (0x0A83 too near an NPC, 0x0A84 not on this map, 0x0A85
    /// no mini-house skin).</summary>
    [LuaFn]
    public int PitchTent()
    {
        if (Ctx.Move.Moving) Ctx.Move.Stop(Ctx);
        return One(ActionKind.Tent, 1, 0, IntentEncoder.Raw(IntentEncoder.OpPitchTent, default, -1));
    }
    /// <summary>The client's bag auto-arrange (ITEM_AUTO_ARRANGE_INVEN_REQ 0x304A, empty): stacks loose items of one kind
    /// together and compacts the bag, as the client's sort button does; resolved by its answer.</summary>
    [LuaFn] public int SortBag() => One(ActionKind.BagSort, 0, 0, IntentEncoder.Raw(IntentEncoder.OpBagSort, default, -1));
    /// <summary>Enhance the item in a bag slot with the enhance stone in another (ITEM_UPGRADE_REQ 0x3017); the three
    /// safety stones (red, blue, gold kinds) by bag slot, -1 none. Resolved by ITEM_UPGRADE_ACK: act.result is the code
    /// (0x08C3 success, 0x08C5 failed, 0x08C6 -1 level, 0x08C7 destroyed; 0x08C9 refused fails the action).</summary>
    [LuaFn] public int Upgrade(int itemSlot, int stoneSlot, int left = -1, int right = -1, int middle = -1)
    {
        static byte Sl(int s) => s < 0 ? (byte)0xFF : (byte)s;
        if (itemSlot < 0 || stoneSlot < 0) return Id(Ctx.Actions.Refuse(ActionKind.Upgrade, CallingLayer, LocalRefusal.InvalidTarget));
        Ctx.Log.Log(LogCategory.Item, LogLevel.Note, $"upgrade: item in slot {itemSlot} ({Ctx.World.Bag.At(itemSlot).ItemId}) with the stone in slot {stoneSlot} ({Ctx.World.Bag.At(stoneSlot).ItemId}), safety {left}/{right}/{middle}");
        return One(ActionKind.Upgrade, itemSlot, stoneSlot, IntentEncoder.Upgrade(Sl(itemSlot), Sl(stoneSlot), Sl(left), Sl(right), Sl(middle), -1));
    }
    /// <summary>Fold the tent (FOLDTENT_REQ) before acting again.</summary>
    [LuaFn] public int FoldTent() => One(ActionKind.Tent, 0, 0, IntentEncoder.Raw(IntentEncoder.OpFoldTent, default, -1));
    /// <summary>HP soul stone.</summary>
    /// <summary>Use an HP soul stone. Refused here with HP full: the game refuses one into a full bar (STONE_USEFAIL 0x5006) -
    /// of five bots' stones on 2026-12-04 every accepted one came below max HP and the refusals at max (L1Joker 105 of its
    /// 107), each re-sent 3 s later, the cooldown never started.</summary>
    [LuaFn] public int StoneHp() => Ctx.World.Self.MaxHp > 0 && Ctx.World.Self.Hp >= Ctx.World.Self.MaxHp
        ? Id(Ctx.Actions.Refuse(ActionKind.StoneHp, CallingLayer, LocalRefusal.NotReady))
        : One(ActionKind.StoneHp, 0, 0, IntentEncoder.Raw(IntentEncoder.OpStoneHp, default, -1));
    /// <summary>SP soul stone.</summary>
    [LuaFn] public int StoneSp() => One(ActionKind.StoneSp, 1, 0, IntentEncoder.Raw(IntentEncoder.OpStoneSp, default, -1));
    /// <summary>Pick up a drop.</summary>
    [LuaFn] public int Loot(int h) => One(ActionKind.Loot, h, 0, IntentEncoder.Pick((ushort)h, -1));
    /// <summary>Gather a node (herb, ore, wood) in reach: as the real client does it - target it, STOP where we stand, then
    /// GATHERSTART_REQ; the game ends it (GATHERCOMPLETE_ACK) and the node drops its items for <see cref="Loot"/>. The client
    /// sends it only with the node type's gather skill learned (Gather.shn GatherID) and not riding (GatheringTask).</summary>
    [LuaFn]
    public int Gather(int h)
    {
        var (x, y) = Ctx.World.Self.Pos;
        _gather[0] = IntentEncoder.Target((ushort)h, -1); _gather[1] = IntentEncoder.Stop((uint)x, (uint)y, -1); _gather[2] = IntentEncoder.GatherStart((ushort)h, -1);
        return Ctx.Actions.Issue(ActionKind.Gather, CallingLayer, h, 0, _gather).Value;
    }
    private readonly Intent[] _gather = new Intent[3];
    /// <summary>The gather kind of an entity (Gather.shn Type: 0 herbing, 1 mining, 2 woodcutting), -1 when it is no gather
    /// object (GameRules.GatherKind of its MobInfo Type).</summary>
    [LuaFn]
    public int GatherKind(int h)
    {
        var s = Ctx.World.Entities.SlotOf(h);
        return s >= 0 && Ctx.Data.Mob(Ctx.World.Entities.MobId(s)) is { } m ? GameRules.GatherKind(m.Type) : -1;
    }
    /// <summary>Can we gather this node now, as the client decides before it sends one (GatheringTask::DirectMessage; its
    /// skill test is Skill::IsLearnProdSkill - herbs and wood need none, GameRules.ProdSkillLearned):
    /// 0 yes; 1 no gather object; 2 its gather skill not learned (Gather.shn GatherID); 3 none of its tools in the bag
    /// (NeededTool0-2); 4 riding.</summary>
    [LuaFn]
    public int GatherBlock(int h)
    {
        var kind = GatherKind(h);
        if (kind < 0 || Ctx.Data is not ClientData cd || cd.Gather(kind) is not { } g) return 1;
        if (!GameRules.ProdSkillLearned(Ctx, g.Skill)) return 2;
        if (g.Tools.Length > 0)
        {
            var has = false;
            foreach (var tool in g.Tools) if (Ctx.World.Bag.Count(tool) > 0) { has = true; break; }
            if (!has) return 3;
        }
        return Ctx.World.Self.Mounted ? 4 : 0;
    }
    /// <summary>The gather skill a kind needs (Gather.shn GatherID), -1 unknown.</summary>
    [LuaFn] public int GatherSkill(int kind) => Ctx.Data is ClientData cd && cd.Gather(kind) is { } g ? g.Skill : -1;
    /// <summary>The cheapest tool (by its client BuyPrice) a kind needs, -1 none needed or unknown.</summary>
    [LuaFn]
    public int GatherTool(int kind)
    {
        if (Ctx.Data is not ClientData cd || cd.Gather(kind) is not { } g) return -1;
        int best = -1; long price = long.MaxValue;
        foreach (var t in g.Tools) if (cd.Item(t) is { } it && it.BuyPrice > 0 && it.BuyPrice < price) { best = t; price = it.BuyPrice; }
        return best;
    }
    /// <summary>Revive (procedure).</summary>
    [LuaFn] public int Revive() => Id(Ctx.Procedures.Start(new ReviveProcedure(), ActionKind.Revive, CallingLayer, Ctx));
    /// <summary>Say a chat line.</summary>
    [LuaFn] public int Say(string text) => One(ActionKind.Say, 0, 0, IntentEncoder.Chat(text ?? "", -1));
    /// <summary>Whisper (not wired: refused).</summary>
    [LuaFn] public int Whisper(string name, string text) => Id(Ctx.Actions.Refuse(ActionKind.Whisper, CallingLayer, LocalRefusal.UnknownSkill));
    /// <summary>State name of an action: queued, sent, acked, refused, timedout, cancelled, failed; "unknown".</summary>
    [LuaFn(Alloc = Alloc.LuaString)]
    public string State(int a) { var r = Ctx.Actions.Get(new ActionId(a)); return r.Id == 0 ? "unknown" : StateNames[(int)r.State]; }
    private static readonly string[] StateNames = ["queued", "sent", "acked", "refused", "timedout", "cancelled", "failed"];
    /// <summary>Result code (server code or act.L_*), 0 ok.</summary>
    [LuaFn] public int Result(int a) => Ctx.Actions.Get(new ActionId(a)).Code;
    /// <summary>Text for the result code.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string Reason(int a) => ErrorCodes.Describe(Ctx.Actions.Get(new ActionId(a)).Code);
    /// <summary>Cancel (best effort).</summary>
    [LuaFn] public bool Cancel(int a) => Ctx.Actions.Cancel(new ActionId(a));
    /// <summary>Newest pending action of a kind (act.CAST ...), -1 none.</summary>
    [LuaFn] public int Pending(int kind) => Ctx.Actions.Pending((ActionKind)kind).Value;
    /// <summary>Are the legs ours to use - no higher layer holds Movement now (a fight, a rest, a shop visit)? An action
    /// needing them is refused as preempted otherwise.</summary>
    [LuaFn] public bool LegsFree() => !Ctx.Actions.Preempted(CallingLayer, Resource.Movement);
    /// <summary>Why the last call returned -1.</summary>
    [LuaFn] public int LastRejection() => (int)Ctx.Actions.LastRejection;
}

/// <summary>Lua module `items`.</summary>
[LuaModule("items")]
public sealed partial class ItemsModule(AgentContext ctx) : ApiModule(ctx)
{
    private Inventory B => Ctx.World.Bag;
    /// <summary>Item category mask of an item id (derived from ItemInfo: equip slot -> EQUIP, use skill -> CONSUMABLE).</summary>
    [LuaFn]
    public int Category(int itemId)
    {
        var it = Ctx.Data.Item(itemId);
        if (it is null) return 0;
        var m = 0;
        if (it.Equip > 0) m |= (int)ItemCategory.Equip;
        if (it.ItemUseSkill is not ("-" or "")) m |= (int)ItemCategory.Consumable;
        if (it.SellPrice == 0 && it.Equip == 0) m |= (int)ItemCategory.Quest;
        if ((Ctx.Data as ClientData)?.IsMountItem(itemId) == true) m |= (int)ItemCategory.Mount;
        return m;
    }
    /// <summary>The item's client name (for logs; allocates a string).</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string Name(int itemId) => Ctx.Data.Item(itemId)?.Name ?? $"item {itemId}";
    /// <summary>Count of an item id.</summary>
    [LuaFn] public int Count(int itemId) => B.Count(itemId);
    /// <summary>The first empty bag slot, -1 none.</summary>
    [LuaFn] public int FreeSlot() { for (var i = 0; i < B.Size; i++) if (B.At(i).ItemId < 0) return i; return -1; }
    /// <summary>Split lot items off a bag stack into an empty bag slot (ITEM_SPLIT_REQ); acked on SPLIT_ACK 0x0441
    /// (after the two cell changes), refused with its code.</summary>
    [LuaFn]
    public int Split(int slot, int lot, int toSlot)
    {
        var (it, have) = B.At(slot);
        if (it < 0 || lot <= 0 || lot >= have || B.At(toSlot).ItemId >= 0) return Ctx.Actions.Refuse(ActionKind.Split, CallingLayer, LocalRefusal.InvalidTarget).Value;
        _split[0] = IntentEncoder.Split((ushort)((ItemDecoder.BagBox << 10) | slot), (ushort)((ItemDecoder.BagBox << 10) | toSlot), (uint)lot, -1);
        return Ctx.Actions.Issue(ActionKind.Split, CallingLayer, slot, toSlot, _split).Value;
    }
    private readonly Intent[] _split = new Intent[1];
    /// <summary>First slot, -1 none.</summary>
    [LuaFn] public int Find(int itemId) => B.Find(itemId);
    /// <summary>Occupied slots matching the category mask (0 = all).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On, Alloc = Alloc.Iterator)]
    public LuaIter Slots(int mask = 0)
    {
        var s = Ctx.Scratch(1024); var n = 0;
        for (var i = 0; i < B.Size; i++) { var (it, _) = B.At(i); if (it >= 0 && (mask == 0 || (Category(it) & mask) != 0)) s[n++] = i; }
        return ApiScope.Iter(s[..n]);
    }
    /// <summary>Item id and lot at a slot (-1, 0 empty).</summary>
    [LuaFn] public (int ItemId, int Lot) At(int slot) => B.At(slot);
    /// <summary>A bag expansion item (IClientData.IsBagExpansion): the one premium item the bots use.</summary>
    [LuaFn] public bool BagExpansion(int itemId) => Ctx.Data.IsBagExpansion(itemId);
    /// <summary>Bag pages now (the base ones plus the active expansions).</summary>
    [LuaFn] public int BagPages() => B.Pages;
    /// <summary>Bag slots the auto-arrange would free by stacking: per item id, the slots it fills less the slots its total
    /// needs at its MaxLot (ItemInfo). The sort fired only when the bag got fuller than at the last one, never at 0 free:
    /// L1Archer's last sort was at 00:06 with the bag full, and at 08:19 it held Return Scrolls in five slots and HP Potions
    /// in two while every hand-in needing two free slots was refused ('All your Inventory Bags are full').</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)]
    public int Mergeable()
    {
        var freed = 0;
        for (var i = 0; i < B.Size; i++)
        {
            var (it, _) = B.At(i);
            if (it < 0 || Ctx.Data.Item(it) is not { MaxLot: > 1 } d) continue;
            var first = true;
            for (var j = 0; j < i && first; j++) if (B.At(j).ItemId == it) first = false;
            if (!first) continue;
            int slots = 0; long lots = 0;
            for (var k = i; k < B.Size; k++) { var (ik, lk) = B.At(k); if (ik == it) { slots++; lots += Math.Max(1, lk); } }
            freed += slots - (int)((lots + d.MaxLot - 1) / d.MaxLot);
        }
        return freed;
    }
    /// <summary>ItemInfo class.</summary>
    [LuaFn] public int Class(int itemId) => Ctx.Data.Item(itemId)?.ItemClass ?? -1;
    /// <summary>Required level.</summary>
    [LuaFn] public int LevelReq(int itemId) => Ctx.Data.Item(itemId)?.DemandLevel ?? -1;
    /// <summary>Sell price.</summary>
    [LuaFn] public int SellPrice(int itemId) => Ctx.Data.Item(itemId)?.SellPrice ?? -1;
    /// <summary>Quest item (no sell price, not equipment).</summary>
    [LuaFn] public bool IsQuestItem(int itemId) => (Category(itemId) & (int)ItemCategory.Quest) != 0;
    /// <summary>What using an item does (client ItemUseEffect): kind (0 restores HP, 1 restores SP, other kinds as the
    /// client table numbers them; -1 none) and amount.</summary>
    [LuaFn] public (int Kind, int Value) UseEffect(int itemId) => Ctx.Data.Item(itemId) is { } i ? (i.UseEffect, i.UseValue) : (-1, 0);

    /// <summary>The cooldown (ms) of the skill an item is used through (ItemInfo ItemUseSkill -> its ActiveSkill row's
    /// DlyTime), shared by every item used through that skill - each potion goes through 'UsePotion', whose delay refused
    /// L1Archer's drinks 1.2 s apart (ValDn01 02:18-02:21); -1 none.</summary>
    [LuaFn]
    public int UseDelayMs(int itemId)
    {
        if (Ctx.Data.Item(itemId) is not { } i || string.IsNullOrEmpty(i.ItemUseSkill) || i.ItemUseSkill == "-") return -1;
        return Ctx.Data.SkillByInx(i.ItemUseSkill)?.DelayMs ?? -1;
    }
    /// <summary>Is the item a potion of a kind (0 HP, 1 SP) that we may drink now: used through the potion skill
    /// (ItemInfo ItemUseSkill "UsePotion"), an instant restore of that kind, our level and class?</summary>
    [LuaFn]
    public bool IsPotion(int itemId, int kind) => Ctx.Data.Item(itemId) is { ItemUseSkill: "UsePotion" } i && i.UseEffect == kind
        && i.UseValue > 0 && i.DemandLevel <= Ctx.World.Self.Level && ClassOk(itemId);

    /// <summary>The bag slot of the potion of a kind (0 HP, 1 SP) to drink for a deficit: the smallest that covers it,
    /// else the largest; -1 none.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)]
    public int BestPotion(double deficit, int kind = 0)
    {
        int cover = -1, coverV = int.MaxValue, big = -1, bigV = 0;
        for (var i = 0; i < B.Size; i++)
        {
            var (it, _) = B.At(i);
            if (it < 0 || !IsPotion(it, kind)) continue;
            var v = Ctx.Data.Item(it)!.UseValue;
            if (v >= deficit && v < coverV) { cover = i; coverV = v; }
            if (v > bigV) { big = i; bigV = v; }
        }
        return cover >= 0 ? cover : big;
    }

    /// <summary>How many potions of a kind (0 HP, 1 SP) we carry that we may drink now.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)]
    public int Potions(int kind = 0)
    {
        var n = 0;
        for (var i = 0; i < B.Size; i++) { var (it, lot) = B.At(i); if (it >= 0 && IsPotion(it, kind)) n += lot; }
        return n;
    }
    /// <summary>What selling all non-equipment, non-quest items would fetch.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)]
    public long JunkValue()
    {
        long v = 0;
        for (var i = 0; i < B.Size; i++) { var (it, lot) = B.At(i); if (it >= 0 && Category(it) == 0) v += (long)(Ctx.Data.Item(it)?.SellPrice ?? 0) * lot; }
        return v;
    }
    /// <summary>The skill a skill book teaches when read: the ActiveSkill row with the book's own InxName (a book named
    /// SeverBone01 teaches SeverBone01); -1 for anything else. (ItemUseSkill is what an item casts, not what it teaches.)</summary>
    [LuaFn]
    public int TeachesSkill(int itemId)
    {
        if (Ctx.Data.Item(itemId) is not { InxName: { Length: > 0 } inx }) return -1;
        _skillByInx ??= (Ctx.Data as Fiesta.Bot.Services.ClientData)?.Skills.GroupBy(s => s.InxName).ToDictionary(g => g.Key, g => g.First().Id) ?? new();
        return _skillByInx.TryGetValue(inx, out var id) ? id : -1;
    }
    private Dictionary<string, int>? _skillByInx;

    /// <summary>A shop's remembered list (the shop lists seen, host-wide and across restarts) judged as a skill master for
    /// us now: -1 its list was never seen; 0 seen, and no book in it is one <see cref="SkillsModule.Behind"/> counts (a
    /// fighting skill - no production recipe, no gathering or riding - our class may learn, that we lack, at a level we
    /// have, sold for cen, its fame price within ours); else the cheapest such book's price. L1Joker (lv 29) went back to
    /// the RouVal01 master that sells ranks 1-2 ('the visit changed nothing') while Lacerate [03] and Razor Claws [03] stood
    /// in the EldGbl02 master's known list - four skills behind for a level (19:07-19:50); counting every book NextA rode to
    /// the Eld master for its production recipes, which a leveller never buys ('changed nothing', 20:07).</summary>
    /// (Kept per NPC until the shop lists, our skills, level, class or fame change - see ShopUpgradePrice.)
    [LuaFn]
    public int ShopBookPrice(int npcId)
    {
        if (Ctx.Knowledge is not KnowledgeStore ks) return -1;
        var lv = Ctx.World.Self.Level;
        var key = (ks.ShopVersion, Ctx.World.Skills.Version, lv, Ctx.World.Self.ClassId, Ctx.World.Self.Fame);
        if (_bookMemo.TryGetValue(npcId, out var m) && m.Key == key) return m.Price;
        if (!ks.ShopRead(npcId)) { _bookMemo[npcId] = (key, -1); return -1; }
        var best = int.MaxValue;
        foreach (var item in ks.ShopItemsOf(npcId))
        {
            var s = TeachesSkill(item);
            if (s < 0 || Ctx.World.Skills.Has(s) || LevelReq(item) > lv || !ClassOk(item) || !SkillForUs(s)) continue;
            if (Ctx.Data is ClientData cd && (cd.Produce(s) is not null || (SkillTags.Of(cd, s) & SkillsModule.PowerTags) == 0)) continue;
            if (Ctx.Data.Item(item) is { } it && Ctx.World.Self.Fame >= 0 && it.BuyFame > Ctx.World.Self.Fame) continue;   // (fame not known yet: no limit, as Behind)
            var p = BuyPrice(item);
            if (p > 0 && p < best) best = p;
        }
        var r = best == int.MaxValue ? 0 : Math.Max(1, best);
        _bookMemo[npcId] = (key, r);
        return r;
    }
    private readonly Dictionary<int, ((int, int, int, int, long) Key, int Price)> _bookMemo = new();

    /// <summary>Can our class learn the skill a book teaches (the ActiveSkill row's UseClass)? False for no skill.</summary>
    [LuaFn]
    public bool SkillForUs(int skillId) => Ctx.Data.Skill(skillId) is { } sk
        && (Ctx.Data as ClientData)?.ClassAllowed(sk.UseClass, Ctx.World.Self.ClassId) != false;

    /// <summary>May our class use this item (ItemInfo UseClass against UseClassTypeInfo)?</summary>
    [LuaFn]
    public bool ClassOk(int itemId) => Ctx.Data.Item(itemId) is not { } it || (Ctx.Data as Fiesta.Bot.Services.ClientData)?.ClassAllowed(it.UseClass, Ctx.World.Self.ClassId) != false;
    /// <summary>Is the item for our class and not for every class (its UseClass leaves some class out)? A shop selling such
    /// a book is our class's master; one selling only books every class reads is not (NextA took the mage master Wishis
    /// for its own and never asked the warrior master Marty again after level 34).</summary>
    [LuaFn]
    public bool ClassOnly(int itemId) => Ctx.Data.Item(itemId) is { } it && ClassOk(itemId)
        && (Ctx.Data as Fiesta.Bot.Services.ClientData)?.ClassRestricted(it.UseClass) == true;

    /// <summary>Buy price.</summary>
    [LuaFn] public int BuyPrice(int itemId) => Ctx.Data.Item(itemId)?.BuyPrice ?? -1;
    /// <summary>A read shop's NPC that sells the item (this map's first, else any), -1 none seen: a gathering tool for the
    /// quests whose items are gathered, not dropped (the Pickaxe: the Rou and Eld merchants, knowledge-shops).</summary>
    [LuaFn] public int SellerOf(int itemId) => Ctx.Knowledge is KnowledgeStore ks ? ks.SellerOf(itemId, Ctx.World.Map.MapName) : -1;
    /// <summary>Is the item sold for a coin currency (client ItemMoney) whose coins our bag does not hold enough of? Such
    /// an offer is not ours to buy whatever cen we have: the shop answers 0x020F 'You cannot trade due to lack of coins.'
    /// (the client's text) - L1Cleric went back to RouVal01 for Safety Boots (3 Iyzel coins) at each level-up, and
    /// L1Sentinel3's gear visit asked for four 7-day pets priced in attendance tokens (Eld 04:30).</summary>
    [LuaFn]
    public bool CoinPriced(int itemId)
    {
        var (coin, lot) = Ctx.Data.CoinPrice(itemId);
        if (lot <= 0) return false;
        return coin < 0 || B.Count(coin) < lot;
    }
    /// <summary>The coin an item is sold for (client ItemMoney): its item id (-1 unknown) and how many; (-1, 0) cen.</summary>
    [LuaFn] public (int Coin, int Lot) CoinPrice(int itemId) => Ctx.Data.CoinPrice(itemId);
    /// <summary>Fame price (client ItemInfo BuyFame; 0 = none, -1 unknown item). Vitality [01] costs 1,200 fame and
    /// no cen: bought with too little fame it is refused BUY_ACK 0x020C.</summary>
    [LuaFn] public int BuyFame(int itemId) => Ctx.Data.Item(itemId) is { } it ? it.BuyFame : -1;

    /// <summary>Does using the item summon a mount (named by the client's MoverItem / Riding tables)?</summary>
    [LuaFn] public bool IsMount(int itemId) => (Ctx.Data as ClientData)?.IsMountItem(itemId) == true;
    private List<(int Npc, int Item)>? _mountOffers;
    /// <summary>The NPC's shop refused this item for lack of coins (0x020F): remembered host-wide and across restarts,
    /// left out of <see cref="MountOffers"/>.</summary>
    [LuaFn] public void MarkCoinPriced(int itemId, int npcId) { if (Ctx.Knowledge is KnowledgeStore ks) ks.ShopCoinPriced(npcId, itemId); }
    /// <summary>Mounts on sale for cen in the shop lists seen (host-wide catalogue): how many; read each with
    /// <see cref="MountOfferAt"/>. Rebuilt only when the shop catalogue changed: rebuilt on each call it cost 1.4-6.3 ms
    /// over ~250 offers, three calls per buy check, and overran the upkeep's 2 ms conditions (NextA 20:37-21:23).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)] public int MountOffers()
    {
        if (Ctx.Knowledge is not KnowledgeStore ks || Ctx.Data is not ClientData cd) { _mountOffers = new(); return 0; }
        if (_mountOffers is not null && _mountOffersAt == ks.ShopVersion) return _mountOffers.Count;
        _mountOffersAt = ks.ShopVersion;
        var list = new List<(int Npc, int Item)>();
        foreach (var o in ks.ShopOffers()) if (cd.Mount(o.ItemId) is not null && !ks.IsCoinPriced(o.NpcId, o.ItemId)) list.Add((o.NpcId, o.ItemId));
        _mountOffers = list;
        return list.Count;
    }
    private int _mountOffersAt;
    /// <summary>The i-th mount offer (0-based) of the last <see cref="MountOffers"/>: item, seller npc id, price (ItemInfo
    /// BuyPrice), run speed multiple, hours it lasts (0 = for good); item -1 out of range.</summary>
    [LuaFn] public (int Item, int Npc, int Price, double RunMult, int Hours) MountOfferAt(int i)
    {
        if (_mountOffers is null || i < 0 || i >= _mountOffers.Count) return (-1, -1, -1, -1, -1);
        var (npc, item) = _mountOffers[i];
        var m = (Ctx.Data as ClientData)!.Mount(item)!;
        return (item, npc, Ctx.Data.Item(item)?.BuyPrice ?? -1, m.RunPermille / 1000.0, m.Hours);
    }
    /// <summary>A mount item's ride from the client data: run speed as a multiple of our foot speed, the cast before
    /// riding (ms), how long the item lasts (hours, 0 = for good); (-1, -1, -1) when it is no mount.</summary>
    [LuaFn] public (double RunMult, int CastMs, int Hours) MountRide(int itemId)
        => (Ctx.Data as ClientData)?.Mount(itemId) is { } m ? (m.RunPermille / 1000.0, m.CastMs, m.Hours) : (-1, -1, -1);

    /// <summary>Equipment slot an item goes into (ItemInfo Equip; 0 = not equipment).</summary>
    [LuaFn] public int EquipSlot(int itemId) => Ctx.Data.Item(itemId)?.Equip ?? 0;

    /// <summary>A plain worth of a piece of gear: mean weapon damage + defence + mean magic damage + magic defence + the
    /// stats it grants elsewhere (GradeItemOption: stat points, flat weapon / magic bonus). Rings, necklaces and earrings
    /// carry nothing in ItemInfo, scored 0, were never 'a gain' and never bought: L1Sentinel's ring and earring slots stayed
    /// empty at level 61 (03:45).</summary>
    [LuaFn]
    public double GearScore(int itemId) => Ctx.Data.Item(itemId) is not { } i ? -1
        : (i.MinWc + i.MaxWc) / 2.0 + i.Ac + (i.MinMa + i.MaxMa) / 2.0 + i.Mr + Ctx.Data.ItemStatBonus(i.InxName);

    /// <summary>The current tier client data says we may wear in an equipment slot at our level: buyable (a BuyPrice),
    /// our class, the highest demand level at most ours, the best <see cref="GearScore"/> of that level; -1 none. (By
    /// level first: the level-1 tutorial shirt outscores the level-2 Novice Shirt but no shop sells it.) Cached per (slot, level,
    /// class), so a readiness check costs a lookup.</summary>
    /// <remarks>... among the pieces that score above the one we wear (GearScore), when any does: by level first alone, the
    /// top-level buyable ring scored below L1Joker's worn Metal Ring (lv 30) and hid the lv-46 Brave Ring of Elderine (+50
    /// stat points against +6) - readiness read 'gap 0' in every slot and no shop was ever searched for its jewelry (lv 52,
    /// lv-10-30 jewelry, 2026-12-04). None above: the old answer (the top level's best), which readiness reads as gap 0.</remarks>
    [LuaFn]
    public int BestWearable(int equipSlot) => BestWearableOf(equipSlot, soldOnly: true);
    /// <summary>As <see cref="BestWearable"/>, among every piece the client data prices (BuyPrice above 0), sold by a shop we
    /// have read or not: what a shop whose list nobody read yet may sell - the search of the unread item merchants for gear
    /// asks this (readiness asks only what the read shops sell, so it alone never sent the bots to an unread one).</summary>
    [LuaFn]
    public int BestWearableInData(int equipSlot) => BestWearableOf(equipSlot, soldOnly: false);
    private int BestWearableOf(int equipSlot, bool soldOnly)
    {
        var lv = Ctx.World.Self.Level; var cls = Ctx.World.Self.ClassId;
        var worn = Equipped(equipSlot);
        // ... among what a shop we have read sells, once any is read: priced in the client data alone, drop-only jewelry
        // read as 'a known upgrade' - L1Mage (lv 44, 857 HP) showed 'gear gap 13 (slot 15) to a known upgrade' for hours, a
        // lv-43 ring no shop list holds, and its real gaps went unseen behind it (2026-12-04 08:24)
        var offered = soldOnly ? OfferedItems() : null;
        var key = (equipSlot, lv, cls, worn, soldOnly ? offered?.Count ?? -1 : -2);
        if (_bestWearable.TryGetValue(key, out var hit)) return hit;
        var wornScore = worn >= 0 ? GearScore(worn) : double.MinValue;
        int best = -1, bestLv = -1, up = -1, upLv = -1; double bestScore = double.MinValue, upScore = double.MinValue;
        if (Ctx.Data is ClientData cd)
            foreach (var i in cd.AllItems)
                if (i.Equip == equipSlot && i.BuyPrice > 0 && i.DemandLevel <= lv && cd.ClassAllowed(i.UseClass, cls) != false
                    && (offered is null || offered.Contains(i.Id)))
                {
                    var sc = GearScore(i.Id);
                    if (i.DemandLevel > bestLv || (i.DemandLevel == bestLv && sc > bestScore)) { best = i.Id; bestLv = i.DemandLevel; bestScore = sc; }
                    if (sc > wornScore && (i.DemandLevel > upLv || (i.DemandLevel == upLv && sc > upScore))) { up = i.Id; upLv = i.DemandLevel; upScore = sc; }
                }
        var r = up >= 0 ? up : best;
        _bestWearable[key] = r;
        return r;
    }
    private readonly Dictionary<(int Slot, int Level, int Class, int Worn, int Offered), int> _bestWearable = new();
    // every item the shops we have read sell (host-wide, kept per ShopVersion); null while no shop list is read yet
    private HashSet<int>? OfferedItems()
    {
        if (Ctx.Knowledge is not KnowledgeStore ks) return null;
        var bagV = Ctx.World.Version(WorldComponent.Bag);
        if (_offered is not null && _offeredVersion == ks.ShopVersion && _offeredBag == bagV) return _offered.Count > 0 ? _offered : null;
        var set = new HashSet<int>();
        // (for cen: a piece only a coin shop sells is no upgrade we can buy - ShopUpgradePrice leaves them out too. Counted,
        // RouVal01's coin-priced Vanish Pants read 'gear gap 15 (slot 19) to a known upgrade' on L1Mage for hours while every
        // shop 'held nothing for what we can spare', and hid its real gaps, 2026-12-04 17:40-18:13)
        foreach (var o in ks.ShopOffers()) if (!CoinPriced(o.ItemId)) set.Add(o.ItemId);
        _offered = set; _offeredVersion = ks.ShopVersion; _offeredBag = bagV;
        return set.Count > 0 ? set : null;
    }
    private HashSet<int>? _offered; private long _offeredVersion = -1; private long _offeredBag = -1;

    /// <summary>Is the item an upgrade over what it would replace (usable by our class at our level)? See
    /// <see cref="UpgradeGain"/>.</summary>
    [LuaFn] public bool IsUpgrade(int itemId) => Gain(itemId).Upgrade;
    /// <summary>A shop's remembered stock (the shop lists seen, host-wide and across restarts) judged for us now: -1 its list
    /// was never seen; 0 seen, and nothing in it is a piece of gear we would wear over ours (<see cref="IsUpgrade"/>) and do
    /// not hold; else the cheapest such piece's price. A smith visit to a list already known to hold nothing for us is a
    /// trip for nothing: NextA left its hunt on arrival in EldGbl01 for the Eld smith, 4.5 min each way, and 'the visit
    /// changed nothing' (19:16-19:20).</summary>
    /// (Kept per NPC until the shop lists, the bag or our level change: asked for every smith inside the upkeep's 2 ms
    /// conditions, a scan of every shop's list per call halted L1Archer's upkeep layer, 21:07-21:10.)
    [LuaFn]
    public int ShopUpgradePrice(int npcId)
    {
        if (Ctx.Knowledge is not KnowledgeStore ks) return -1;
        var key = (ks.ShopVersion, Ctx.World.Version(WorldComponent.Bag), Ctx.World.Self.Level, Ctx.World.Self.ClassId);
        if (_upgradeMemo.TryGetValue(npcId, out var m) && m.Key == key) return m.Price;
        if (!ks.ShopRead(npcId)) { _upgradeMemo[npcId] = (key, -1); return -1; }
        var best = int.MaxValue;
        foreach (var it in ks.ShopItemsOf(npcId))
        {
            if (EquipSlot(it) <= 0 || Count(it) > 0 || !IsUpgrade(it) || CoinPriced(it)) continue;
            var p = BuyPrice(it);
            if (p > 0 && p < best) best = p;
        }
        var r = best == int.MaxValue ? 0 : best;
        _upgradeMemo[npcId] = (key, r);
        return r;
    }
    private readonly Dictionary<int, ((int, int, int, int) Key, int Price)> _upgradeMemo = new();

    /// <summary>What wearing the item gains in <see cref="GearScore"/> over what it takes off; negative infinity when we
    /// may not wear it. Hands count as one: a two-hander takes off everything in both hands, and a shield or one-hander
    /// worn over a two-hander takes the two-hander off, so it is counted with the best piece the bag has for the other
    /// hand. (NextA, lv26: a level-1 shield in the "empty" off-hand stripped its lv20 Steel Axe, the empty main hand then
    /// took a lv15 Sun Broadsword, and the axe came back on later - over and over, 08:30-09:25.)</summary>
    [LuaFn] public double UpgradeGain(int itemId) => Gain(itemId).Value;

    private (bool Upgrade, double Value) Gain(int itemId)
    {
        // (combat gear only: a pet or a costume piece is premium, not an upgrade - GameRules.GearSlots)
        if (Ctx.Data.Item(itemId) is not { Equip: > 0 } i || !GameRules.IsGearSlot(i.Equip) || i.DemandLevel > Ctx.World.Self.Level || !ClassOk(itemId))
            return (false, double.NegativeInfinity);
        var score = GearScore(itemId);
        // (an empty slot takes a piece that scores: one scoring 0 adds nothing - the buy wants a gain above 0 - and counted as
        // an upgrade it sent L1Mage and L1Archer to Rou npc 15040 for a piece the visit then would not buy, 04:36-04:41)
        if (!IsHandPiece(i))
        {
            // (a ring fits either ring slot and goes into the empty one: compared with the worn left ring alone, L1Archer kept
            // Jewel Keeper's Ring of Gems (CON 18, DEX 6, MEN 18) and Aquamarine Ring of the Stars in its bag with the right
            // ring slot empty at level 68, 1,647 max HP, for hours - every bot wore one ring)
            var locs = GameRules.EquipLocations(i.Equip);
            foreach (var l in locs) if (B.Equipped(l) < 0) return (score > 0, score);
            var worn = B.Equipped(locs[0]);
            return (score > GearScore(worn), score - GearScore(worn));
        }
        var (handsScore, handsWorn, twoHander) = WornHands();
        // ... and a weapon of another kind turns our learned skills on or off (their weapon demand): what it gives or takes
        // there counts with its own damage (SkillPower). Weighed on its stats alone, L1Joker (lv 51) wore Midian Dual Swords
        // with its two rank-5 damage lines, Claw Swipe and Razor Claw, refused 'R_WEAPON' all evening, and fought its band
        // as even fights (20:20)
        var skills = i.WeaponType > 0 ? SkillPower(i) - SkillPower(GameRules.WornWeapon(Ctx)) : 0;
        if (i.TwoHand) { var v = score - handsScore + skills; return ((handsWorn == 0 && score + skills > 0) || v > 0, v); }
        if (twoHander >= 0)
        {
            var with = score + BestBagHandPiece(i.Equip);
            var v = with - GearScore(twoHander) + skills;
            return (v > 0, v);
        }
        var inSlot = B.Equipped(i.Equip);
        if (inSlot < 0) return (score + skills > 0, score + skills);
        var d = score - GearScore(inSlot) + skills;
        return (d > 0, d);
    }

    /// <summary>The skill damage a weapon lets us use: the mean damage (ActiveSkill MinWc..MaxWc and MinMa..MaxMa, the same
    /// units as <see cref="GearScore"/>'s weapon damage) of the highest learned rank of each damage family whose weapon
    /// demand it meets (GameRules.WeaponMeets). Null: bare-handed.</summary>
    private double SkillPower(ItemInfoRow? weapon)
    {
        var best = new Dictionary<string, ActiveSkillRow>(StringComparer.Ordinal);
        foreach (var id in Ctx.World.Skills.Learned)
            if (Ctx.Data.Skill(id) is { } sk && (SkillTags.Of(Ctx.Data, id) & (int)SkillTag.Damage) != 0
                && (!best.TryGetValue(sk.Family, out var t) || sk.Step > t.Step))
                best[sk.Family] = sk;
        double sum = 0;
        foreach (var sk in best.Values)
            if (GameRules.WeaponMeets(Ctx, weapon, sk.DemandType)) sum += (sk.MinWc + sk.MaxWc) / 2.0 + (sk.MinMa + sk.MaxMa) / 2.0;
        return sum;
    }

    /// <summary>A weapon, a shield or a two-hander (ItemInfo WeaponType / ShieldAC / TwoHand).</summary>
    private static bool IsHandPiece(ItemInfoRow i) => i.WeaponType > 0 || i.ShieldAc > 0 || i.TwoHand;

    /// <summary>The hand pieces worn: their summed score (a two-hander counted once, whichever slots show it), how many
    /// there are, and the worn two-hander (-1 none).</summary>
    private (double Score, int Count, int TwoHander) WornHands()
    {
        double sum = 0; var n = 0; var two = -1;
        for (var s = 0; s < Inventory.EquipSlots; s++)
        {
            var id = B.Equipped(s);
            if (id < 0 || Ctx.Data.Item(id) is not { } w || !IsHandPiece(w)) continue;
            if (w.TwoHand) { if (two == id) continue; two = id; }
            sum += GearScore(id); n++;
        }
        return (sum, n, two);
    }

    /// <summary>The best score among bag hand pieces we may wear in a hand other than <paramref name="notSlot"/>, not
    /// two-handers (0 none): the partner that fills the other hand once a two-hander comes off.</summary>
    private double BestBagHandPiece(int notSlot)
    {
        double best = 0;
        for (var s = 0; s < B.Size; s++)
        {
            var (id, _) = B.At(s);
            if (id < 0 || Ctx.Data.Item(id) is not { Equip: > 0 } p || p.Equip == notSlot || p.TwoHand || !IsHandPiece(p)
                || p.DemandLevel > Ctx.World.Self.Level || !ClassOk(id)) continue;
            best = Math.Max(best, GearScore(id));
        }
        return best;
    }

    /// <summary>The first bag item that is an upgrade (bag slot, -1 none).</summary>
    [LuaFn]
    public int EquipUpgrade()
    {
        for (var s = 0; s < B.Size; s++) { var (it, _) = B.At(s); if (it >= 0 && IsUpgrade(it)) return s; }
        return -1;
    }
    /// <summary>The last ITEM_UPGRADE_ACK code (-1 none yet).</summary>
    [LuaFn] public int LastUpgrade() => B.LastUpgradeCode;
    /// <summary>Equipped item id by equipment slot, -1 none.</summary>
    [LuaFn] public int Equipped(int equipSlot) => B.Equipped(equipSlot);
    /// <summary>Occupied slots into a caller-owned table.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On)] public LuaIter Fill(LuaTableArg tbl, int mask = 0) => Slots(mask);
}

/// <summary>Lua module `quests`.</summary>
[LuaModule("quests")]
public sealed partial class QuestsModule(AgentContext ctx) : ApiModule(ctx)
{
    private QuestLog Q => Ctx.World.Quests;
    /// <summary>Active quest ids.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On, Alloc = Alloc.Iterator)]
    public LuaIter Active() { var s = Ctx.Scratch(64); var n = 0; foreach (var q in Q.Active) if (n < s.Length) s[n++] = q; return ApiScope.Iter(s[..n]); }
    /// <summary>Quests the server lists as available now.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On, Alloc = Alloc.Iterator)]
    public LuaIter Available() { var s = Ctx.Scratch(1024); var n = 0; foreach (var q in Q.Available) if (n < s.Length && !Q.IsActive(q) && !Q.IsDone(q)) s[n++] = q; return ApiScope.Iter(s[..n]); }
    /// <summary>Active?</summary>
    [LuaFn] public bool IsActive(int q) => Q.IsActive(q);
    /// <summary>Done?</summary>
    [LuaFn] public bool IsDone(int q) => Q.IsDone(q);
    /// <summary>Ms since the quest was last completed, -1 never this session. L1Joker handed in Bone Imp Bags 3 (a
    /// repeatable: DONE, then ACCEPTED again 94 ms later), the hand-in read 'without the quest changing' and the quest was
    /// given up for 30 min, twice (Eld 07:13:14-44).</summary>
    [LuaFn] public long DoneMs(int q) => Q.DoneAt(q) is var t and >= 0 ? Ctx.Now - t : -1;
    /// <summary>All objectives met and our level enough for the hand-in.</summary>
    [LuaFn]
    public bool Ready(int q) => IsReady(Ctx, q);
    /// <summary>The level the hand-in needs (0 none).</summary>
    [LuaFn] public int EndLevel(int q) => Ctx.Data.Quest(q)?.EndLevel ?? 0;

    /// <summary>Ready to hand in (the planner and the quest API alike).</summary>
    public static bool IsReady(AgentContext ctx, int q)
    {
        var Q = ctx.World.Quests;
        if (!Q.IsActive(q)) return false;
        var def = ctx.Data.Quest(q);
        // the hand-in NPC refuses below the quest's EndLevel ("Come back when you're level 30!"): NextA walked to quest
        // 121's NPC at 29, was told so, and gave the quest up for 810 min (15:08)
        if (def is not null && def.EndLevel > 0 && ctx.World.Self.Level < def.EndLevel) return false;
        if (Q.Status(q) == 8) return true;   // the server's own "reward" state: every objective met
        if (Q.TalkStillUndone(q, QuestLog.QuestItemsMet(def, ctx.World.Bag), QuestLog.QuestItemsAllMet(def, ctx.World.Bag))) return false;   // its talk answered 'not done yet' and nothing has changed since
        if (def is null || def.Objectives.Count == 0) return Q.Status(q) >= 2;
        var handin = HandinNpcOf(def);
        for (var i = 0; i < def.Objectives.Count; i++)
        {
            var o = def.Objectives[i];
            // (the server keeps five kill counters, one per NPCMobList slot - QuestObjectiveDef.Slot - but items are counted
            // in the bag, any number of them: bounded to the first five objectives, Forging Armor for Fighters (380) read
            // ready without its sixth, the Lix [2], and NextA's hand-in got the 'not done' page, Eld 09:16:34)
            if (i >= 5 && o.Kind != QuestObjectiveKind.Collect) continue;
            // the talk to the hand-in NPC is the hand-in itself and never blocks readiness. Only talk-only quests were
            // excused before (60016 "Road to promotion!"), so every quest with items AND a hand-in talk waited for status 8,
            // which the server never sends during play (the status comes only in the login list, and stays 6 until the
            // hand-in - World00_Character.tQuest, NextA 2026-11-28): New Spell 2 sat with 5/5 items, hunted on for hours.
            // A talk that does not complete the quest is caught by the brain's give-up (talk resolved, quest unchanged).
            if (o.Kind == QuestObjectiveKind.Talk && o.MobId == handin && IsLastTalk(def, i)) continue;
            var have = o.Kind == QuestObjectiveKind.Collect ? ctx.World.Bag.Count(o.ItemId) : Q.Have(q, def.CounterOf(i));
            if (o.Kind != QuestObjectiveKind.Talk && have < o.Need) return false;
            // a talk objective is met when the server says so (its reward state 8), not by assumption: NextA 'handed in'
            // Hopeless James 2 and Reward for Perseverance and Passion again and again (status 6, the server ran their
            // [SCRIPT_DOING] each time: 01:02, 01:04)
            if (o.Kind == QuestObjectiveKind.Talk && Q.Status(q) >= 0) return false;
        }
        return true;
    }
    private static bool IsLastTalk(QuestDef d, int i)
    {
        for (var k = i + 1; k < d.Objectives.Count; k++) if (d.Objectives[k].Kind == QuestObjectiveKind.Talk) return false;
        return true;
    }
    /// <summary>Objective i (1-based): have, need.</summary>
    [LuaFn]
    public (int Have, int Need) Progress(int q, int i)
    {
        var def = Ctx.Data.Quest(q);
        if (def is null || i < 1 || i > def.Objectives.Count) return (-1, -1);
        var o = def.Objectives[i - 1];
        return (o.Kind == QuestObjectiveKind.Collect ? Ctx.World.Bag.Count(o.ItemId) : o.Kind == QuestObjectiveKind.Kill ? Q.Have(q, def.CounterOf(i - 1)) : 0, o.Need);
    }
    /// <summary>Objective count.</summary>
    [LuaFn] public int Objectives(int q) => Ctx.Data.Quest(q)?.Objectives.Count ?? -1;
    /// <summary>What buying the quest's open unsourced items (<see cref="Unsourced"/>: no mob drops them, no script hands them
    /// over) from the shops we have read costs: the cen for all of them and a seller of the first still to buy (one on our
    /// map when any); Cost -1 when any of them no read shop sells for cen, 0 when none is open. NextA held 13 of its 28
    /// quests 'needs item(s) no mob drops' - Forging Armor for Fighters (380) wants Hide Boots / Helmet / Pants / Armor the
    /// Eld smith sells and a Lix [2] an EldGbl02 merchant sells - and ground Pixies (2026-12-04).</summary>
    [LuaFn]
    public (long Cost, int Npc) BuyCost(int q)
    {
        if (Ctx.Knowledge is not KnowledgeStore ks || Ctx.Data.Quest(q) is not { } def || def.Scenario >= 0) return (-1, -1);
        long cost = 0; var npc = -1; var map = Ctx.World.Map.MapName;
        foreach (var o in def.Objectives)
        {
            if (o.Kind != QuestObjectiveKind.Collect || o.MobId >= 0 || o.ItemId <= 0 || def.ScriptItems.Contains(o.ItemId)) continue;
            var short_ = o.Need - Ctx.World.Bag.Count(o.ItemId);
            if (short_ <= 0) continue;
            var s = ks.SellerOf(o.ItemId, map);
            var price = Ctx.Data.Item(o.ItemId)?.BuyPrice ?? 0;
            if (s < 0 || price <= 0) return (-1, -1);
            cost += (long)price * short_;
            if (npc < 0) npc = s;
        }
        return (cost, npc);
    }
    /// <summary>How many more of the item quest q's open unsourced objectives want (0 none): what a buy for it takes.</summary>
    [LuaFn]
    public int ItemShortFor(int q, int itemId)
    {
        if (Ctx.Data.Quest(q) is not { } def || !Q.IsActive(q)) return 0;
        foreach (var o in def.Objectives)
            if (o.Kind == QuestObjectiveKind.Collect && o.ItemId == itemId && o.MobId < 0)
                return Math.Max(0, o.Need - Ctx.World.Bag.Count(itemId));
        return 0;
    }
    /// <summary>Does an active quest still want this item (an open COLLECT objective for it, the bag at or below its need)?
    /// Kept from sale, storage and wear: a Hide Armor bought for a quest is gear with a sell price, not a quest item.</summary>
    [LuaFn]
    public bool NeedsItem(int itemId)
    {
        foreach (var q in Q.Active)
        {
            if (Ctx.Data.Quest(q) is not { } def) continue;
            foreach (var o in def.Objectives)
                if (o.Kind == QuestObjectiveKind.Collect && o.ItemId == itemId && Ctx.World.Bag.Count(itemId) <= o.Need) return true;
        }
        return false;
    }
    /// <summary>Drops seen before an item's rate is trusted (bot behaviour).</summary>
    public const int MinDropsSeen = 2;
    /// <summary>The mob type seen dropping the item at the best rate, and the kills (for a gather node: the gathers) one item
    /// takes (deaths of the type seen over its drops of the item seen, both from every bot's view - KnowledgeStore); (-1, 0)
    /// none seen MinDropsSeen times. A gather node counts when we can gather it (its skill known, a tool of it in the bag -
    /// GatherableType): its items are the gathering's, and the hunt for it walks the node type's spots while the gather
    /// state gathers it. Left out, every quest wanting herbs, wood or ore read 'needs item(s) no mob drops' and stayed unscored
    /// though the bots had learned which nodes yield them (L1Sentinel3 7 such quests, L1Cleric 6; 2026-12-04).</summary>
    [LuaFn]
    public (int Mob, double KillsPerItem) DropperOf(int itemId)
    {
        if (Ctx.Knowledge is not KnowledgeStore ks) return (-1, 0);
        int best = -1, once = -1; double bestKpi = double.MaxValue, onceKpi = double.MaxValue;
        foreach (var (mob, n) in ks.DroppersOf(itemId))
        {
            if (n < 1 || Ctx.Data.Mob(mob) is not { } mi || mi.IsNpc) continue;
            if (GameRules.GatherTypes.Contains(mi.Type) && !GatherableType(mi.Type)) continue;
            var kpi = Math.Max(1.0, (double)ks.DeathsSeen(mob) / n);
            if (n >= MinDropsSeen) { if (kpi < bestKpi) { best = mob; bestKpi = kpi; } }
            else if (kpi < onceKpi) { once = mob; onceKpi = kpi; }
        }
        if (best >= 0) return (best, bestKpi);
        // ... a type seen dropping it fewer than MinDropsSeen times is still its source (one drop proves it), its rate not
        // yet trusted: the search below skips a node whose yields are known, so an item seen once from a node fell between
        // the two - quests 250 / 287's herb 2618, seen once each from nodes 5011 and 5012, read 'needs item(s) no mob
        // drops' on L1Cleric and L1Archer (22:03)
        if (once >= 0) return (once, onceKpi);
        // ... none seen: a gather node type we can gather whose yields nobody has seen yet may be its source - gathered once,
        // what it yields is learned for every bot and the next such type is asked, until the item turns up or none is left.
        // Its kills per item is the count of such types (the search's own cost). Unsourced, L1Archer held nine quests 'needs
        // item(s) no mob drops' - quests 250 and 287 on one herb (2618) no bot had gathered - and ground (19:43)
        var (node, left) = ScoutNode(ks);
        return node >= 0 ? (node, left) : (-1, 0);
    }

    /// <summary>A gather node type to learn the yields of (<see cref="DropperOf"/>): one we can gather (GatherableType) that
    /// has a spawn area in the client data on a map of our level band (its hostile spawns' mean level within
    /// GameRules.MobIgnoresLevelGap of ours: a level-67 quest's herb grows where level-67 mobs live) and whose drops nobody has
    /// seen - on our map when one is - and how many such types are left; (-1, 0) none. Any map at all sent NextA (lv 67) for
    /// quest 460 to the lowest-id node type, in EchoCave by way of RouVal01 (19:55).</summary>
    private (int Node, int Left) ScoutNode(KnowledgeStore ks)
    {
        // (and asked afresh each minute: what the survey has seen changes none of the rest)
        var key = (ks.DropVersion * 100_000L + Ctx.Now / 60_000, Ctx.World.Version(WorldComponent.Bag), Ctx.World.Map.MapId * 1000 + Ctx.World.Self.Level);
        if (_scout.Key == key) return _scout.Pick;
        if (_nodeTypes is null)
        {
            _nodeTypes = new SortedDictionary<int, HashSet<int>>();
            foreach (var mapId in Ctx.Atlas.SpawnMaps)
                foreach (var a in Ctx.Atlas.SpawnsOn(mapId))
                    if (Ctx.Data.Mob(a.MobId) is { } mi && GameRules.GatherTypes.Contains(mi.Type))
                    {
                        if (!_nodeTypes.TryGetValue(a.MobId, out var maps)) _nodeTypes[a.MobId] = maps = new HashSet<int>();
                        maps.Add(mapId);
                    }
        }
        int pick = -1, left = 0; var here = false;
        var lv = Ctx.World.Self.Level;
        foreach (var (mob, maps) in _nodeTypes)
        {
            if (ks.DropsSeenFrom(mob) || Ctx.Data.Mob(mob) is not { } mi || !GatherableType(mi.Type)) continue;
            // ... and SEEN there by a bot (the survey): a type only the client's spawn data places is no target to walk to - its
            // area may span the map round an unwalkable centre. Four bots stood at EldPriDn02's entrance for node type 5311
            // (area r 4,581, 'goal not near walkable ground', in the zone at once), no node ever in view (20:12-20:21)
            var inBand = false;
            foreach (var m in maps)
                if (MapBand(m) is var b && b > 0 && Math.Abs(b - lv) <= GameRules.MobIgnoresLevelGap
                    && Ctx.Data.Map(m) is { } nmi && ks.Survey.EverSeen(nmi.MapName, mob)) { inBand = true; break; }
            if (!inBand) continue;
            left++;
            var on = maps.Contains(Ctx.World.Map.MapId);
            if (pick < 0 || (on && !here)) { pick = mob; here = on; }
        }
        _scout = (key, (pick, left));
        return (pick, left);
    }
    private SortedDictionary<int, HashSet<int>>? _nodeTypes;
    private double MapBand(int mapId) => MapLevelBand(Ctx, mapId);
    /// <summary>A map's level band: the mean level of its hostile spawn areas' types in the client data (-1 none). Kept
    /// host-wide (the client data and its spawn areas are the host's).</summary>
    internal static double MapLevelBand(AgentContext ctx, int mapId)
    {
        if (MapBands.TryGetValue(mapId, out var b)) return b;
        double sum = 0; var n = 0;
        foreach (var a in ctx.Atlas.SpawnsOn(mapId))
            if (ctx.Data.Mob(a.MobId) is { IsNpc: false, IsPlayerSide: false, MaxHp: > 0 } m && !GameRules.GatherTypes.Contains(m.Type) && m.Level > 0)
            { sum += m.Level; n++; }
        b = n > 0 ? sum / n : -1;
        MapBands[mapId] = b;
        return b;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, double> MapBands = new();
    /// <summary>Is the map of our level band (its mean hostile level within GameRules.MobIgnoresLevelGap of ours)?</summary>
    internal static bool MapInBand(AgentContext ctx, int mapId)
        => MapLevelBand(ctx, mapId) is var b && b > 0 && Math.Abs(b - ctx.World.Self.Level) <= GameRules.MobIgnoresLevelGap;
    private ((long, int, int) Key, (int Node, int Left) Pick) _scout = ((-1, -1, -1), (-1, 0));

    /// <summary>Has a drop of this mob type (a gather node) been seen by any bot - are its yields known?</summary>
    [LuaFn] public bool NodeYieldsSeen(int mob) => Ctx.Knowledge is KnowledgeStore ks && ks.DropsSeenFrom(mob);
    /// <summary>Can we gather a node of this MobInfo type: its gather skill learned (herbs and wood need none:
    /// GameRules.ProdSkillLearned) and one of its tools in the bag (client Gather data).</summary>
    private bool GatherableType(int mobType)
    {
        if (Ctx.Data is not ClientData cd || cd.Gather(GameRules.GatherKind(mobType)) is not { } g) return false;
        if (!GameRules.ProdSkillLearned(Ctx, g.Skill)) return false;
        if (g.Tools.Length == 0) return true;
        foreach (var tool in g.Tools) if (Ctx.World.Bag.Count(tool) > 0) return true;
        return false;
    }
    /// <summary>Seconds one gather of a node of this type takes by the client data: its gather skill's cast time (-1 not a
    /// gather node). The prior of a node's 'kill' time before our own gather cycle is measured (value.lua).</summary>
    [LuaFn]
    public double GatherSecs(int mob)
    {
        if (Ctx.Data.Mob(mob) is not { } mi || !GameRules.GatherTypes.Contains(mi.Type)) return -1;
        if (Ctx.Data is not ClientData cd || cd.Gather(GameRules.GatherKind(mi.Type)) is not { } g) return -1;
        return Ctx.Data.Skill(g.Skill) is { CastTimeMs: > 0 } sk ? sk.CastTimeMs / 1000.0 : -1;
    }
    /// <summary>Open item objectives that nothing we do supplies: no mob drops the item (no mob on the objective) and no
    /// script of the quest hands it over (QuestDef.ScriptItems); <paramref name="fresh"/> counts as from an accept (nothing
    /// in the bag yet). Such a quest is not finished by hunting - L1Sentinel3 hunted mob 2022 for Fragrance Grass of Obey 2
    /// at '975 exp/s' with four field items open (2026-12-03 02:08); L1Mage held ~20 such quests at 40.</summary>
    [LuaFn]
    public int Unsourced(int q, bool fresh)
    {
        // (a scenario quest's items come from its instance - the job change's own quests among them)
        if (Ctx.Data.Quest(q) is not { } def || def.Scenario >= 0) return 0;
        var n = 0;
        foreach (var o in def.Objectives)
        {
            if (o.Kind != QuestObjectiveKind.Collect || o.MobId >= 0 || o.ItemId <= 0) continue;
            if (def.ScriptItems.Contains(o.ItemId)) continue;
            if (DropperOf(o.ItemId).Mob >= 0) continue;   // a mob type we have seen drop it
            var have = fresh ? 0 : Ctx.World.Bag.Count(o.ItemId);
            if (have < o.Need) n++;
        }
        return n;
    }
    /// <summary>Objective i: kind (quests.KILL/COLLECT/TALK...), mob id, item id, need.</summary>
    [LuaFn]
    public (int Kind, int MobId, int ItemId, int Need) Objective(int q, int i)
    {
        var def = Ctx.Data.Quest(q);
        if (def is null || i < 1 || i > def.Objectives.Count) return (-1, -1, -1, -1);
        var o = def.Objectives[i - 1];
        return ((int)o.Kind, o.MobId, o.ItemId, o.Need);
    }
    /// <summary>Quest name.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string Name(int q) => Ctx.Data.Quest(q)?.Name ?? $"quest {q}";
    /// <summary>Level range.</summary>
    [LuaFn] public (int Min, int Max) Levels(int q) => Ctx.Data.Quest(q) is { } d ? (d.MinLevel, d.MaxLevel) : (-1, -1);
    /// <summary>Giver NPC (mob id).</summary>
    [LuaFn] public int Giver(int q) => Ctx.Data.Quest(q)?.StartNpc ?? -1;
    /// <summary>Repeatable.</summary>
    [LuaFn] public bool Repeatable(int q) => Ctx.Data.Quest(q)?.Repeatable ?? false;
    /// <summary>The scenario (instance) the quest's start script runs, -1 none (such a quest is played in an instance and
    /// entered again from its giver while it is active).</summary>
    [LuaFn] public int Scenario(int q) => Ctx.Data.Quest(q)?.Scenario ?? -1;

    /// <summary>Is the quest part of the chain of a scenario quest of our class: that quest, a quest before it in its chain
    /// of previous quests, or one of our class after it? The job change is such a chain: the quest after the promotion
    /// instance closes it ('Over Time and Space 3', 0 exp) - left out, it sorted behind every paying quest and was never
    /// offered once its instance was done (NextA, 2026-12-02 22:24).</summary>
    [LuaFn]
    public bool ScenarioChain(int q)
    {
        var cls = Ctx.World.Self.ClassId;
        if (_chainFor != cls || _chain is null)
        {
            _chainFor = cls; _chain = new HashSet<int>();
            foreach (var d in Ctx.Data.Quests)
            {
                if (d.Scenario < 0 || d.StartClass != cls) continue;   // a scenario quest of exactly our class: the job change
                for (var c = d; c is not null && _chain.Add(c.Id); c = c.PrevQuest > 0 ? Ctx.Data.Quest(c.PrevQuest) : null) { }
            }
            // ... and the quests of our class that follow it, transitively
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var d in Ctx.Data.Quests)
                    if (d.StartClass == cls && d.PrevQuest > 0 && _chain.Contains(d.PrevQuest) && _chain.Add(d.Id)) grew = true;
            }
        }
        return _chain.Contains(q);
    }
    private HashSet<int>? _chain;
    private int _chainFor = -1;

    /// <summary>The quest's fixed rewards (QuestReward): exp, money, number of items (the choosable ones count once).</summary>
    [LuaFn]
    public (long Exp, long Money, int Items) Reward(int q)
    {
        if (Ctx.Data.Quest(q) is not { } d) return (0, 0, 0);
        long exp = 0, money = 0; int items = 0; var choice = false;
        foreach (var (sel, type, value) in d.Rewards)
        {
            if (type == 0) exp += value;
            else if (type == 1) money += value;
            else if (type == 2) { if (sel == 2) { if (!choice) { choice = true; items++; } } else items++; }
        }
        return (exp, money, items);
    }

    /// <summary>The quest's kind number (QuestData Q_TYPE, -1 unknown) and the item that starts it (0 none).</summary>
    [LuaFn] public (int QType, int StartItem) Kind(int q) => Ctx.Data.Quest(q) is { } d ? (d.QType, d.StartItem) : (-1, 0);
    /// <summary>Reward exp.</summary>
    [LuaFn] public long Exp(int q) => Ctx.Data.Quest(q)?.Exp ?? -1;
    /// <summary>Give a quest up (QUEST_GIVE_UP_REQ; the ack 0x0B41 drops it from the log).</summary>
    [LuaFn]
    public int GiveUp(int q)
    {
        Span<byte> b = stackalloc byte[2]; b[0] = (byte)q; b[1] = (byte)(q >> 8);
        _one[0] = IntentEncoder.Raw(IntentEncoder.OpQuestGiveUp, b, -1);
        return Ctx.Actions.Issue(ActionKind.Raw, CallingLayer, IntentEncoder.OpQuestGiveUp, q, _one).Value;
    }
    private readonly Intent[] _one = new Intent[1];
    /// <summary>Quest status as the server keeps it (6 in progress, 7 failed, 8 every objective met, -1 not active).</summary>
    [LuaFn] public int Status(int q) => Q.Status(q);
    /// <summary>Free quest log slots.</summary>
    [LuaFn] public int SlotsFree() => Q.SlotsFree;
    /// <summary>Milliseconds before a give-up would be taken (0 now): one asked soon after a quest dialogue is refused.</summary>
    [LuaFn] public long GiveUpWaitMs() => Q.GiveUpWaitMs(Ctx.Now);

    /// <summary>Could we take this quest now, by the client's quest table: level in range, the previous quest done,
    /// the start class ours (0 = any), not active, not done unless repeatable, and its giver's spot known.</summary>
    [LuaFn]
    public bool CanAccept(int q)
    {
        if (Ctx.Data.Quest(q) is not { } d || Q.IsActive(q) || (Q.IsDone(q) && !d.Repeatable)) return false;
        var lv = Ctx.World.Self.Level;
        if (d.MinLevel < 1 || lv < d.MinLevel || (d.MaxLevel > 0 && lv > d.MaxLevel)) return false;
        if (d.PrevQuest > 0 && !Q.IsDone(d.PrevQuest)) return false;
        if (d.StartClass != 0 && d.StartClass != Ctx.World.Self.ClassId) return false;
        return d.StartNpc > 0 && Ctx.Atlas.NpcSpots(d.StartNpc).Count > 0;
    }

    /// <summary>Quests we could take now (CanAccept), best reward first.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On, Alloc = Alloc.Iterator)]
    public LuaIter Acceptable()
    {
        var a = AcceptableIds();
        var n = Math.Min(a.Length, 256);
        return ApiScope.Iter(a.AsSpan(0, n));
    }
    /// <summary>The quests we could take now, the job change chain (<see cref="ScenarioChain"/>) first, then by reward exp.
    /// By reward exp alone the level-60 job change (60100, 0 exp) sorted behind 158 paying quests, the planner scores only
    /// the first few (judge.ACCEPT_SCAN), and NextA reached 61 without ever being offered it - its chain bonus never
    /// applied (2026-12-02).</summary>
    public int[] AcceptableIds()
    {
        // the scan over every quest runs again only when the level, the map or the quest log changed
        var key = (Ctx.World.Self.Level, Ctx.World.Version(WorldComponent.Quests), Ctx.World.Map.MapId, Q.Active.Count);
        if (_acceptKey != key)
        {
            _acceptKey = key;
            var list = new List<int>();
            foreach (var d in Ctx.Data.Quests) if (CanAccept(d.Id)) list.Add(d.Id);
            list.Sort((a, b) =>
            {
                bool ca = ScenarioChain(a), cb = ScenarioChain(b);
                if (ca != cb) return ca ? -1 : 1;
                return (Ctx.Data.Quest(b)?.Exp ?? 0).CompareTo(Ctx.Data.Quest(a)?.Exp ?? 0);
            });
            _accept = list.ToArray();
        }
        return _accept;
    }
    private (int, int, int, int) _acceptKey = (-1, -1, -1, -1);
    private int[] _accept = [];

    /// <summary>The NPC (MobInfo id) a quest is handed in to: its last talk objective, else its giver; -1 unknown.</summary>
    [LuaFn]
    public int HandinNpc(int q) => Ctx.Data.Quest(q) is { } d ? HandinNpcOf(d) : -1;
    /// <summary>Free bag slots the quest's hand-in script asks for (0 none): see <see cref="QuestScripts.HandinFreeSlots"/>.</summary>
    [LuaFn] public int HandinFree(int q) => QuestScripts.HandinFreeSlots(Ctx.Data.Quest(q)?.Script);
    private static int HandinNpcOf(QuestDef d)
    {
        for (var i = d.Objectives.Count - 1; i >= 0; i--) if (d.Objectives[i].Kind == QuestObjectiveKind.Talk && d.Objectives[i].MobId > 0) return d.Objectives[i].MobId;
        return d.StartNpc;
    }
    private JobTicket _plan = JobTicket.None;
    private (int Quest, int Kind) _planResult = (-1, 13);
    /// <summary>Score candidates (policy 0: ready hand-ins first, then hunts in level, then accepts); a job.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Job)]
    public int Plan(int policy = 0)
    {
        var level = Ctx.World.Self.Level;
        var active = Q.Active.ToArray();
        var avail = Q.Available.ToArray();
        var data = Ctx.Data;
        var ready = new List<int>();
        foreach (var q in active) if (Ready(q)) ready.Add(q);
        _plan = Ctx.Jobs.Submit(Ctx.BotIndex, JobKind.QuestPlan, _ =>
        {
            if (ready.Count > 0) return (ready[0], 11);
            foreach (var q in active) if (data.Quest(q) is { Objectives.Count: > 0 } d && d.Objectives[0].Kind == QuestObjectiveKind.Kill) return (q, 10);
            int best = -1; var bestLv = -1;
            foreach (var q in avail)
                if (data.Quest(q) is { } d && d.MinLevel <= level && d.MinLevel > bestLv) { best = q; bestLv = d.MinLevel; }
            return best >= 0 ? (best, 12) : (-1, 13);
        }, (t, ok) => Ctx.PostJobDone(t, ok));
        return _plan.Value;
    }
    /// <summary>Result of a plan ticket: quest id, kind (quests.HUNT / HANDIN / ACCEPT / NONE); -1,-1 pending.</summary>
    [LuaFn]
    public (int Quest, int Kind) PlanResult(int t)
    {
        if (t != _plan.Value) return _planResult.Quest >= 0 || t < 0 ? _planResult : (-1, -1);
        if (!Ctx.Jobs.IsDone(_plan)) return (-1, -1);
        if (Ctx.Jobs.Result(_plan) is ValueTuple<int, int> r) _planResult = r;
        return _planResult;
    }
}

/// <summary>Lua module `nav`.</summary>
[LuaModule("nav")]
public sealed partial class NavModule(AgentContext ctx) : ApiModule(ctx)
{
    private WorldState W => Ctx.World;
    /// <summary>Request a path (job): corridor A* + funnel, goal snapped to walkable.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Job)]
    public int Path(double x, double y)
    {
        var (sx, sy) = W.Self.Pos;
        return Ctx.Nav.RequestPath(Ctx.BotIndex, W.Map.MapName, null, (uint)sx, (uint)sy, (uint)x, (uint)y, (t, ok) => Ctx.PostJobDone(t, ok)).Value;
    }
    /// <summary>pending, ready, failed.</summary>
    [LuaFn(Alloc = Alloc.LuaString)]
    public string PathState(int t) => !Ctx.Jobs.IsDone(new JobTicket(t)) ? "pending" : Ctx.Nav.Result(new JobTicket(t)) is { Status: PathStatus.Ready } ? "ready" : "failed";
    /// <summary>Length of a finished path (-1 not ready).</summary>
    [LuaFn] public double PathLength(int t) => Ctx.Nav.Result(new JobTicket(t))?.Length ?? -1;
    /// <summary>Route length (synchronous estimate: straight line when reachable, -1 unreachable).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)] public double RouteLength(double x, double y) => Reachable(x, y) ? MoveController.Dist(W.Self.Pos.X, W.Self.Pos.Y, x, y) : -1;
    /// <summary>Region connectivity.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public bool Reachable(double x, double y)
    {
        var mesh = Ctx.Nav.Mesh(W.Map.MapName);
        if (mesh is null) return true;
        var (sx, sy) = BlockLayer.ToTile(W.Self.Pos.X, W.Self.Pos.Y); var (gx, gy) = BlockLayer.ToTile(x, y);
        return PathSearch.Reachable(mesh, sx, sy, gx, gy);
    }
    /// <summary>Walkable (block layer + this bot's learned blocks).</summary>
    [LuaFn]
    public bool Walkable(double x, double y)
    {
        var l = Ctx.Nav.Layer(W.Map.MapName); var (tx, ty) = BlockLayer.ToTile(x, y);
        return (l is null || !l.Blocked(tx, ty)) && !Ctx.Overlay.Blocked(tx, ty, Ctx.Now);
    }
    /// <summary>Nearest walkable point (the client's ring search).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) Snap(double x, double y)
    {
        var l = Ctx.Nav.Layer(W.Map.MapName);
        if (l is null) return (x, y);
        var (tx, ty) = BlockLayer.ToTile(x, y);
        return PathSearch.Snap((a, b) => !l.Blocked(a, b), ref tx, ref ty) ? ((tx + 0.5) * BlockLayer.WorldPerTile, (ty + 0.5) * BlockLayer.WorldPerTile) : (-1, -1);
    }
    /// <summary>A walkable point within r at least minFromNpc from every NPC in view (-1,-1 none).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) ClearSpot(double minFromNpc, double r)
    {
        var l = Ctx.Nav.Layer(W.Map.MapName); var (px, py) = W.Self.Pos;
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query(px, py, r + minFromNpc, EntityKind.Npc, W, Ctx.Now, s);
        for (var ring = 0; ring <= 4; ring++)
            for (var k = 0; k < 16; k++)
            {
                var d = r * ring / 4; var a = k * Math.PI / 8;
                double x = px + Math.Cos(a) * d, y = py + Math.Sin(a) * d;
                if (l is not null && !l.WalkableWorld(x, y)) continue;
                var ok = true;
                for (var i = 0; i < n && ok; i++) { var (nx, ny) = W.Entities.Pos(s[i], Ctx.Now); if (MoveController.Dist(nx, ny, x, y) < minFromNpc) ok = false; }
                if (ok) return (x, y);
            }
        return (-1, -1);
    }
    /// <summary>Known aggro shapes crossed by the straight route.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public double RouteRisk(double x, double y)
    {
        var (px, py) = W.Self.Pos;
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query((x + px) / 2, (y + py) / 2, MoveController.Dist(x, y, px, py) / 2 + 600, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        var risk = 0;
        for (var i = 0; i < n; i++)
        {
            var rad = MobSight.Detect(Ctx, W.Entities.MobId(s[i]));
            var (mx, my) = W.Entities.Pos(s[i], Ctx.Now);
            double dx = x - px, dy = y - py, l2 = dx * dx + dy * dy;
            var t = l2 <= 0 ? 0 : Math.Clamp(((mx - px) * dx + (my - py) * dy) / l2, 0, 1);
            if (MoveController.Dist(px + t * dx, py + t * dy, mx, my) < rad) risk++;
        }
        return risk;
    }
    /// <summary>A gate in view whose destination is the map, -1 none.</summary>
    [LuaFn]
    public int GateTo(string mapName)
    {
        var e = W.Entities;
        for (var i = 0; i < e.Count; i++)
        {
            var s = e.LiveSlot(i);
            if ((e.Kind(s) & EntityKind.Gate) != 0 && string.Equals(e.NameOf(s), mapName, StringComparison.OrdinalIgnoreCase)) return e.HandleOf(s);
        }
        return -1;
    }
    /// <summary>Take a gate in view toward a map (GateHopProcedure); -1 when no such gate is in view.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Job)]
    public int Travel(string mapName)
    {
        var g = GateTo(mapName);
        if (g < 0) return Ctx.Actions.Refuse(ActionKind.Travel, CallingLayer, LocalRefusal.NoPath).Value;
        return Ctx.Procedures.Start(new GateHopProcedure(g, mapName), ActionKind.Gate, CallingLayer, Ctx, GateHopProcedure.TimeoutFor(Ctx, g)).Value;
    }
    /// <summary>A travel or gate procedure is running.</summary>
    [LuaFn] public bool Traveling() => Ctx.Actions.Pending(ActionKind.Gate).Value > 0 || Ctx.Actions.Pending(ActionKind.Travel).Value > 0;
    /// <summary>A trip is running and its moves go: moving now, or its last order arrived within TripLegGapMs (the next leg
    /// follows at once). Read as 'moving now', the instant between two legs counted as standing: L1Joker rode past a Harkan
    /// at 38 u ('on a trip, and it cannot catch us'), its leg ended 60 ms later, the fight committed, got it off the
    /// mount and cancelled the trip (EldPri01 15:37:49).</summary>
    [LuaFn] public bool OnTheMove() => Traveling() && (Ctx.Move.Moving || Ctx.Move.Planning || Ctx.Now - Ctx.Move.ArrivedAt <= TripLegGapMs);
    /// <summary>The first mob that would notice us whose sight a walk on foot from here to (x,y) crosses, -1 none
    /// (MobSight.FootWalkSeenBy): where the ride may end in a work zone without the walk in waking a pack.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)] public int FootWalkSeenBy(double x, double y) => MobSight.FootWalkSeenBy(Ctx, x, y);
    /// <summary>Hold the legs of lower layers' moves (a trip) where we stand for <paramref name="ms"/> (0 or less: release) -
    /// the ride layer waits out the mount's cooldown there instead of walking on foot. Never holds while we are attacked, nor
    /// moves of the calling layer or above (MoveController.HoldUntil).</summary>
    [LuaFn]
    public void HoldForMount(double ms)
    {
        Ctx.Move.HoldUntil = ms > 0 ? Ctx.Now + (long)ms : -1;
        Ctx.Move.HoldLayer = CallingLayer;
    }
    /// <summary>How long after one order arrives a trip still counts as moving (bot behaviour: a couple of ticks for the
    /// next leg to go out).</summary>
    public const long TripLegGapMs = 500;
    /// <summary>A gate hop (alone or a travel's) is at its gate - getting off the mount, clicking, answering the menu: the
    /// map change that leaves every chaser behind is moments away. The trip stands still there, and the fight read that
    /// as 'not riding': NextA stopped at Linkfield01's gate with four CemWolves behind it, committed to one, cancelled the
    /// trip and fought them to 38 % HP for 22 s (07:57:17-39).</summary>
    /// <summary>What is left of this map's leg of the running trip: the straight distance to where it ends (a lower bound
    /// of the walk) and whether it ends in a map change (a gate or portal: that takes us off the mount); -1 while no trip
    /// leg is under way.</summary>
    [LuaFn]
    public (double Dist, bool Hop) LegLeft()
    {
        foreach (var p in Ctx.Procedures.Active)
            if (p is TravelProcedure { LegEnd: { } e })
            {
                var (px, py) = W.Self.Pos;
                return (MoveController.Dist(px, py, e.X, e.Y), e.Hop);
            }
        return (-1, false);
    }
    [LuaFn]
    public bool AtGate()
    {
        foreach (var p in Ctx.Procedures.Active)
            if (p is GateHopProcedure { AtGate: true } or TravelProcedure { AtGate: true }) return true;
        return false;
    }
    /// <summary>Next point keeping gap from h, away from it, on walkable ground.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) KiteStep(int h, double gap)
    {
        var s = W.Entities.SlotOf(h); if (s < 0) return (-1, -1);
        var (mx, my) = W.Entities.Pos(s, Ctx.Now); var (px, py) = W.Self.Pos;
        var d = Math.Max(1, MoveController.Dist(mx, my, px, py));
        var l = Ctx.Nav.Layer(W.Map.MapName);
        for (var k = 0; k < 8; k++)
        {
            var a = Math.Atan2(py - my, px - mx) + (k % 2 == 0 ? 1 : -1) * (k / 2) * Math.PI / 8;
            double x = mx + Math.Cos(a) * gap, y = my + Math.Sin(a) * gap;
            if (l is null || GameRules.MoveSegmentAccepted(l, px, py, x, y)) return (x, y);
        }
        return (px + (px - mx) / d * gap, py + (py - my) / d * gap);
    }
    /// <summary>Where to run from what is on us: of 16 directions from where we stand, the point <paramref name="dist"/>
    /// away (then half, then a quarter) that a straight run reaches on walkable ground and that leaves the mobs on us
    /// farthest - its distance to the nearest of them, less what it walks into other mobs' sight; (-1, -1) when no
    /// direction is walkable. A run that closes on a mob on us is scored by how close it passes, not by where it ends:
    /// the end alone counted a run back through the pack as good once its end lay past them, and L1Cleric's mounted flight
    /// in ValDn01 re-aimed north and south every 1.5 s - (2434,4779), (2401,5752), (2713,4969), (2384,5763) - and died
    /// among its chasers with nothing landing on them (07:51:04-16). kiteStep (a point at a gap from ONE mob, 135 degrees of directions, the unwalkable straight
    /// line when none fit) fed the flee goals off the walkable ground eleven times running: NextA circled within 40 u by a
    /// wall, mounted, until a SkelKnight caught it (RouTemDn02 19:35:25-36).
    /// ... plus the ground each step gains out of the chase: a chaser gives up at its chase distance from where its chase
    /// began, a point that does not move, so the distance the step's end adds from the nearest such point holds the flight
    /// to one heading. Scored by the chasers' places alone, each 2 s step re-aimed at the gap of the moment as they
    /// followed: L1Mage ran (7080,7319) -> (7172,7098) -> (7393,7189) -> (7223,7358) -> (7131,7136) -> (7039,7357) ... in a
    /// 400 u box under a ZombieMaster, a ScareImp and two Zombies, 4 stones, and died (EldCem01 12:19:52-12:20:28);
    /// L1Cleric the same for 45 s under EarthSpiders (EldCem02 11:42:38-11:43:24).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) FleeStep(double dist)
    {
        var (px, py) = W.Self.Pos;
        var l = Ctx.Nav.Layer(W.Map.MapName);
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query(px, py, 1500, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        // where the chases of the mobs on us began (their first move at us or first hit), and how far we stand from each
        Span<double> ax = stackalloc double[ThreatModule.MaxChasers], ay = stackalloc double[ThreatModule.MaxChasers], a0 = stackalloc double[ThreatModule.MaxChasers];
        var na = 0;
        for (var i = 0; i < n && na < ThreatModule.MaxChasers; i++)
        {
            if ((W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) == 0 || W.Entities.ChaseFrom(s[i]) is not { } c0) continue;
            ax[na] = c0.X; ay[na] = c0.Y; a0[na] = MoveController.Dist(c0.X, c0.Y, px, py); na++;
        }
        // how far the mobs on us can still chase (their chase range left from their anchors): a straight run that ends
        // short of it turns back through them. Looked FleeLookahead steps past the step, L1Sentinel3 ran from three Stonies
        // (faster) into a ~700 u pocket of EldFor01, its wall turned it back through them and into a NaiadSoul, dead
        // (11:46:58-11:47:26)
        var need = -1.0;
        for (var i = 0; i < n; i++)
        {
            if ((W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) == 0) continue;
            var r = MobSight.ChaseRange(Ctx, W.Entities.MobId(s[i]));
            if (r < 0) continue;
            var (cx, cy) = W.Entities.ChaseAnchor(s[i]);
            var (mx, my) = W.Entities.Pos(s[i], Ctx.Now);
            need = Math.Max(need, GameRules.LeashLeft(mx, my, cx, cy, r));
        }
        // the flight's heading so far (the last step, a moment ago, this map): a step back along it pays its share of the
        // step - a reversal runs back over ground the chasers hold. Each re-aim started from nothing and L1Sentinel3's steps
        // went (7436,10264) -> (7436,10024) -> (7436,10264) -> (7436,10294) under KaraTemplers that never lost reach, dead
        // from 85 % (EldPri01 04:05:44-56). A chaser in the way still turns it (its pass is worth more than the charge).
        var holds = _fleeAt >= 0 && Ctx.Now - _fleeAt <= FleeHeadingMs && _fleeMap == W.Map.MapId;
        for (var scale = 1.0; scale >= 0.25; scale /= 2)
        {
            double bx = -1, by = -1, best = double.NegativeInfinity;
            var d = dist * scale;
            var ahead = need > 0 ? Math.Clamp((int)Math.Ceiling(need / d) - 1, FleeLookahead, FleeRunMax) : FleeLookahead;
            for (var k = 0; k < FleeDirections; k++)
            {
                var a = 2 * Math.PI * k / FleeDirections;
                double x = px + Math.Cos(a) * d, y = py + Math.Sin(a) * d;
                if (x < 0 || y < 0 || (l is not null && !GameRules.MoveSegmentAccepted(l, px, py, x, y))) continue;
                // away from the nearest mob on us; with none on us yet, from the nearest that would notice us
                double nearOn = double.MaxValue, nearAny = double.MaxValue, sight = 0;
                var through = false;
                for (var i = 0; i < n; i++)
                {
                    var (mx, my) = W.Entities.Pos(s[i], Ctx.Now);
                    var md = MoveController.Dist(mx, my, x, y);
                    var aggro = (W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) != 0;
                    var circle = aggro ? null : MobSight.AvoidCircle(Ctx, s[i]);
                    // ... and one whose sight already covers where we stand counts as on us: every step started inside its
                    // circle crosses it, so its sight told the directions nothing - L1Cleric's mounted flight ran past a
                    // HeartTrumpy 39 u off (a caster that hits from ~500 u, not on it yet) and died 2 s later from 73 %
                    // (EldFor01 18:26:26-28)
                    if (aggro || (circle is { } c0 && MoveController.Dist(px, py, c0.X, c0.Y) < c0.R))
                    {
                        // a run toward it passes closer than we stand now: that pass is what it is worth - as the margin
                        // outside its reach (its swing or spell, MobSight.Reach), not the bare distance: 577 u from a caster
                        // that hits from 500 is 77 u of room, from a melee mob it is plenty
                        var cur = MoveController.Dist(mx, my, px, py);
                        var pass = PassDistance(px, py, x, y, mx, my);
                        if (pass < cur) through = true;
                        var reach = MobSight.Reach(Ctx, W.Entities.MobId(s[i])) + GameRules.PlayerBody;
                        nearOn = Math.Min(nearOn, (pass < cur ? pass : md) - reach);
                        continue;
                    }
                    if (circle is not { } c) continue;
                    nearAny = Math.Min(nearAny, md);
                    // the run's closest pass to its sight, not where it ends: a 240 u step crossed two KingSpiders' sight and
                    // ended outside it - they joined from 179 and 107 u, 4 on L1Sentinel3 became 6 and it died (EldPriDn01
                    // 03:51:35-03:52:15)
                    if (PassDistance(px, py, x, y, c.X, c.Y) < c.R) sight += c.R * c.Weight;
                }
                var score = (nearOn < double.MaxValue ? nearOn : nearAny < double.MaxValue ? nearAny : d) - sight;
                // the ground gained out of the chase whose start we stand nearest to after the step (the last to let go) -
                // not for a run that passes closer to a chaser than we stand: its ground is gained under that chaser's hits
                if (na > 0 && !through)
                {
                    var gain = double.MaxValue;
                    for (var j = 0; j < na; j++) gain = Math.Min(gain, MoveController.Dist(ax[j], ay[j], x, y) - a0[j]);
                    score += gain;
                }
                // (any turn pays, not only a reversal: (1 - cos) of the turn times the step - a right angle one step, a
                // reversal two. Charged for reversals alone, L1Joker's 240 u steps among 7-8 goblins turned W, NNE, SW, S, W, N,
                // E in a 1000 u box for 45 s and a GoblinCaptain that keeps pace hit it at every turn, dead (EldGbl01
                // 17:24:54-17:25:37) - a pace-keeper does not hit a target running straight on (operator 2026-12-03))
                if (holds)
                {
                    var dot = Math.Cos(a) * _fleeHx + Math.Sin(a) * _fleeHy;
                    score -= (1 - dot) * d;
                }
                // ... and the straight run the direction keeps open past the step (walkable on, out to FleeLookahead more
                // steps): a mob that keeps pace does not hit a target running away in a straight line (operator 2026-12-03),
                // and a step into a dead end turns the next one back through it - L1Sentinel3 ran north up an EldPriDn01
                // corridor, its end turned it south into a Q_QueenSpider and a MiniJewelKeeper, dead (05:09:18-24). Out to
                // the run the chasers' range still needs (ahead); none for a run that passes a chaser (its ground is gained
                // under that chaser's hits)
                if (l is not null && !through)
                {
                    for (var m = 1; m <= ahead; m++)
                    {
                        double x1 = px + Math.Cos(a) * d * m, y1 = py + Math.Sin(a) * d * m;
                        double x2 = px + Math.Cos(a) * d * (m + 1), y2 = py + Math.Sin(a) * d * (m + 1);
                        if (x2 < 0 || y2 < 0 || !GameRules.MoveSegmentAccepted(l, x1, y1, x2, y2)) break;
                        score += d;
                    }
                }
                if (score > best) { best = score; bx = x; by = y; }
            }
            if (bx >= 0)
            {
                var len = Math.Max(1e-6, MoveController.Dist(px, py, bx, by));
                _fleeHx = (bx - px) / len; _fleeHy = (by - py) / len; _fleeAt = Ctx.Now; _fleeMap = W.Map.MapId;
                return (bx, by);
            }
        }
        return (-1, -1);
    }
    private double _fleeHx, _fleeHy; private long _fleeAt = -1; private int _fleeMap = -1;
    /// <summary>The flight's next step straight on along its heading (the last fleeStep's, held FleeHeadingMs on this map):
    /// <paramref name="dist"/> further, walkable, and passing no mob on us closer than it stands now; (-1, -1) when there is
    /// no heading or the way on is closed. The step sent before the running one ends (escape's chain) re-aimed through
    /// fleeStep: two moves in the same millisecond in different directions (L1Joker, EldGbl01 17:25:02.533 / .597).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) FleeOn(double dist)
    {
        if (_fleeAt < 0 || Ctx.Now - _fleeAt > FleeHeadingMs || _fleeMap != W.Map.MapId) return (-1, -1);
        var (px, py) = W.Self.Pos;
        double x = px + _fleeHx * dist, y = py + _fleeHy * dist;
        var l = Ctx.Nav.Layer(W.Map.MapName);
        if (x < 0 || y < 0 || (l is not null && !GameRules.MoveSegmentAccepted(l, px, py, x, y))) return (-1, -1);
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query(px, py, 1500, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        for (var i = 0; i < n; i++)
        {
            // (on us, or noticing us where we stand - its sight covers us: FleeStep)
            if ((W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) == 0
                && !(MobSight.AvoidCircle(Ctx, s[i]) is { } c0 && MoveController.Dist(px, py, c0.X, c0.Y) < c0.R)) continue;
            var (mx, my) = W.Entities.Pos(s[i], Ctx.Now);
            if (PassDistance(px, py, x, y, mx, my) < MoveController.Dist(mx, my, px, py) - 1) return (-1, -1);
        }
        _fleeAt = Ctx.Now;
        return (x, y);
    }
    /// <summary>The kite's next step on ONE long line: the held heading (the last fleeStep / fleeOn / fleeLine's) turned by
    /// the smallest of <see cref="FleeLineBends"/> whose whole run to <paramref name="look"/> ahead is walkable, wakes no mob
    /// not on us yet (its avoid circle) and closes on no mob on us; that heading is held from then. (-1, -1): no heading, or
    /// no bend opens the line. Leg by leg (fleeOn, then fleeStep at the wall), L1Archer's kite met the edge of the ground
    /// with no warning and re-aimed three times in 0.7 s (one leg back at its chasers), then SW, S and NW in 5 s into a
    /// KaraTempler (EldPriDn01 23:20:36-42); looking ahead it bends early and gently.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) FleeLine(double dist, double look)
    {
        if (_fleeAt < 0 || Ctx.Now - _fleeAt > FleeHeadingMs || _fleeMap != W.Map.MapId || dist <= 0) return (-1, -1);
        var (px, py) = W.Self.Pos;
        look = Math.Max(look, dist);
        var l = Ctx.Nav.Layer(W.Map.MapName);
        var s = Ctx.Scratch(1024);
        var n = W.Grid.Query(px, py, look + 1500, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        foreach (var deg in FleeLineBends)
        {
            for (var side = 0; side < (deg == 0 ? 1 : 2); side++)
            {
                var a = (side == 0 ? _fleeSide : -_fleeSide) * deg * Math.PI / 180;
                double hx = _fleeHx * Math.Cos(a) - _fleeHy * Math.Sin(a), hy = _fleeHx * Math.Sin(a) + _fleeHy * Math.Cos(a);
                double ex = px + hx * look, ey = py + hy * look, sx = px + hx * dist, sy = py + hy * dist;
                if (ex < 0 || ey < 0) continue;
                var open = true;
                if (l is not null)
                    for (double t = 0; t < look && open; t += dist)
                    {
                        var t2 = Math.Min(look, t + dist);
                        if (!GameRules.MoveSegmentAccepted(l, px + hx * t, py + hy * t, px + hx * t2, py + hy * t2)) open = false;
                    }
                for (var i = 0; i < n && open; i++)
                {
                    var sl = s[i];
                    var (mx, my) = W.Entities.Pos(sl, Ctx.Now);
                    if ((W.KindOf(sl, Ctx.Now) & EntityKind.Aggro) != 0)
                    {
                        // on us: the step closes on it no more than it stands now
                        if (PassDistance(px, py, sx, sy, mx, my) < MoveController.Dist(mx, my, px, py) - 1) open = false;
                    }
                    // not on us: the line keeps out of its avoid circle (we stand in it already: no bend takes us out)
                    else if (MobSight.AvoidCircle(Ctx, sl) is { } c && MoveController.Dist(px, py, c.X, c.Y) > c.R
                        && PassDistance(px, py, ex, ey, c.X, c.Y) < c.R) open = false;
                }
                if (!open) continue;
                if (deg != 0) _fleeSide = side == 0 ? _fleeSide : -_fleeSide;
                _fleeHx = hx; _fleeHy = hy; _fleeAt = Ctx.Now;
                return (sx, sy);
            }
        }
        return (-1, -1);
    }
    /// <summary>Build the kite's loop round (and through) a work area centred (cx, cy) of radius r on this map: points on
    /// the circle of radius max(r, KiteLoopMinR), each moved along its ray to the nearest walkable ground, kept only when the
    /// run from the one before is a move the game accepts - a closed track the train is led round, so the kite never runs
    /// into a dead end (operator 2026-12-04: 'calculate a loop around/through target mob areas and the code roughly follows
    /// them, preventing dead-ending, with micro-adjustments to avoid running directly into enemies'). The count of its points;
    /// under KiteLoopMinPoints the loop is dropped (0) and the kite runs its line (fleeLine).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int KiteLoop(double cx, double cy, double r)
    {
        _loop.Clear(); _loopAt = -1; _loopMap = W.Map.MapId;
        var l = Ctx.Nav.Layer(W.Map.MapName);
        if (l is null) return 0;
        var R = Math.Max(r, KiteLoopMinR);
        var k = Math.Clamp((int)Math.Round(2 * Math.PI * R / KiteLoopSpacing), 8, 32);
        for (var i = 0; i < k; i++)
        {
            var a = 2 * Math.PI * i / k;
            double ux = Math.Cos(a), uy = Math.Sin(a);
            // the nearest walkable point along the ray, within half the radius in or out
            var found = false; double bx = 0, by = 0;
            for (double off = 0; off <= R / 2 && !found; off += 50)
                foreach (var sgn in off == 0 ? new[] { 1 } : new[] { -1, 1 })
                {
                    double x = cx + ux * (R + sgn * off), y = cy + uy * (R + sgn * off);
                    if (x >= 0 && y >= 0 && Walkable(x, y)) { bx = x; by = y; found = true; break; }
                }
            if (!found) continue;
            if (_loop.Count > 0 && !GameRules.MoveSegmentAccepted(l, _loop[^1].X, _loop[^1].Y, bx, by)) continue;
            _loop.Add((bx, by));
        }
        // closed: the last back to the first, else drop points off the end until it closes
        while (_loop.Count >= KiteLoopMinPoints && !GameRules.MoveSegmentAccepted(l, _loop[^1].X, _loop[^1].Y, _loop[0].X, _loop[0].Y))
            _loop.RemoveAt(_loop.Count - 1);
        if (_loop.Count < KiteLoopMinPoints) { _loop.Clear(); return 0; }
        _loopCx = cx; _loopCy = cy; _loopR = R;
        return _loop.Count;
    }
    /// <summary>The kite's next step along its loop (kiteLoop): toward the loop point ahead in the direction chosen at the
    /// start (the way that leads away from what is on us), the point passed once within LoopReach of it; the step bent by
    /// the smallest of LoopBends that wakes no mob not on us (its avoid circle), closes on no mob on us and is a move the game
    /// accepts. (-1, -1): no loop on this map, we stray off it, or no bend is open - the kite runs its line then.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public (double X, double Y) KiteLoopStep(double dist)
    {
        if (_loop.Count < KiteLoopMinPoints || _loopMap != W.Map.MapId || dist <= 0) return (-1, -1);
        var (px, py) = W.Self.Pos;
        if (Math.Abs(MoveController.Dist(px, py, _loopCx, _loopCy) - _loopR) > _loopR) { _loopAt = -1; return (-1, -1); }
        var n = _loop.Count;
        var s = Ctx.Scratch(1024);
        var m = W.Grid.Query(px, py, dist + 1500, EntityKind.Mob | EntityKind.Alive, W, Ctx.Now, s);
        if (_loopAt < 0)
        {
            // join at the nearest point; run the way whose next point lies farther from what is on us
            var best = 0; var bd = double.MaxValue;
            for (var i = 0; i < n; i++) { var d = MoveController.Dist(px, py, _loop[i].X, _loop[i].Y); if (d < bd) { bd = d; best = i; } }
            double ax = 0, ay = 0; var an = 0;
            for (var i = 0; i < m; i++)
                if ((W.KindOf(s[i], Ctx.Now) & EntityKind.Aggro) != 0) { var (mx, my) = W.Entities.Pos(s[i], Ctx.Now); ax += mx; ay += my; an++; }
            _loopDir = 1;
            if (an > 0)
            {
                ax /= an; ay /= an;
                var fwd = _loop[(best + 1) % n]; var back = _loop[(best - 1 + n) % n];
                _loopDir = MoveController.Dist(fwd.X, fwd.Y, ax, ay) >= MoveController.Dist(back.X, back.Y, ax, ay) ? 1 : -1;
            }
            _loopAt = (best + _loopDir + n) % n;
        }
        for (var guard = 0; guard < n && MoveController.Dist(px, py, _loop[_loopAt].X, _loop[_loopAt].Y) < dist * LoopReach; guard++)
            _loopAt = (_loopAt + _loopDir + n) % n;
        var wp = _loop[_loopAt];
        var len = Math.Max(1e-6, MoveController.Dist(px, py, wp.X, wp.Y));
        double hx = (wp.X - px) / len, hy = (wp.Y - py) / len;
        var l = Ctx.Nav.Layer(W.Map.MapName);
        foreach (var deg in LoopBends)
            for (var side = 0; side < (deg == 0 ? 1 : 2); side++)
            {
                var a = (side == 0 ? 1 : -1) * deg * Math.PI / 180;
                double bx = hx * Math.Cos(a) - hy * Math.Sin(a), by = hx * Math.Sin(a) + hy * Math.Cos(a);
                double sx = px + bx * dist, sy = py + by * dist;
                if (sx < 0 || sy < 0 || (l is not null && !GameRules.MoveSegmentAccepted(l, px, py, sx, sy))) continue;
                var open = true;
                for (var i = 0; i < m && open; i++)
                {
                    var sl = s[i];
                    var (mx, my) = W.Entities.Pos(sl, Ctx.Now);
                    if ((W.KindOf(sl, Ctx.Now) & EntityKind.Aggro) != 0)
                    { if (PassDistance(px, py, sx, sy, mx, my) < MoveController.Dist(mx, my, px, py) - 1) open = false; }
                    else if (MobSight.AvoidCircle(Ctx, sl) is { } c && MoveController.Dist(px, py, c.X, c.Y) > c.R
                        && PassDistance(px, py, sx, sy, c.X, c.Y) < c.R) open = false;
                }
                if (!open) continue;
                _fleeHx = bx; _fleeHy = by; _fleeAt = Ctx.Now; _fleeMap = W.Map.MapId;
                return (sx, sy);
            }
        return (-1, -1);
    }
    /// <summary>The kite loop's points: their count (0 none) - for the log.</summary>
    [LuaFn] public int KiteLoopPoints() => _loopMap == W.Map.MapId ? _loop.Count : 0;
    private readonly List<(double X, double Y)> _loop = new();
    private int _loopMap = -1, _loopAt = -1, _loopDir = 1;
    private double _loopCx, _loopCy, _loopR;
    /// <summary>The kite loop's smallest radius, its point spacing and fewest points (world units; bot behaviour).</summary>
    public const double KiteLoopMinR = 600, KiteLoopSpacing = 300;
    public const int KiteLoopMinPoints = 6;
    /// <summary>A loop point counts as passed within this share of a step of it (bot behaviour).</summary>
    public const double LoopReach = 0.6;
    /// <summary>The micro-adjustments a loop step tries off the line to its point, smallest first (degrees; bot behaviour).</summary>
    private static readonly int[] LoopBends = [0, 15, 30, 45, 60];
    /// <summary>The bends fleeLine tries off the held heading, smallest first (degrees; bot behaviour).</summary>
    private static readonly int[] FleeLineBends = [0, 10, 20, 30, 45, 60, 75, 90];
    private int _fleeSide = 1;
    /// <summary>How long a flight's heading holds between its steps (bot behaviour: a few re-aims).</summary>
    public const long FleeHeadingMs = 5000;
    /// <summary>Directions fleeStep tries (bot behaviour).</summary>
    public const int FleeDirections = 16;
    /// <summary>Steps past the next one a flee direction must stay walkable for to score its open run (bot behaviour), with
    /// no chase range known for what is on us.</summary>
    public const int FleeLookahead = 2;
    /// <summary>At most this many steps of open run are looked for (bounds the cost; bot behaviour).</summary>
    public const int FleeRunMax = 10;
    // the closest a straight run from (ax,ay) to (bx,by) comes to (mx,my)
    public static double PassDistance(double ax, double ay, double bx, double by, double mx, double my)
    {
        double dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        var t = l2 <= 0 ? 0 : Math.Clamp(((mx - ax) * dx + (my - ay) * dy) / l2, 0, 1);
        return MoveController.Dist(ax + t * dx, ay + t * dy, mx, my);
    }
    /// <summary>Map short name of a map id.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string MapOf(int mapId) => Ctx.Data.Map(mapId)?.MapName ?? "";
    /// <summary>Distance between two points.</summary>
    [LuaFn] public double Distance(double x1, double y1, double x2, double y2) => MoveController.Dist(x1, y1, x2, y2);
}

/// <summary>Lua module `npc`: NPC roles are learned from what a click opens (client-legal).</summary>
[LuaModule("npc")]
public sealed partial class NpcModule(AgentContext ctx) : ApiModule(ctx)
{
    private WorldState W => Ctx.World;
    private int RoleOfSlot(int s) => Ctx.Knowledge.NpcRole(W.Entities.MobId(s)) | ((W.Entities.Kind(s) & EntityKind.Gate) != 0 ? (int)NpcRole.Gate : 0);
    /// <summary>NPCs in view with any of the roles (0 = all NPCs).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok, Alloc = Alloc.Iterator)]
    public LuaIter Find(int roleMask = 0)
    {
        var s = Ctx.Scratch(1024); var (x, y) = W.Self.Pos;
        var n = W.Grid.Query(x, y, 4000, EntityKind.Npc, W, Ctx.Now, s); var m = 0;
        for (var i = 0; i < n; i++) if (roleMask == 0 || (RoleOfSlot(s[i]) & roleMask) != 0) s[m++] = W.Entities.HandleOf(s[i]);
        return ApiScope.Iter(s[..m]);
    }
    /// <summary>Nearest NPC in view with any of the roles (0 = any), -1 none.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok)]
    public int Nearest(int roleMask = 0)
    {
        var s = Ctx.Scratch(1024); var (x, y) = W.Self.Pos;
        var n = W.Grid.Query(x, y, 4000, EntityKind.Npc, W, Ctx.Now, s);
        for (var i = 0; i < n; i++) if (roleMask == 0 || (RoleOfSlot(s[i]) & roleMask) != 0) return W.Entities.HandleOf(s[i]);
        return -1;
    }
    /// <summary>A known NPC with the role on a map (knowledge store): npc mob id, x, y; -1 none.</summary>
    [LuaFn] public (int NpcId, double X, double Y) Known(int roleMask, int mapId) => Ctx.Knowledge.KnownNpc(roleMask, mapId) is { } k ? (k.NpcId, k.X, k.Y) : (-1, -1, -1);
    /// <summary>Role mask of an NPC in view.</summary>
    [LuaFn] public int Role(int h) { var s = W.Entities.SlotOf(h); return s < 0 ? 0 : RoleOfSlot(s); }
    /// <summary>NPC mob id.</summary>
    [LuaFn] public int NpcId(int h) { var s = W.Entities.SlotOf(h); return s < 0 ? -1 : W.Entities.MobId(s); }
    /// <summary>Open an NPC's shop (procedure; resolves when the list arrived).</summary>
    /// <summary>Enhance a bag item at a smith (h = the smith in view), as the client does: click, leave its menu open,
    /// ITEM_UPGRADE_REQ, the answer, end of trade. Safety stones by bag slot, -1 none. items.lastUpgrade() is the code.</summary>
    [LuaFn] public int UpgradeAt(int h, int itemSlot, int stoneSlot, int left = -1, int right = -1, int middle = -1)
    {
        static byte Sl(int s) => s < 0 ? (byte)0xFF : (byte)s;
        return Ctx.Procedures.Start(new UpgradeAtNpcProcedure(h, Sl(itemSlot), Sl(stoneSlot), Sl(left), Sl(right), Sl(middle)), ActionKind.UpgradeAtNpc, CallingLayer, Ctx).Value;
    }
    [LuaFn] public int OpenShop(int h, int reply = 1) => Ctx.Procedures.Start(new OpenShopProcedure(h, reply), ActionKind.OpenShop, CallingLayer, Ctx).Value;
    /// <summary>The open shop sells the item.</summary>
    /// <summary>Item ids the open shop sells.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok, Alloc = Alloc.Iterator)]
    public LuaIter ShopItems() { var s = Ctx.Scratch(256); var n = 0; foreach (var (_, it) in W.Npc.ShopItems) if (n < s.Length) s[n++] = it; return ApiScope.Iter(s[..n]); }
    [LuaFn] public bool ShopHas(int itemId) { foreach (var (_, it) in W.Npc.ShopItems) if (it == itemId) return true; return false; }
    /// <summary>Buy from the open shop.</summary>
    [LuaFn] public int Buy(int itemId, int lot = 1) { _one[0] = IntentEncoder.Buy((ushort)itemId, (uint)lot, -1); return Ctx.Actions.Issue(ActionKind.Buy, CallingLayer, itemId, lot, _one).Value; }
    private readonly Intent[] _one = new Intent[1];
    /// <summary>Sell a bag slot to the open shop.</summary>
    [LuaFn] public int Sell(int slot, int lot = 1) { _one[0] = IntentEncoder.Sell((byte)slot, (uint)lot, -1); return Ctx.Actions.Issue(ActionKind.Sell, CallingLayer, slot, lot, _one).Value; }
    /// <summary>Quest dialogue with an NPC (accept or hand in), procedure.</summary>
    [LuaFn] public int Talk(int h, int questId = -1, int reward = -1)
    {
        if (reward < 0 && questId >= 0) reward = BestReward(questId);
        return Ctx.Procedures.Start(new QuestDialogueProcedure(h, questId, reward), ActionKind.Talk, CallingLayer, Ctx).Value;
    }
    /// <summary>The choosable reward row (0-based within the quest's QuestReward rows) whose item is the biggest gear upgrade
    /// for us (items.upgradeGain - combat-gear slots only), -1 when none is (the dialogue then takes the first item our class
    /// can use). Jewelry of levels 20-69 comes only from drops and quest rewards (no shop the bots know sells it), so a
    /// reward choice is one of the few places a bot can close that gap.</summary>
    private int BestReward(int quest)
    {
        if (Ctx.Data.Quest(quest) is not { } d) return -1;
        ItemsModule? items = null;
        int best = -1; double bestGain = 0;
        for (var i = 0; i < d.Rewards.Count; i++)
        {
            var (sel, type, value) = d.Rewards[i];
            if (sel != 2 || type != 2) continue;
            items ??= new ItemsModule(Ctx);
            if (!items.IsUpgrade(value)) continue;
            var g = items.UpgradeGain(value);
            if (g > bestGain) { bestGain = g; best = i; }
        }
        return best;
    }
    /// <summary>Open a storage keeper's storage (procedure: click, menu answer, the storage window; fails when the NPC
    /// opens a shop instead or the window is refused).</summary>
    [LuaFn] public int Storage(int h, int reply = 1) => Ctx.Procedures.Start(new StorageProcedure(h, reply), ActionKind.Storage, CallingLayer, Ctx).Value;
    /// <summary>Close whatever NPC window is open (END_OF_TRADE, as the client does when a window is closed; an open
    /// window makes the game refuse trade proposals). Resolved when sent: the game answers nothing.</summary>
    [LuaFn]
    public int Close()
    {
        W.Bag.StorageOpenAt = -1;
        _one[0] = IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, -1);
        return Ctx.Actions.Issue(ActionKind.Raw, CallingLayer, IntentEncoder.OpEndOfTrade, 0, _one).Value;
    }
    /// <summary>Is the storage window open now (opened, and no other NPC window or map change since)?</summary>
    [LuaFn] public bool StorageOpen() => W.Bag.StorageOpenAt >= 0;
    /// <summary>Occupied storage cells as of the last window and the moves since.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.On, Alloc = Alloc.Iterator)]
    public LuaIter StorageCells()
    {
        var s = Ctx.Scratch(Inventory.StoreCells); var n = 0;
        for (var c = 0; c < Inventory.StoreCells; c++) if (W.Bag.StoreAt(c).ItemId >= 0) s[n++] = c;
        return ApiScope.Iter(s[..n]);
    }
    /// <summary>Item id and lot in a storage cell ((-1, 0) empty).</summary>
    [LuaFn] public (int ItemId, int Lot) StorageAt(int cell) => W.Bag.StoreAt(cell);
    /// <summary>The first empty storage cell at or after a cell (-1 none). Capacity is the server's: a move into a cell
    /// beyond it is refused, and the caller moves on.</summary>
    [LuaFn] public int StorageFree(int from = 0) { for (var c = Math.Max(0, from); c < Inventory.StoreCells; c++) if (W.Bag.StoreAt(c).ItemId < 0) return c; return -1; }
    /// <summary>Storage pages (0 = never opened) and money held in storage, from the last window.</summary>
    [LuaFn] public (int Pages, long Cen) StorageInfo() => (W.Bag.StoragePages, W.Bag.StorageCen);
    /// <summary>Move a bag slot into a storage cell (the storage window must be open); acked when the bag cell changes,
    /// refused with the server's RELOC code.</summary>
    [LuaFn] public int Deposit(int bagSlot, int cell) => Move(ItemDecoder.BagBox, bagSlot, ItemDecoder.StorageBox, cell);
    /// <summary>Move a storage cell into a bag slot.</summary>
    [LuaFn] public int Withdraw(int cell, int bagSlot) => Move(ItemDecoder.StorageBox, cell, ItemDecoder.BagBox, bagSlot);
    private int Move(int fromBox, int fromSlot, int toBox, int toSlot)
    {
        if (W.Bag.StorageOpenAt < 0) return Ctx.Actions.Refuse(ActionKind.StorageMove, CallingLayer, LocalRefusal.NotReady).Value;
        var from = (ushort)((fromBox << 10) | (fromSlot & 0x3FF)); var to = (ushort)((toBox << 10) | (toSlot & 0x3FF));
        _one[0] = IntentEncoder.Reloc(from, to, -1);
        return Ctx.Actions.Issue(ActionKind.StorageMove, CallingLayer, from, to, _one).Value;
    }
}

/// <summary>Lua module `social`: party invitations, friend requests, player trade, chat reads.</summary>
[LuaModule("social")]
public sealed partial class SocialModule(AgentContext ctx) : ApiModule(ctx)
{
    private int No(ActionKind k) => Ctx.Actions.Refuse(k, CallingLayer, LocalRefusal.UnknownSkill).Value;
    /// <summary>Invite a player (not wired).</summary>
    [LuaFn] public int PartyInvite(string name) => No(ActionKind.PartyInvite);
    /// <summary>Accept an invite (not wired).</summary>
    private readonly Intent[] _one = new Intent[1];
    /// <summary>Accept the pending party invitation (JOINPROPOSE_ALLOW_ACK with the master's name, to the world manager).</summary>
    [LuaFn]
    public int PartyAccept()
    {
        var (master, _) = Ctx.World.Party.Invite;
        if (master.Length == 0) return Ctx.Actions.Refuse(ActionKind.PartyAccept, CallingLayer, LocalRefusal.InvalidTarget).Value;
        Span<byte> b = stackalloc byte[20]; Ascii.Put(b, master);
        Ctx.World.Party.Invite = ("", -1);
        _one[0] = IntentEncoder.Raw(IntentEncoder.OpPartyAllow, b, -1);
        return Ctx.Actions.Issue(ActionKind.PartyAccept, CallingLayer, 0, 0, _one).Value;
    }
    /// <summary>The pending party invitation's master ("" none).</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string PendingInvite() => Ctx.World.Party.Invite.Master;
    /// <summary>The pending friend request's sender ("" none).</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string PendingFriend() => Ctx.World.Party.FriendRequest.CharId;
    /// <summary>Answer the pending friend request (FRIEND_SET_CONFIRM_ACK, to the world manager).</summary>
    [LuaFn]
    public int FriendAnswer(bool accept)
    {
        var (a, f, _) = Ctx.World.Party.FriendRequest;
        if (a.Length == 0) return Ctx.Actions.Refuse(ActionKind.Raw, CallingLayer, LocalRefusal.InvalidTarget).Value;
        Span<byte> b = stackalloc byte[41]; Ascii.Put(b[..20], a); Ascii.Put(b.Slice(20, 20), f); b[40] = (byte)(accept ? 1 : 0);
        Ctx.World.Party.FriendRequest = ("", "", -1);
        _one[0] = IntentEncoder.Raw(IntentEncoder.OpFriendConfirm, b, -1);
        return Ctx.Actions.Issue(ActionKind.Raw, CallingLayer, IntentEncoder.OpFriendConfirm, 0, _one).Value;
    }
    /// <summary>Leave (not wired).</summary>
    [LuaFn] public int PartyLeave() => No(ActionKind.PartyLeave);
    /// <summary>Party members in view.</summary>
    [LuaFn(Alloc = Alloc.Iterator)] public LuaIter PartyMembers() { var s = Ctx.Scratch(16); var n = Ctx.World.Party.Members(s); return ApiScope.Iter(s[..n]); }
    /// <summary>Party size.</summary>
    [LuaFn] public int PartySize() => Ctx.World.Party.Size;
    /// <summary>Propose a trade to a player in view (TRADE_PROPOSE_REQ); acked when the window opens (START), refused
    /// with the PROPOSENO code.</summary>
    [LuaFn] public int TradePropose(int h) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)h); return T(ActionKind.TradePropose, 1, b, h); }
    /// <summary>Answer a player's trade proposal: yes (acked when the window opens) or no.</summary>
    [LuaFn] public int TradeAnswer(bool yes) => Ctx.World.Trade.Phase != TradePhase.Asked ? Ctx.Actions.Refuse(ActionKind.TradeAnswer, CallingLayer, LocalRefusal.InvalidTarget).Value
        : yes ? T(ActionKind.TradeAnswer, 6, default, 1) : Declined(T(ActionKind.Raw, 3, default, 0));
    private int Declined(int a) { Ctx.World.Trade.Forget(Ctx.Now); return a; }
    /// <summary>Trade phase: none, asked, proposed, open, done, failed, cancelled.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public string TradeState() => Ctx.World.Trade.Phase.ToString().ToLowerInvariant();
    /// <summary>The trade partner's handle (-1 none) and our / their money on the board.</summary>
    [LuaFn] public (int Partner, long MyCen, long TheirCen) TradeInfo() => (Ctx.World.Trade.Partner, Ctx.World.Trade.MyCen, Ctx.World.Trade.TheirCen);
    /// <summary>Lock / decide flags: mine locked, theirs locked, mine decided, theirs decided.</summary>
    [LuaFn] public (bool MyLock, bool TheirLock, bool MyDecide, bool TheirDecide) TradeFlags() { var t = Ctx.World.Trade; return (t.MyLocked, t.TheirLocked, t.MyDecided, t.TheirDecided); }
    /// <summary>Their item on a board slot: item id, lot ((-1, 0) none).</summary>
    [LuaFn] public (int ItemId, int Lot) TradeTheirs(int board) => Ctx.World.Trade.TheirsAt(board);
    /// <summary>The bag slot we put on a board slot (-1 none).</summary>
    [LuaFn] public int TradeMine(int board) => Ctx.World.Trade.MineAt(board);
    /// <summary>Is a bag slot on our side of the board?</summary>
    [LuaFn] public bool TradeOnBoard(int bagSlot) => Ctx.World.Trade.OnBoard(bagSlot);
    /// <summary>Put a bag slot on the board (UPBOARD; the whole stack: the game boards a slot, not a lot).</summary>
    [LuaFn] public int TradeOfferItem(int slot) { Span<byte> b = [(byte)slot]; return T(ActionKind.TradeOfferItem, 13, b, slot); }
    /// <summary>Take a board slot back (DOWNBOARD).</summary>
    [LuaFn] public int TradeTakeBack(int board) { Span<byte> b = [(byte)board]; return T(ActionKind.TradeTakeBack, 17, b, board); }
    /// <summary>Put money on the board (CENBOARDING, the total offered).</summary>
    [LuaFn] public int TradeOfferMoney(long cen) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, cen); return T(ActionKind.TradeOfferMoney, 21, b, cen); }
    /// <summary>Lock our board (BOARDLOCK).</summary>
    [LuaFn] public int TradeLock() => T(ActionKind.TradeLock, 25, default, 0);
    /// <summary>Confirm the trade (DECIDE; both sides locked first). The trade completes when both decided.</summary>
    [LuaFn] public int TradeConfirm() => T(ActionKind.TradeConfirm, 31, default, 0);
    /// <summary>Cancel the trade (CANCEL_REQ).</summary>
    [LuaFn] public int TradeCancel() => T(ActionKind.TradeCancel, 10, default, 0);
    private int T(ActionKind k, int cmd, ReadOnlySpan<byte> payload, long arg)
    {
        _one[0] = IntentEncoder.Trade(cmd, payload, -1);
        return Ctx.Actions.Issue(k, CallingLayer, arg, cmd, _one).Value;
    }
    /// <summary>Last chat line: speaker handle (as text), text.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public (string Name, string Text) ChatLast() => Ctx.World.Npc.LastChat is { } c ? (c.Speaker.ToString(), c.Text) : ("", "");
    /// <summary>Last whisper: name, text.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public (string Name, string Text) WhisperLast() => Ctx.World.Npc.LastWhisper is { } w ? (w.Name, w.Text) : ("", "");
}

/// <summary>Lua module `know`: learned knowledge (estimate, low, high, samples; -1,-1,-1,0 unknown).</summary>
[LuaModule("know")]
public sealed partial class KnowModule(AgentContext ctx) : ApiModule(ctx)
{
    private (double, double, double, int) E(int mob, MobFact f) { var e = Ctx.Knowledge.Mob(mob, f); return (e.Value, e.Low, e.High, e.Samples); }
    /// <summary>Detect radius.</summary>
    [LuaFn] public (double V, double Lo, double Hi, int N) Detect(int mobId) => E(mobId, MobFact.DetectRadius);
    /// <summary>Chase distance.</summary>
    [LuaFn] public (double V, double Lo, double Hi, int N) Leash(int mobId) => E(mobId, MobFact.ChaseRange);
    /// <summary>Attack reach.</summary>
    [LuaFn] public (double V, double Lo, double Hi, int N) Reach(int mobId) => E(mobId, MobFact.Reach);
    /// <summary>How far its skills reached us (lower bounds; a caster mob's spell range).</summary>
    [LuaFn] public (double V, double Lo, double Hi, int N) SpellReach(int mobId) => E(mobId, MobFact.SpellReach);
    /// <summary>Swing interval (ms).</summary>
    [LuaFn] public (double V, double Lo, double Hi, int N) Interval(int mobId) => E(mobId, MobFact.AttackInterval);
    /// <summary>Family assist radius.</summary>
    [LuaFn] public (double V, double Lo, double Hi, int N) Assist(int familyId) { var e = Ctx.Knowledge.Assist(familyId); return (e.Value, e.Low, e.High, e.Samples); }
    /// <summary>Hits on us: average, max, samples.</summary>
    [LuaFn] public (double Avg, double Max, int N) Hit(int mobId) { var e = Ctx.Hits.Of(Ctx, mobId); return (e.Value, e.High, e.Samples); }
    /// <summary>Armour estimate (not fitted yet).</summary>
    [LuaFn] public (double Ac, double Mr, double Conf) Armour(int mobId) => (-1, -1, 0);
    /// <summary>Dungeon ratio (not learned yet).</summary>
    [LuaFn] public double DungeonRatio(int mapId) => -1;
    /// <summary>NPC role mask.</summary>
    [LuaFn] public int NpcRole(int npcId) => Ctx.Knowledge.NpcRole(npcId);
}

/// <summary>Lua module `time`.</summary>
[LuaModule("time")]
public sealed partial class TimeModule(AgentContext ctx) : ApiModule(ctx)
{
    private readonly Dictionary<long, long> _every = new();
    /// <summary>Tick-start clock as Unix milliseconds. Brains keep times in bb.bot (skip deadlines, the last death...),
    /// which outlives the host process: a process-relative clock started over at every restart, so a stored time lay
    /// hours in the future (a grind wait that never ended, quests skipped far too long).</summary>
    [LuaFn] public long Now() => SystemClock.UnixMs(Ctx.Now);
    /// <summary>Ms since t (a time.now() value).</summary>
    [LuaFn] public long Since(long t) => SystemClock.UnixMs(Ctx.Now) - t;
    /// <summary>Tick counter.</summary>
    [LuaFn] public long Tick() => Ctx.Tick;
    /// <summary>True at most once per ms per key (per layer).</summary>
    [LuaFn]
    public bool Every(int key, int ms)
    {
        var k = ((long)CallingLayer << 32) | (uint)key;
        if (_every.TryGetValue(k, out var t) && Ctx.Now - t < ms) return false;
        _every[k] = Ctx.Now;
        return true;
    }
}

/// <summary>Lua module `ev`.</summary>
[LuaModule("ev")]
public sealed partial class EvModule(AgentContext ctx) : ApiModule(ctx)
{
    /// <summary>Did an event of the kind fire this tick?</summary>
    [LuaFn] public bool Fired(int kind) => Ctx.Events.Fired((EventKind)kind);
    /// <summary>Occurrences in the last ms.</summary>
    [LuaFn] public int Count(int kind, int ms) => Ctx.Events.Count((EventKind)kind, ms, Ctx.Now);
    /// <summary>Most recent: tick, arg1, arg2 (-1 none).</summary>
    [LuaFn] public (long Tick, long A1, long A2) Last(int kind) => Ctx.Events.Last((EventKind)kind) is { } e ? (e.Tick, e.Arg1, e.Arg2) : (-1, -1, -1);
    /// <summary>The latest chat: speaker handle as text, text.</summary>
    [LuaFn(Alloc = Alloc.LuaString)] public (string Name, string Text) ChatText() => Ctx.World.Npc.LastChat is { } c ? (c.Speaker.ToString(), c.Text) : ("", "");
}

/// <summary>Lua module `world`.</summary>
[LuaModule("world")]
public sealed partial class WorldModule(AgentContext ctx) : ApiModule(ctx)
{
    /// <summary>Version of a component (world.SELF, ENTS, BAG, SKILLS, QUESTS, PARTY, MAP).</summary>
    [LuaFn] public int Version(int component) => Ctx.World.Version((WorldComponent)component);
}

/// <summary>What `dbg` writes to (the brain's debug tap).</summary>
public interface IDbgSink
{
    /// <summary>Watch a value.</summary>
    void Watch(string name, double value);
    /// <summary>Profiler mark.</summary>
    void Mark(string section);
    /// <summary>Script line budget: returns false when the layer exhausted it.</summary>
    bool TakeLine();
}

/// <summary>Lua module `dbg`: script logging (category script, gated and budgeted) and watches.</summary>
[LuaModule("dbg")]
public sealed partial class DbgModule(AgentContext ctx) : ApiModule(ctx)
{
    /// <summary>The brain's sink (set by the runtime).</summary>
    public IDbgSink? Sink { get; set; }

    /// <summary>A wall-clock microsecond counter for measuring what a piece of brain code costs (differences only; not
    /// game time - use time.now() for that).</summary>
    [LuaFn] public double Us() => System.Diagnostics.Stopwatch.GetTimestamp() * 1e6 / System.Diagnostics.Stopwatch.Frequency;
    private void Line(LogLevel level, string? fmt, LuaAny args)
    {
        if (!Ctx.Log.IsEnabled(LogCategory.Script, level)) return;
        if (Sink is { } s && level != LogLevel.Crit && !s.TakeLine()) return;
        var text = Format(fmt ?? "", args);
        if (text.Length > 512) text = text[..512] + "...";
        Ctx.Log.Text(LogCategory.Script, level, text, CallingLayer);
    }
    /// <summary>string.format-style formatting in C# (%s %d %i %f %.Nf %x %%).</summary>
    public static string Format(string fmt, LuaAny args)
    {
        var sb = new System.Text.StringBuilder(fmt.Length + 16);
        var ai = 0;
        for (var i = 0; i < fmt.Length; i++)
        {
            var ch = fmt[i];
            if (ch != '%' || i + 1 >= fmt.Length) { sb.Append(ch); continue; }
            var j = i + 1; var prec = -1;
            if (fmt[j] == '%') { sb.Append('%'); i = j; continue; }
            while (j < fmt.Length && (char.IsDigit(fmt[j]) || fmt[j] is '.' or '-' or '+')) { if (fmt[j] == '.') { var k = j + 1; var p = 0; while (k < fmt.Length && char.IsDigit(fmt[k])) p = p * 10 + (fmt[k++] - '0'); prec = p; } j++; }
            if (j >= fmt.Length) { sb.Append(fmt[i..]); break; }
            var conv = fmt[j];
            var arg = ai < args.Count ? ai++ : -1;
            switch (conv)
            {
                case 'd' or 'i': sb.Append(arg < 0 ? "nil" : double.IsNaN(args.Number(arg)) ? args.Text(arg) : ((long)args.Number(arg)).ToString()); break;
                case 'f' or 'g': sb.Append(arg < 0 ? "nil" : args.Number(arg).ToString(prec >= 0 ? "F" + prec : "0.######", System.Globalization.CultureInfo.InvariantCulture)); break;
                case 'x' or 'X': sb.Append(arg < 0 ? "nil" : ((long)args.Number(arg)).ToString(conv == 'x' ? "x" : "X")); break;
                default: sb.Append(arg < 0 ? "nil" : args.Text(arg)); break;
            }
            i = j;
        }
        for (; ai < args.Count; ai++) sb.Append(' ').Append(args.Text(ai));
        return sb.ToString();
    }
    /// <summary>Note line (formatted in C# only when enabled).</summary>
    [LuaFn] public void Log(string fmt, LuaAny args) => Line(LogLevel.Note, fmt, args);
    /// <summary>Info line.</summary>
    [LuaFn] public void Logi(string fmt, LuaAny args) => Line(LogLevel.Info, fmt, args);
    /// <summary>Debug line.</summary>
    [LuaFn] public void Logv(string fmt, LuaAny args) => Line(LogLevel.Debug, fmt, args);
    /// <summary>Crit line (never dropped).</summary>
    [LuaFn] public void Crit(string fmt, LuaAny args) => Line(LogLevel.Crit, fmt, args);
    /// <summary>Is the level on for script lines (dbg.NOTE/INFO/DEBUG/TRACE)?</summary>
    [LuaFn] public bool Enabled(int level) => Ctx.Log.IsEnabled(LogCategory.Script, (LogLevel)level);
    /// <summary>Watch a value in the debugger.</summary>
    [LuaFn] public void Watch(string name, double value) => Sink?.Watch(name ?? "?", value);
    /// <summary>Profiler section boundary.</summary>
    [LuaFn] public void Mark(string section) => Sink?.Mark(section ?? "");
}
