using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;

namespace Fiesta.Bot.Agent;

/// <summary>World components that carry a version counter (incremented on change).</summary>
public enum WorldComponent : byte { Self, Entities, Bag, Skills, Quests, Party, Map, Trade }

/// <summary>Entity kind bits (also the Lua `ents.*` filter values).</summary>
[Flags]
public enum EntityKind : int
{
    None = 0, Mob = 1, Huntable = 2, Npc = 4, Player = 8, Gate = 16, Drop = 32, Aggro = 64, Party = 128, Alive = 256,
    /// <summary>A mob busy with another player (not us, not our party): it swings or casts at them, or they at it, within
    /// the aggro window. Not huntable while it lasts.</summary>
    Engaged = 512,
    All = Mob | Npc | Player | Gate | Drop,
}

/// <summary>Our character's state.</summary>
public sealed class SelfState
{
    /// <summary>Our zone handle, -1 before zone entry.</summary>
    public int Handle { get; internal set; } = -1;
    /// <summary>Character name.</summary>
    public string Name { get; internal set; } = "";
    /// <summary>ClassName id.</summary>
    public int ClassId { get; internal set; }
    /// <summary>Base class of our line (from client data).</summary>
    public int ClassFamily { get; internal set; } = -1;
    /// <summary>Level.</summary>
    public int Level { get; internal set; }
    /// <summary>Experience.</summary>
    public long Exp { get; internal set; }
    /// <summary>Exp the last death took (BAT_EXPLOST), -1 none seen.</summary>
    public long LastExpLost { get; internal set; } = -1;
    /// <summary>Exp at the start / end of this level.</summary>
    public long PrevExp { get; internal set; }
    /// <summary>Exp needed for the next level (cumulative).</summary>
    public long NextExp { get; internal set; }
    /// <summary>HP.</summary>
    public double Hp { get; internal set; }
    /// <summary>Max HP.</summary>
    public double MaxHp { get; internal set; }
    /// <summary>SP.</summary>
    public double Sp { get; internal set; }
    /// <summary>Max SP.</summary>
    public double MaxSp { get; internal set; }
    /// <summary>Last server-confirmed position.</summary>
    public (uint X, uint Y) ServerPos { get; internal set; }
    /// <summary>Believed position (server pos + walk progress).</summary>
    public (double X, double Y) Pos { get; internal set; }
    /// <summary>The end of the run leg we sent last, and until when (monotonic ms) that leg is under way: a chaser runs at where
    /// we run to (the game paths it to our move's end), not where we stand - the run-at-us check reads it.</summary>
    public (double X, double Y) RunTo { get; private set; }
    public long RunToUntil { get; private set; } = long.MinValue;
    /// <summary>We sent a run leg ending at (x,y), under way until <paramref name="until"/> (MoveController).</summary>
    public void RunningTo(double x, double y, long until) { RunTo = (x, y); RunToUntil = until; }
    /// <summary>Facing unit vector.</summary>
    public (double Dx, double Dy) Facing { get; internal set; } = (1, 0);
    /// <summary>Money (seeded at zone entry from the character base).</summary>
    public long Money { get; internal set; }
    /// <summary>Money known (seeded).</summary>
    public bool MoneyKnown { get; internal set; }
    /// <summary>Run speed (units/s).</summary>
    public double RunSpeed { get; internal set; } = 127;
    /// <summary>Run speed on foot (units/s): the last self speed seen while not riding. A fight dismounts, so how fast we
    /// close on a mob is this, not the mount's.</summary>
    public double FootRunSpeed { get; internal set; } = 127;
    /// <summary>Walk speed (units/s).</summary>
    public double WalkSpeed { get; internal set; } = 33;
    /// <summary>Mounted.</summary>
    public bool Mounted { get; internal set; }
    /// <summary>When we last got off a mount (monotonic ms, -1 never): the mount's cooldown (MoverMain CoolTime) runs from
    /// here, and a summon inside it is refused 0x10C2.</summary>
    public long DismountedAt { get; internal set; } = -1;
    /// <summary>Our mount's handle while riding (RIDE_ON), -1 on foot.</summary>
    public int MountHandle { get; internal set; } = -1;
    /// <summary>Our mount's hunger as the game last sent it (MOVER_HUNGRY), -1 never.</summary>
    public int MountHunger { get; internal set; } = -1;
    /// <summary>Dead.</summary>
    public bool Dead { get; internal set; }
    /// <summary>When the last swing started on us has landed at the latest (its start + its attack speed, SWING_START), -1
    /// none. A swing started before our death still lands after an instant revive - wherever the revive put us.</summary>
    public long SwingDueAt { get; internal set; } = -1;
    /// <summary>The last exp loss frame, held until the game's own exp confirms it: when, our exp before it, how much, at
    /// which level and span (-1 at none pending).</summary>
    internal (long At, long Before, long Amount, int Level, long Span) PendingLoss = (-1, 0, 0, 0, 0);
    /// <summary>A loss frame just taken back (amount, level, our exp before it), for the log; (0, 0, 0) none.</summary>
    public (long Amount, int Level, long Before) LossUndone { get; internal set; }
    /// <summary>How long after a loss frame the game's own exp (a zone login's char data) is read as its check (bot
    /// behaviour: the login that follows a map link comes within a second or two).</summary>
    public const long LossCheckMs = 60000;
    /// <summary>Until when a new summon of the mount waits (ms): after a 0x10C3 refusal ('not now - still in a fight') the
    /// game keeps refusing for a while - a skill's motion runs past its hit, battle mode lingers - and asked every tick
    /// NextA drew 14 refusals in 0.7 s (EldGbl01 16:52:19). The hold doubles per refusal in a row (MountHoldMinMs ..
    /// MountHoldMaxMs, bot behaviour) and clears when we are mounted.</summary>
    public long MountHoldUntil { get; internal set; } = -1;
    internal int MountRefusals;
    /// <summary>The first hold after a 0x10C3 mount refusal (bot behaviour).</summary>
    public const int MountHoldMinMs = 250;
    /// <summary>The longest hold (bot behaviour: past the ~1.7 s a Devastate's motion kept the summon refused).</summary>
    public const int MountHoldMaxMs = 2000;
    /// <summary>When we last revived, -1 never.</summary>
    public long RevivedAt { get; internal set; } = -1;
    /// <summary>The abnormal state the game put on us with the last revive (its stasis: we are not attacked while it holds),
    /// -1 none seen. Learned from the wire: the first timed state on us within <see cref="WorldState.ReviveGuardWindowMs"/>
    /// of the revive (NextA: abstate 291 for 5000 ms, 54 ms after the revive, GblDn01 14:59:51).</summary>
    public int ReviveGuardState { get; internal set; } = -1;
    /// <summary>Battle mode asserted this zone session.</summary>
    public bool BattleMode { get; internal set; }
    /// <summary>Soul stone reserves.</summary>
    public int HpStones { get; internal set; }
    /// <summary>SP stones.</summary>
    public int SpStones { get; internal set; }
    /// <summary>Unspent stat points.</summary>
    public int StatPoints { get; internal set; }
    /// <summary>Last time we were hit (ms), -1 never.</summary>
    public long LastHitAt { get; internal set; } = -1;
    /// <summary>When something last hit us (ms) - a damage-over-time tick is no hit by anything (-1 never).</summary>
    public long LastStruckAt { get; internal set; } = -1;
    // damage over time ticking on us (a DOTDAMAGE with no attacker), per abstate: its current run of ticks - the first tick's
    // time, the last's, the damage of the ticks after the first and how many ticks. Its rate is the run's damage over the
    // run's time. Each hit of a poisoning mob applies the state again with a tick of its own, so ticks come in bursts as
    // well as on the state's period: read from the gap between two ticks (and a later gap more than 3x the shortest
    // rejected), two DiaTrumpys' hits 0.1-1 s apart set the gap, and a poison ticking 200 every 3 s read as several hundred
    // dps for the minute it lasted - NextA backed off single Pixies and ArchonJuinors at 'ttd 2.6 s' with 1,236 HP and
    // ~176 dps on it, 3 kills in 10 min (Urg / Linkfield02 19:23-19:32)
    private readonly Dictionary<int, (long First, long Last, long Sum, int N)> _dots = new();
    internal void DotTick(int abstate, long dmg, long now)
    {
        // a tick within 3 of the run's mean gaps after the last (or the run's second tick, which sets the first gap) continues
        // the run; a later one starts a new run - the state ran out and came back, or its pace changed
        if (_dots.TryGetValue(abstate, out var d) && now > d.Last && (d.N < 2 || now - d.Last <= 3 * (d.Last - d.First) / (d.N - 1)))
            _dots[abstate] = (d.First, now, d.Sum + dmg, d.N + 1);
        else _dots[abstate] = (now, now, 0, 1);
    }
    /// <summary>Damage per second of the damage over time ticking on us now: each abstate's current run of ticks (two at
    /// least: a first tick counts once the second shows the pace), its damage after the first tick over the run's time,
    /// while its last tick came within 1.5 of the run's mean gap. A dead Wd_Prock's DoT (~30 dps) ticked through L1Mage's next
    /// fight uncounted; it lost it with the mob at 82 HP (WindyCave 02:49:13-29).</summary>
    public double DotDps(long now)
    {
        double s = 0;
        foreach (var kv in _dots)
        {
            var (first, last, sum, n) = kv.Value;
            if (n < 2 || last <= first) continue;
            var gap = (last - first) / (double)(n - 1);
            if (now - last <= gap * 1.5) s += sum * 1000.0 / (last - first);
        }
        return s;
    }
    /// <summary>Ms until the damage over time ticking on us now ends: the longest time left of the states still ticking
    /// (DotDps's test), int.MaxValue when one's end is not known, 0 none. A 301 s StaMob4Poison took ~130 HP every 3 s while
    /// the tent gave ~125 back, and NextA rested 4 min at ~35 % for nothing (EldFor01 12:37-12:41).</summary>
    public long DotLeftMs(long now)
    {
        long best = 0;
        foreach (var kv in _dots)
        {
            var (first, last, _, n) = kv.Value;
            if (n < 2 || last <= first) continue;
            var gap = (last - first) / (double)(n - 1);
            if (now - last > gap * 1.5) continue;
            var left = AbstateLeftMs(kv.Key, now);
            if (left == long.MaxValue) return int.MaxValue;
            if (left > best) best = left;
        }
        return best;
    }
    /// <summary>Last time we hit something (ms), -1 never.</summary>
    public long LastHitOutAt { get; internal set; } = -1;
    /// <summary>Resting in the tent (pitched, acked by the server): HP and SP come back; the character cannot act.</summary>
    public bool TentPitched { get; internal set; }
    /// <summary>When we (re)spawned last (map login, link, revive).</summary>
    public long SpawnedAt { get; internal set; } = -1;
    /// <summary>In the world (MAP_LOGIN_ACK seen on this link).</summary>
    public bool InWorld { get; internal set; }
    /// <summary>Kills this session.</summary>
    public int Kills { get; internal set; }
    /// <summary>Deaths this session.</summary>
    public int Deaths { get; internal set; }
    /// <summary>Exp gained this session.</summary>
    public long ExpGained { get; internal set; }
    private readonly int[] _abId = new int[64];
    private readonly long[] _abUntil = new long[64];
    private readonly long[] _abStated = new long[64];
    private int _abN;
    private readonly long[] _late = new long[9], _lateSorted = new long[9];
    private int _lateN, _lateAt;
    /// <summary>How long after its stated end the game takes an abstate of ours off: the median of the last resets (0 until
    /// one). Every one on NextA came 813-889 ms late (stun 157 x5, 166 x3, 728 x3; 02:55-03:50) - read as over at the stated
    /// end, a stun let 21 casts through in 10 s, each refused (03:40). An abstate counts as on until its reset arrives or
    /// its stated end plus this.</summary>
    public long AbstateLateMs { get; private set; }

    /// <summary>Hit or hitting within 8 s.</summary>
    public bool InCombat(long now) => (LastHitAt >= 0 && now - LastHitAt < WorldState.CombatWindowMs) || (LastHitOutAt >= 0 && now - LastHitOutAt < WorldState.CombatWindowMs);
    /// <summary>HP percent.</summary>
    public double HpPct => MaxHp > 0 ? Hp * 100 / MaxHp : 0;
    /// <summary>SP percent.</summary>
    public double SpPct => MaxSp > 0 ? Sp * 100 / MaxSp : 0;

    internal void SetAbstate(int id, bool on, long until, long now)
    {
        var held = until == long.MaxValue ? until : until + AbstateLateMs;
        for (var i = 0; i < _abN; i++)
            if (_abId[i] == id)
            {
                if (on) { _abUntil[i] = held; _abStated[i] = until; }
                else
                {
                    if (_abStated[i] != long.MaxValue && now >= _abStated[i]) LearnLate(now - _abStated[i]);
                    _abN--; _abId[i] = _abId[_abN]; _abUntil[i] = _abUntil[_abN]; _abStated[i] = _abStated[_abN];
                }
                return;
            }
        if (on && _abN < _abId.Length) { _abId[_abN] = id; _abUntil[_abN] = held; _abStated[_abN] = until; _abN++; }
    }

    private void LearnLate(long ms)
    {
        _late[_lateAt] = ms; _lateAt = (_lateAt + 1) % _late.Length;
        if (_lateN < _late.Length) _lateN++;
        Array.Copy(_late, _lateSorted, _lateN);
        Array.Sort(_lateSorted, 0, _lateN);
        AbstateLateMs = _lateSorted[_lateN / 2];
    }

    /// <summary>Seed the identity known from the character list (before zone entry).</summary>
    public void Seed(string name, int classId, int classFamily, int level) { Name = name; ClassId = classId; ClassFamily = classFamily; Level = level; }

    /// <summary>Abstate present?</summary>
    public bool HasAbstate(int id, long now) => AbstateLeftMs(id, now) != -1;
    /// <summary>The target our souls are on (-1 none) and how many (NC_BAT_SOULCOLLECT_CMD). The game keeps one soul target
    /// per player: a soul gained on another target starts the count over, they cap at 7, they lapse 3 s after the last gain
    /// or when the target goes, and a skill that demands souls spends them all - each change is sent (a lapse as target
    /// 0xFFFF, count 0), so this mirrors the game.</summary>
    public int SoulTarget { get; internal set; } = -1;
    /// <summary>Souls held on <see cref="SoulTarget"/>.</summary>
    public int Souls { get; internal set; }
    /// <summary>Remaining time of an abstate, -1 if absent, long.MaxValue when unknown duration.</summary>
    public long AbstateLeftMs(int abstateId, long nowMs)
    {
        for (var i = 0; i < _abN; i++)
            if (_abId[i] == abstateId) return _abUntil[i] == long.MaxValue ? long.MaxValue : Math.Max(0, _abUntil[i] - nowMs);
        return -1;
    }
    /// <summary>Abstates held (for snapshots).</summary>
    public int AbstateCount => _abN;
    /// <summary>Displayed stat by id (not decoded yet: -1).</summary>
    public double Stat(int statId) => (uint)statId < (uint)_stats.Length ? _stats[statId] : -1;
    private readonly long[] _stats = InitStats();
    private static long[] InitStats() { var a = new long[0x23]; Array.Fill(a, -1L); return a; }
    internal bool SetStat(int id, long v) { if ((uint)id >= (uint)_stats.Length || _stats[id] == v) return false; _stats[id] = v; return true; }
    /// <summary>Fame (-1 until the character base arrived).</summary>
    public long Fame => _stats[0x20];
    /// <summary>Soul stone capacity (-1 unknown).</summary>
    public (long Hp, long Sp) MaxStones => (_stats[0x21], _stats[0x22]);
    /// <summary>Active abstate i (0 .. AbstateCount-1): wire id and end (monotonic ms, long.MaxValue = no end).</summary>
    public (int Id, long Until) AbstateAt(int i) => (_abId[i], _abUntil[i]);
}

/// <summary>Entities in view as struct-of-arrays with a handle -> slot map (no per-entity objects).</summary>
public sealed class EntityTable
{
    /// <summary>Capacity (entities in view).</summary>
    public const int Cap = 1024;
    private readonly short[] _slotOf = new short[65536];
    private readonly int[] _free = new int[Cap];
    private int _freeN;
    /// <summary>Live slots, dense list (for iteration).</summary>
    internal readonly int[] Live = new int[Cap];
    internal int LiveN;
    private readonly int[] _livePos = new int[Cap];

    internal readonly int[] Handle = new int[Cap];
    internal readonly EntityKind[] Kinds = new EntityKind[Cap];
    internal readonly int[] Mob = new int[Cap];
    internal readonly int[] Lvl = new int[Cap];
    internal readonly double[] HpV = new double[Cap], MaxHpV = new double[Cap];
    internal readonly double[] X = new double[Cap], Y = new double[Cap];
    internal readonly double[] ToX = new double[Cap], ToY = new double[Cap], Spd = new double[Cap];
    internal readonly long[] MoveAt = new long[Cap];
    /// <summary>The entity's last leg was a run (a chase or a run home), not a walk or a stop.</summary>
    internal readonly bool[] Ran = new bool[Cap];
    internal readonly double[] FaceX = new double[Cap], FaceY = new double[Cap];
    internal readonly bool[] HasFace = new bool[Cap];
    internal readonly int[] TargetH = new int[Cap];
    internal readonly long[] HitUsAt = new long[Cap], DamagedAt = new long[Cap], AppearedAt = new long[Cap], SpawnAt = new long[Cap];
    /// <summary>When the entity last showed it was on us (a swing started at us or a hit on us); its <see cref="TargetH"/>
    /// counts as aggro only that long after (<see cref="AggroWindowMs"/>).</summary>
    internal readonly long[] TargetAt = new long[Cap];
    /// <summary>How long a hit on us or a swing started at us keeps an entity "on us": a mob that gave up (leashed home,
    /// switched target) sends nothing, so its last target would otherwise count forever while it stays in view.</summary>
    public const long AggroWindowMs = 10000;
    /// <summary>When the entity was seen giving up on us (a run leg home, away from us - LeashLearner), -1 never: a hit or a
    /// target from before it no longer counts it on us.</summary>
    internal readonly long[] GaveUpAt = new long[Cap];
    internal readonly double[] HitPosX = new double[Cap], HitPosY = new double[Cap], SpawnX = new double[Cap], SpawnY = new double[Cap];
    internal readonly double[] AnchorX = new double[Cap], AnchorY = new double[Cap];
    internal readonly double[] PredKillS = new double[Cap];
    internal readonly double[] DmgToUs = new double[Cap];
    internal readonly int[] HitsOnUs = new int[Cap];
    internal readonly long[] FirstHitUsAt = new long[Cap];
    internal readonly long[] PredJoinAt = new long[Cap];
    /// <summary>Where the entity was when its chase of us began (its first run leg at us, or its first hit), -1 none.</summary>
    internal readonly double[] ChaseFromX = new double[Cap], ChaseFromY = new double[Cap];
    internal readonly bool[] Dead = new bool[Cap];
    /// <summary>The other player a mob is fighting (a swing or a cast between them, either way) and when, -1 none.</summary>
    internal readonly int[] EngagedH = new int[Cap];
    internal readonly long[] EngagedAt = new long[Cap];
    internal readonly long[] DamageByUs = new long[Cap];
    internal readonly long[] FirstHitByUsAt = new long[Cap];
    internal readonly long[] LastHitByUsAt = new long[Cap];
    /// <summary>The entity was on us (hit us or had us as its target) when we died or revived: it may still want us, and
    /// a run at us from anywhere is its old chase, not a first sight.</summary>
    internal readonly bool[] HadUs = new bool[Cap];
    internal readonly string?[] Name = new string?[Cap];
    internal readonly double[] Body = new double[Cap];
    internal readonly long[] LastSwingAt = new long[Cap];
    /// <summary>When the entity last started a swing at us (SWING_START), -1 none seen.</summary>
    internal readonly long[] SwingStartAt = new long[Cap];
    /// <summary>When the entity last started a skill at us (0x244F), -1 never.</summary>
    internal readonly long[] SkillStartAt = new long[Cap];
    internal readonly double[] HitDist = new double[Cap];

    /// <summary>Abnormal states kept per entity (more are dropped: the view shows a few under the target).</summary>
    public const int MaxAbstates = 8;
    internal readonly int[] AbN = new int[Cap];
    internal readonly int[] AbIds = new int[Cap * MaxAbstates];
    internal readonly long[] AbEnds = new long[Cap * MaxAbstates];
    /// <summary>Abnormal states on the entity in slot s (as the server shows them to us).</summary>
    public int AbstateCount(int s) => AbN[s];
    /// <summary>The slot's abstate i: wire id and end (monotonic ms, long.MaxValue = no end).</summary>
    public (int Id, long End) Abstate(int s, int i) => (AbIds[s * MaxAbstates + i], AbEnds[s * MaxAbstates + i]);
    internal void SetAbstate(int s, int id, bool on, long until)
    {
        int b = s * MaxAbstates, n = AbN[s], i = 0;
        while (i < n && AbIds[b + i] != id) i++;
        if (!on)
        {
            if (i == n) return;
            AbIds[b + i] = AbIds[b + n - 1]; AbEnds[b + i] = AbEnds[b + n - 1]; AbN[s] = n - 1;
            return;
        }
        if (i == n) { if (n == MaxAbstates) return; AbN[s] = n + 1; }
        AbIds[b + i] = id; AbEnds[b + i] = until;
    }

    /// <summary>Create.</summary>
    public EntityTable()
    {
        Array.Fill(_slotOf, (short)-1);
        for (var i = 0; i < Cap; i++) _free[i] = Cap - 1 - i;
        _freeN = Cap;
    }

    /// <summary>Capacity.</summary>
    public int Capacity => Cap;
    /// <summary>Entities in view.</summary>
    public int Count => LiveN;
    /// <summary>The i-th live slot (0 .. Count-1).</summary>
    public int LiveSlot(int i) => Live[i];
    /// <summary>Slot of a handle, -1 when not in view.</summary>
    public int SlotOf(int handle) => (uint)handle < 65536 ? _slotOf[handle] : -1;
    /// <summary>Handle of a slot.</summary>
    public int HandleOf(int slot) => Handle[slot];
    /// <summary>Kind bits of a slot (dynamic bits Aggro/Alive/Huntable folded in by the caller).</summary>
    public EntityKind Kind(int slot) => Kinds[slot];
    /// <summary>Mob id (-1 non-mob).</summary>
    public int MobId(int slot) => Mob[slot];
    /// <summary>Level (-1 unknown).</summary>
    public int Level(int slot) => Lvl[slot];
    /// <summary>HP, -1 unknown.</summary>
    public double Hp(int slot) => HpV[slot];
    /// <summary>Max HP.</summary>
    public double MaxHp(int slot) => MaxHpV[slot];
    /// <summary>Is dead.</summary>
    public bool IsDead(int slot) => Dead[slot];
    /// <summary>Name (players, gate destination).</summary>
    public string? NameOf(int slot) => Name[slot];
    /// <summary>Body size.</summary>
    public double BodyOf(int slot) => Body[slot];

    /// <summary>Position extrapolated to now along the current move leg.</summary>
    public (double X, double Y) Pos(int slot, long nowMs)
    {
        var s = Spd[slot];
        if (s <= 0) return (X[slot], Y[slot]);
        double dx = ToX[slot] - X[slot], dy = ToY[slot] - Y[slot];
        var d = Math.Sqrt(dx * dx + dy * dy);
        if (d < 1e-6) return (ToX[slot], ToY[slot]);
        var t = (nowMs - MoveAt[slot]) / 1000.0 * s;
        if (t >= d) return (ToX[slot], ToY[slot]);
        return (X[slot] + dx / d * t, Y[slot] + dy / d * t);
    }
    /// <summary>Where the current move leg ends (its position when standing).</summary>
    public (double X, double Y) LegEnd(int slot) => (ToX[slot], ToY[slot]);
    /// <summary>Velocity (units/s), zero when standing or arrived.</summary>
    public (double Vx, double Vy) Velocity(int slot, long nowMs)
    {
        var s = Spd[slot];
        if (s <= 0) return (0, 0);
        double dx = ToX[slot] - X[slot], dy = ToY[slot] - Y[slot];
        var d = Math.Sqrt(dx * dx + dy * dy);
        if (d < 1e-6 || (nowMs - MoveAt[slot]) / 1000.0 * s >= d) return (0, 0);
        return (dx / d * s, dy / d * s);
    }
    /// <summary>Facing, null if never moved.</summary>
    public (double Dx, double Dy)? Facing(int slot) => HasFace[slot] ? (FaceX[slot], FaceY[slot]) : null;
    /// <summary>Who it targets (-1 unknown).</summary>
    public int TargetOf(int slot) => TargetH[slot];
    /// <summary>Last time it hit us (ms), -1 never.</summary>
    public long LastHitUsAt(int slot) => HitUsAt[slot];
    /// <summary>When the entity last turned back home out of our sight (the leash learner; -1 never).</summary>
    public long LastGaveUpAt(int slot) => GaveUpAt[slot];
    /// <summary>When the entity last targeted us or another (-1 never).</summary>
    public long LastTargetAt(int slot) => TargetAt[slot];
    /// <summary>When the mob last began a skill at us (OtherSkillStart), -1 never.</summary>
    public long SkillAtUsStartedAt(int slot) => SkillStartAt[slot];
    /// <summary>Where it was last damaged (leash origin), null never.</summary>
    public (double X, double Y)? LastHitPos(int slot) => DamagedAt[slot] >= 0 ? (HitPosX[slot], HitPosY[slot]) : null;
    /// <summary>What its chase range is measured from: where it was last damaged (by anyone), else its home - first seen,
    /// or where its last run home ended. A mob gives up a chase at a fixed distance from that spot, not from where the
    /// chase began: a KingCall ridden 818 u off for a pull-out turned home after 673 u while a type figure taken from chase
    /// starts read 2051 u (hits along those chases had moved the spot on; L1Joker, EldPri01 11:37:22).</summary>
    public (double X, double Y) ChaseAnchor(int slot) => (AnchorX[slot], AnchorY[slot]);
    /// <summary>The burst plan's (unscaled) time from our first hit to the kill, recorded on a commit before we hit it
    /// (CombatStats.KillPace); -1 none.</summary>
    public void PredictKill(int slot, double secs) { if (slot >= 0 && DamageByUs[slot] == 0) PredKillS[slot] = secs; }
    /// <summary>The burst predicted this mob joins our fight (JoinWatch tells whether it did); kept from the first prediction.</summary>
    public void PredictJoin(int slot, long now) { if (slot >= 0 && PredJoinAt[slot] < 0) PredJoinAt[slot] = now; }
    /// <summary>Where its chase of us began (its first run leg at us, or its first hit), null when not chasing.</summary>
    public (double X, double Y)? ChaseFrom(int slot) => ChaseFromX[slot] >= 0 ? (ChaseFromX[slot], ChaseFromY[slot]) : null;
    /// <summary>When it appeared through its spawn in our view (ms), -1 when it came into view already spawned.</summary>
    public long SpawnedAt(int slot) => SpawnAt[slot];
    /// <summary>First position seen.</summary>
    public (double X, double Y) SpawnPos(int slot) => (SpawnX[slot], SpawnY[slot]);

    internal int Add(int handle, EntityKind kind, int mob, double x, double y, long now)
    {
        var s = SlotOf(handle);
        if (s < 0)
        {
            if (_freeN == 0) return -1;
            s = _free[--_freeN];
            _slotOf[handle] = (short)s;
            _livePos[s] = LiveN; Live[LiveN++] = s;
            Handle[s] = handle; HpV[s] = -1; MaxHpV[s] = -1; Lvl[s] = -1; TargetH[s] = -1; TargetAt[s] = -1; HitUsAt[s] = -1; DamagedAt[s] = -1; GaveUpAt[s] = -1;
            HasFace[s] = false; Dead[s] = false; DamageByUs[s] = 0; FirstHitByUsAt[s] = -1; LastHitByUsAt[s] = -1; HadUs[s] = false; Name[s] = null; SpawnX[s] = x; SpawnY[s] = y; AnchorX[s] = x; AnchorY[s] = y; PredKillS[s] = -1; DmgToUs[s] = 0; HitsOnUs[s] = 0; FirstHitUsAt[s] = -1; PredJoinAt[s] = -1; AppearedAt[s] = now; SpawnAt[s] = -1; ChaseFromX[s] = -1; ChaseFromY[s] = -1;
            LastSwingAt[s] = -1; SwingStartAt[s] = -1; SkillStartAt[s] = -1; HitDist[s] = -1; AbN[s] = 0; EngagedH[s] = -1; EngagedAt[s] = -1;
        }
        Kinds[s] = kind; Mob[s] = mob; X[s] = x; Y[s] = y; ToX[s] = x; ToY[s] = y; Spd[s] = 0; MoveAt[s] = now; Ran[s] = false;
        return s;
    }

    internal void Remove(int handle)
    {
        var s = SlotOf(handle);
        if (s < 0) return;
        _slotOf[handle] = -1;
        var p = _livePos[s]; var last = Live[--LiveN];
        Live[p] = last; _livePos[last] = p;
        _free[_freeN++] = s;
        Name[s] = null;
    }

    internal void Move(int slot, double fx, double fy, double tx, double ty, double speed, long now, bool run = false)
    {
        Ran[slot] = run;
        X[slot] = fx; Y[slot] = fy; ToX[slot] = tx; ToY[slot] = ty; Spd[slot] = speed; MoveAt[slot] = now;
        double dx = tx - fx, dy = ty - fy; var d = Math.Sqrt(dx * dx + dy * dy);
        if (d > 1e-6) { FaceX[slot] = dx / d; FaceY[slot] = dy / d; HasFace[slot] = true; }
    }

    internal void Stop(int slot, double x, double y, long now) { X[slot] = x; Y[slot] = y; ToX[slot] = x; ToY[slot] = y; Spd[slot] = 0; MoveAt[slot] = now; Ran[slot] = false; }

    /// <summary>Remove everything (map change).</summary>
    public void Clear() { while (LiveN > 0) Remove(Handle[Live[LiveN - 1]]); }
}

/// <summary>Uniform-grid spatial index over the entity table (200 u cells, 64 x 64 buckets hashed by cell; view
/// ranges are far smaller than 64 cells so buckets never alias inside a query).</summary>
public sealed class SpatialGrid
{
    /// <summary>Cell size in world units.</summary>
    public const double CellSize = 200;
    private const int B = 64;
    private readonly int[][] _bucket = new int[B * B][];
    private readonly int[] _bn = new int[B * B];
    private readonly int[] _cellOf = new int[EntityTable.Cap];
    private readonly (int Slot, double D)[] _tmp = new (int, double)[EntityTable.Cap];

    /// <summary>Create.</summary>
    public SpatialGrid() => Array.Fill(_cellOf, -1);

    private static int Cell(double x, double y) => ((int)(y / CellSize) & (B - 1)) * B + ((int)(x / CellSize) & (B - 1));

    /// <summary>Move an entity's cell membership.</summary>
    public void Update(int slot, double x, double y)
    {
        var c = Cell(x, y);
        if (_cellOf[slot] == c) return;
        Remove(slot);
        var a = _bucket[c] ??= new int[8];
        if (_bn[c] == a.Length) { Array.Resize(ref _bucket[c], a.Length * 2); a = _bucket[c]; }
        a[_bn[c]++] = slot;
        _cellOf[slot] = c;
    }

    /// <summary>Remove a slot.</summary>
    public void Remove(int slot)
    {
        var c = _cellOf[slot];
        if (c < 0) return;
        var a = _bucket[c];
        for (var i = 0; i < _bn[c]; i++) if (a[i] == slot) { a[i] = a[--_bn[c]]; break; }
        _cellOf[slot] = -1;
    }

    /// <summary>Clear all.</summary>
    public void Clear() { Array.Clear(_bn); Array.Fill(_cellOf, -1); }

    /// <summary>Write slots within r of (x,y) matching a mask into dest, nearest first; returns the count. The table's
    /// stored (unextrapolated) positions are used for cell membership, extrapolated ones for the distance.</summary>
    public int Query(double x, double y, double r, EntityKind mask, WorldState w, long now, Span<int> dest)
    {
        var n = 0;
        var cr = (int)Math.Ceiling(r / CellSize) + 1;
        if (cr > B / 2) cr = B / 2;
        int cx = (int)(x / CellSize), cy = (int)(y / CellSize);
        var r2 = r * r;
        for (var gy = cy - cr; gy <= cy + cr; gy++)
            for (var gx = cx - cr; gx <= cx + cr; gx++)
            {
                var c = (gy & (B - 1)) * B + (gx & (B - 1));
                var a = _bucket[c];
                for (var i = 0; i < _bn[c]; i++)
                {
                    var s = a[i];
                    var (px, py) = w.Entities.Pos(s, now);
                    double dx = px - x, dy = py - y, d2 = dx * dx + dy * dy;
                    if (d2 > r2 || !w.Matches(s, mask, now)) continue;
                    // insertion sort by distance into _tmp
                    var j = n++;
                    while (j > 0 && _tmp[j - 1].D > d2) { _tmp[j] = _tmp[j - 1]; j--; }
                    _tmp[j] = (s, d2);
                }
            }
        var m = Math.Min(n, dest.Length);
        for (var i = 0; i < m; i++) dest[i] = _tmp[i].Slot;
        return m;
    }

    /// <summary>Nearest slot matching, -1 none (scans the table when r is unbounded: the view is small).</summary>
    public int Nearest(double x, double y, double maxR, EntityKind mask, WorldState w, long now)
    {
        var best = -1; var bd = maxR < 0 ? double.MaxValue : maxR * maxR;
        var table = w.Entities;
        for (var i = 0; i < table.LiveN; i++)
        {
            var s = table.Live[i];
            var (px, py) = table.Pos(s, now);
            double dx = px - x, dy = py - y, d2 = dx * dx + dy * dy;
            if (d2 < bd && w.Matches(s, mask, now)) { bd = d2; best = s; }
        }
        return best;
    }
}

/// <summary>Bag, equipment and per-item indexes.</summary>
public sealed class Inventory
{
    /// <summary>Slots per bag page.</summary>
    public const int PageSlots = 24;
    private readonly int[] _bag = new int[256], _lot = new int[256];
    /// <summary>Worn-equipment slots (box 8) the view keeps.</summary>
    public const int EquipSlots = 64;
    private readonly int[] _equip = new int[EquipSlots];
    private readonly Dictionary<int, int> _count = new();
    private int _used;

    /// <summary>Create.</summary>
    public Inventory() { Array.Fill(_bag, -1); Array.Fill(_equip, -1); Array.Fill(_store, -1); }
    /// <summary>Bag pages: the base two plus the charged bag expansions (<see cref="ChargedPages"/>), or more when the
    /// server has put an item on a later page.</summary>
    public int Pages { get => Math.Max(_seenPages, BasePages + ChargedPages); set => _seenPages = value; }
    private int _seenPages = BasePages;
    /// <summary>The bag's own pages, without expansions.</summary>
    public const int BasePages = 2;
    /// <summary>Pages the active bag expansions add (charged buffs whose ChargedEffect is an inventory row).</summary>
    public int ChargedPages { get; set; }
    /// <summary>Item id and lot at a slot ((-1,0) empty; item id 0 is real).</summary>
    public (int ItemId, int Lot) At(int slot) => (uint)slot < 256 && _bag[slot] >= 0 ? (_bag[slot], _lot[slot]) : (-1, 0);
    /// <summary>Total count of an item id.</summary>
    public int Count(int itemId) => _count.GetValueOrDefault(itemId);
    /// <summary>First slot holding an item id, -1 none.</summary>
    public int Find(int itemId) { for (var i = 0; i < Size; i++) if (_bag[i] == itemId) return i; return -1; }
    /// <summary>Free bag slots.</summary>
    public int Free => Math.Max(0, Size - _used);
    /// <summary>Bag size.</summary>
    public int Size => Pages * PageSlots;
    /// <summary>Used slots.</summary>
    public int Used => _used;
    /// <summary>Equipped item id by equipment slot, -1 none.</summary>
    public int Equipped(int equipSlot) => (uint)equipSlot < EquipSlots ? _equip[equipSlot] : -1;
    /// <summary>HP/SP soul stone reserves (mirrors SelfState).</summary>
    public (int Hp, int Sp) Stones { get; internal set; }

    // ---- personal storage (box 6), as of the keeper's window and the cell changes since
    private readonly int[] _store = new int[StoreCells], _storeLot = new int[StoreCells];
    /// <summary>Storage cells addressable in an item location (10 bits).</summary>
    public const int StoreCells = 1024;
    /// <summary>Storage cell contents ((-1,0) empty or never seen).</summary>
    public (int ItemId, int Lot) StoreAt(int cell) => (uint)cell < StoreCells && _store[cell] >= 0 ? (_store[cell], _storeLot[cell]) : (-1, 0);
    /// <summary>Money held in storage (last window).</summary>
    public long StorageCen { get; internal set; }
    /// <summary>Storage pages the keeper's window reported (0 = never opened).</summary>
    public int StoragePages { get; internal set; }
    /// <summary>When the storage window opened (ms), -1 = not open (closed by another window, a map change).</summary>
    public long StorageOpenAt { get; set; } = -1;
    /// <summary>The last ITEM_UPGRADE_ACK code (-1 none yet).</summary>
    public int LastUpgradeCode { get; set; } = -1;
    /// <summary>Occupied storage cells.</summary>
    public int StoreUsed { get; private set; }

    internal void ClearBox(int box)
    {
        if (box == 9) { Array.Fill(_bag, -1); Array.Clear(_lot); _count.Clear(); _used = 0; }
        else if (box == 8) Array.Fill(_equip, -1);
        else if (box == 6) { Array.Fill(_store, -1); Array.Clear(_storeLot); StoreUsed = 0; }
    }

    /// <summary>Set a cell; returns (old item, old lot).</summary>
    internal (int Item, int Lot) Set(int box, int slot, int item, int lot)
    {
        if (box == 8) { if ((uint)slot < EquipSlots) { var o = _equip[slot]; _equip[slot] = item; return (o, 1); } return (-1, 0); }
        if (box == 6)
        {
            if ((uint)slot >= StoreCells) return (-1, 0);
            var o = (_store[slot], _storeLot[slot]);
            if (o.Item1 >= 0) StoreUsed--;
            _store[slot] = item; _storeLot[slot] = item >= 0 ? Math.Max(1, lot) : 0;
            if (item >= 0) StoreUsed++;
            return o;
        }
        if (box != 9 || (uint)slot >= 256) return (-1, 0);
        // the server puts items where the bag has slots: a slot past our page count means more pages than we assumed
        // (NextA's bag holds items at slots up to 66 while we counted 2 pages of 24: everything past 47 was invisible
        // to the brain yet counted as used, so the bag read 0 free with 45 visible items, 01:40)
        if (item >= 0 && slot >= Size) Pages = slot / PageSlots + 1;
        var old = (_bag[slot], _lot[slot]);
        if (old.Item1 >= 0) { _used--; var c = _count[old.Item1] - old.Item2; if (c <= 0) _count.Remove(old.Item1); else _count[old.Item1] = c; }
        _bag[slot] = item; _lot[slot] = item >= 0 ? Math.Max(1, lot) : 0;
        if (item >= 0) { _used++; _count[item] = _count.GetValueOrDefault(item) + _lot[slot]; }
        return old;
    }
}

/// <summary>Learned skills and cooldowns (incl. groups) as confirmed by the server's cast starts.</summary>
public sealed class SkillBook
{
    private readonly Dictionary<int, long> _readyAt = new();
    private readonly Dictionary<int, long> _groupReadyAt = new();
    private readonly List<int> _learned = new();
    /// <summary>Production fields chosen this session (PRODUCTFIELD_ACK 0x0B01).</summary>
    public HashSet<int> Fields { get; } = new();
    /// <summary>Mastery totals by skill (production skills: SKILLEXP_CLIENT).</summary>
    public Dictionary<int, long> Mastery { get; } = new();
    /// <summary>Version.</summary>
    public int Version { get; private set; }
    /// <summary>Learned?</summary>
    public bool Has(int skillId) => _readyAt.ContainsKey(skillId);
    /// <summary>Learned skills (in order learned).</summary>
    public IReadOnlyList<int> Learned => _learned;

    /// <summary>Milliseconds until ready (0 ready).</summary>
    public long ReadyInMs(int skillId, int group, long nowMs)
    {
        var a = _readyAt.TryGetValue(skillId, out var r) ? Math.Max(0, r - nowMs) : 0;
        var b = group > 0 && _groupReadyAt.TryGetValue(group, out var g) ? Math.Max(0, g - nowMs) : 0;
        return Math.Max(a, b);
    }
    /// <summary>Empower levels (not decoded yet: zeros).</summary>
    public (int Dmg, int Sp, int Dur, int Cd) Empower(int skillId)
        => _empow.TryGetValue(skillId, out var v) ? (v & 0xF, (v >> 4) & 0xF, (v >> 8) & 0xF, (v >> 12) & 0xF) : (0, 0, 0, 0);
    private readonly Dictionary<int, int> _empow = new();
    /// <summary>Set a skill's allocation (the SKILL_EMPOWER bitfield: damage, SP, keep time, cool time, 4 bits each).</summary>
    public void SetEmpower(int skillId, int raw) => _empow[skillId] = raw & 0xFFFF;
    /// <summary>Add to a skill's allocation (an accepted EMPOWALLOC).</summary>
    public void AddEmpower(int skillId, int dmg, int sp, int keep, int cool)
    {
        var (d, s, k, c) = Empower(skillId);
        SetEmpower(skillId, (d + dmg) & 0xF | ((s + sp) & 0xF) << 4 | ((k + keep) & 0xF) << 8 | ((c + cool) & 0xF) << 12);
    }
    /// <summary>Allocations asked for and not answered yet (skill -> the plus bitfield sent).</summary>
    public Dictionary<int, int> PendingEmpower { get; } = new();
    /// <summary>Free empower points (EMPOWPOINT_CMD / the skill list's restempow), -1 not seen yet.</summary>
    public int FreeEmpower { get; set; } = -1;
    /// <summary>Monotonic time the skill itself is ready again (0 = never cast).</summary>
    public long ReadyAt(int skill) => _readyAt.TryGetValue(skill, out var r) ? r : 0;
    /// <summary>Monotonic time a cooldown group is ready again (0 = none).</summary>
    public long GroupReadyAt(int group) => group > 0 && _groupReadyAt.TryGetValue(group, out var g) ? g : 0;
    internal void Learn(int skill, long readyAt) { if (!_readyAt.ContainsKey(skill)) _learned.Add(skill); _readyAt[skill] = readyAt; Version++; }
    internal void Started(int skill, long nowMs, int cooldownMs, int group, int groupMs)
    {
        if (_readyAt.ContainsKey(skill)) _readyAt[skill] = nowMs + cooldownMs;
        if (group > 0) _groupReadyAt[group] = nowMs + groupMs;
        Version++;
    }
    internal void Clear() { _readyAt.Clear(); _groupReadyAt.Clear(); _learned.Clear(); Version++; }
    /// <summary>The game says the skill is still cooling (0x0FC8) when we did not know: not ready before this.</summary>
    internal void HoldUntil(int skill, long readyAt) { if (_readyAt.TryGetValue(skill, out var r) && r < readyAt) { _readyAt[skill] = readyAt; Version++; } }
}

/// <summary>Quest log: active, done, available, progress.</summary>
public sealed class QuestLog
{
    private readonly Dictionary<int, (int Status, long Counts)> _active = new();
    private readonly HashSet<int> _done = new(), _available = new();
    private readonly List<int> _activeList = new();
    /// <summary>Quest log capacity.</summary>
    public const int Capacity = 40;
    /// <summary>Active?</summary>
    public bool IsActive(int questId) => _active.ContainsKey(questId);
    /// <summary>Done?</summary>
    public bool IsDone(int questId) => _done.Contains(questId);
    /// <summary>When the quest was last completed (ms; -1 never this session): a repeatable is done and taken again in one
    /// talk, so 'done' alone and 'still in the log' cannot tell a hand-in that worked from one that did not.</summary>
    public long DoneAt(int questId) => _doneAt.TryGetValue(questId, out var t) ? t : -1;
    private readonly Dictionary<int, long> _doneAt = new();
    /// <summary>Available (readable) now per the server's list.</summary>
    public bool IsAvailable(int questId) => _available.Contains(questId);
    /// <summary>Status byte of an active quest, -1 not active.</summary>
    public int Status(int questId) => _active.TryGetValue(questId, out var q) ? q.Status : -1;
    /// <summary>Have-count of objective i (1-based, 0..5).</summary>
    public int Have(int questId, int objective) => _active.TryGetValue(questId, out var q) && objective is >= 1 and <= 5 ? (int)((q.Counts >> (8 * (objective - 1))) & 0xFF) : 0;
    /// <summary>Active quest ids.</summary>
    public IReadOnlyList<int> Active => _activeList;
    /// <summary>Available quest ids.</summary>
    public IReadOnlyCollection<int> Available => _available;
    /// <summary>Free log slots.</summary>
    public int SlotsFree => Capacity - _active.Count;
    /// <summary>When we last answered a quest dialogue page (QUEST_SCRIPT_CMD_ACK sent; -1 never): a give-up asked within
    /// <see cref="GameRules.GiveUpAfterTalkMs"/> of it is refused (0x0B49).</summary>
    public long LastScriptAnswerAt { get; internal set; } = -1;
    /// <summary>How long before a give-up is taken (0 now).</summary>
    public long GiveUpWaitMs(long now) => LastScriptAnswerAt < 0 ? 0 : Math.Max(0, LastScriptAnswerAt + GameRules.GiveUpAfterTalkMs - now);
    internal void Set(int q, int status, long counts) { if (!_active.ContainsKey(q)) _activeList.Add(q); _active[q] = (status, counts); _available.Remove(q); }
    internal void Done(int q, long now) { _done.Add(q); _doneAt[q] = now; if (_active.Remove(q)) _activeList.Remove(q); }
    internal void Drop(int q) { if (_active.Remove(q)) _activeList.Remove(q); }
    internal void AddAvailable(int q) => _available.Add(q);
    internal void Kill(int q, int objective)
    {
        if (!_active.TryGetValue(q, out var a) || objective < 0 || objective > 4) return;
        var shift = 8 * objective;
        var have = (int)((a.Counts >> shift) & 0xFF) + 1;
        _active[q] = (a.Status, (a.Counts & ~(0xFFL << shift)) | ((long)Math.Min(255, have) << shift));
    }
    internal void Clear() { _active.Clear(); _done.Clear(); _doneAt.Clear(); _available.Clear(); _activeList.Clear(); _talkedUndone.Clear(); }

    // quests whose talk ran their in-progress script ([SCRIPT_DOING]): the talk wants something done first, with the
    // quest's status and counters as they were then
    private readonly Dictionary<int, (int Status, long Counts, long Items)> _talkedUndone = new();
    /// <summary>The quest's talk ran its in-progress script: not ready while its status, counters and items (<paramref
    /// name="items"/>: <see cref="QuestItemsMet"/> then) stay as they are.</summary>
    public void TalkedUndone(int q, long items) { if (_active.TryGetValue(q, out var a)) _talkedUndone[q] = (a.Status, a.Counts, items); }
    /// <summary>Has the quest's talk run its in-progress script since its status, counters or items last changed? The items
    /// count too: a bag item is no counter - NextA bought the Lix [2] Forging Armor for Fighters (380) still wanted after
    /// its talk said 'not done', and the quest never read ready again (Eld 09:16:34, the mark kept over restarts). A mark
    /// saved before items were kept (Items -1) holds while not every item objective is met (<paramref name="itemsAllMet"/>):
    /// a talk-only quest keeps it, one whose items came in since is let go.</summary>
    public bool TalkStillUndone(int q, long items, bool itemsAllMet = false) => _talkedUndone.TryGetValue(q, out var t)
        && _active.TryGetValue(q, out var a) && a.Status == t.Status && a.Counts == t.Counts
        && (t.Items < 0 ? !itemsAllMet : t.Items == items);
    /// <summary>The quest has item objectives and the bag meets every one of them.</summary>
    public static bool QuestItemsAllMet(QuestDef? def, Inventory bag)
    {
        if (def is null) return false;
        var any = false;
        foreach (var o in def.Objectives)
        {
            if (o.Kind != QuestObjectiveKind.Collect || o.ItemId <= 0) continue;
            any = true;
            if (bag.Count(o.ItemId) < o.Need) return false;
        }
        return any;
    }
    /// <summary>The quest's item objectives as the bag meets them: per objective its count held up to its need, packed
    /// (a change in any - an item bought, looted, sold - moves it); 0 for a quest without item objectives.</summary>
    public static long QuestItemsMet(QuestDef? def, Inventory bag)
    {
        if (def is null) return 0;
        long h = 0;
        foreach (var o in def.Objectives)
            if (o.Kind == QuestObjectiveKind.Collect && o.ItemId > 0)
                h = unchecked(h * 1_000_003 + Math.Min(bag.Count(o.ItemId), Math.Max(0, o.Need)) + 1);
        return h & long.MaxValue;   // (never negative: -1 marks a mark saved without items)
    }
    /// <summary>The in-progress talks as kept across host restarts (quest -> [status, counters]): a restart forgot them and
    /// the planner read a quest whose only listed objective is the hand-in talk as ready again - L1Cleric rode to Hopeless
    /// James 2's NPC after every restart and was told the enhancement it asks for is not done (02:31, 08:10).</summary>
    public Dictionary<int, long[]> ExportTalkedUndone() => _talkedUndone.ToDictionary(kv => kv.Key, kv => new long[] { kv.Value.Status, kv.Value.Counts, kv.Value.Items });
    /// <summary>Restore saved in-progress talks (what this session learned already is kept); they hold while the quest
    /// comes back from the login list with the same status and counters.</summary>
    public void ImportTalkedUndone(Dictionary<int, long[]>? saved)
    {
        foreach (var (q, a) in saved ?? new())
            if (a is { Length: >= 2 } && !_talkedUndone.ContainsKey(q)) _talkedUndone[q] = ((int)a[0], a[1], a.Length >= 3 ? a[2] : -1);
    }
}

/// <summary>Party membership.</summary>
public sealed class PartyState
{
    /// <summary>A pending party invitation: the master's name ("" none) and when.</summary>
    public (string Master, long At) Invite { get; set; } = ("", -1);
    /// <summary>A pending friend request: (charid, friendid) as sent ("" none) and when.</summary>
    public (string CharId, string FriendId, long At) FriendRequest { get; set; } = ("", "", -1);
    private readonly List<int> _members = new();
    /// <summary>Member handles in view; returns count.</summary>
    public int Members(Span<int> dest) { var n = Math.Min(dest.Length, _members.Count); for (var i = 0; i < n; i++) dest[i] = _members[i]; return n; }
    /// <summary>Party size.</summary>
    public int Size => _members.Count;
}

/// <summary>Trade window state: None, Asked (a player asks us), Proposed (we asked), Open (the window is up), Done /
/// Failed / Cancelled (how the last trade ended).</summary>
public enum TradePhase : byte { None, Asked, Proposed, Open, Done, Failed, Cancelled }

/// <summary>Trade state, from the trade packets (TradeDecoder).</summary>
public sealed class TradeState
{
    /// <summary>Board slots tracked per side.</summary>
    public const int BoardSlots = 16;
    private readonly int[] _mine = new int[BoardSlots], _theirItem = new int[BoardSlots], _theirLot = new int[BoardSlots];
    /// <summary>Create.</summary>
    public TradeState() { Array.Fill(_mine, -1); Array.Fill(_theirItem, -1); }
    /// <summary>Current phase.</summary>
    public TradePhase Phase { get; internal set; }
    /// <summary>Partner handle, -1 none.</summary>
    public int Partner { get; internal set; } = -1;
    /// <summary>Money on our / their side of the board.</summary>
    public long MyCen { get; internal set; }
    /// <summary>Money on their side.</summary>
    public long TheirCen { get; internal set; }
    /// <summary>Lock / decide flags per side.</summary>
    public bool MyLocked { get; internal set; }
    /// <summary>Their board is locked.</summary>
    public bool TheirLocked { get; internal set; }
    /// <summary>We decided (confirmed).</summary>
    public bool MyDecided { get; internal set; }
    /// <summary>They decided.</summary>
    public bool TheirDecided { get; internal set; }
    /// <summary>Last refusal code of a trade step (0 none) and the command it answered.</summary>
    public (int Code, int Cmd) LastError { get; internal set; }
    /// <summary>When the phase last changed (ms).</summary>
    public long Since { get; internal set; } = -1;
    /// <summary>The bag slot we put on board slot b, -1 none.</summary>
    public int MineAt(int board) => (uint)board < BoardSlots ? _mine[board] : -1;
    /// <summary>Their item on board slot b: (item id, lot), (-1, 0) none.</summary>
    public (int ItemId, int Lot) TheirsAt(int board) => (uint)board < BoardSlots && _theirItem[board] >= 0 ? (_theirItem[board], _theirLot[board]) : (-1, 0);
    /// <summary>Is a bag slot on our board?</summary>
    public bool OnBoard(int bagSlot) { foreach (var m in _mine) if (m == bagSlot) return true; return false; }

    /// <summary>Forget a proposal we declined (no answer to a decline is expected).</summary>
    public void Forget(long now) => Reset(TradePhase.None, -1, now);

    internal void Reset(TradePhase phase, int partner, long now)
    {
        Phase = phase; Partner = partner; Since = now; MyCen = TheirCen = 0;
        MyLocked = TheirLocked = MyDecided = TheirDecided = false;
        Array.Fill(_mine, -1); Array.Fill(_theirItem, -1); Array.Clear(_theirLot);
    }

    internal void Apply(in InboundEvent e, long now)
    {
        int b = (int)e.B;
        switch (e.A)
        {
            case 2: Reset(TradePhase.Asked, b, now); break;
            case 4: LastError = ((int)e.B, 1); Reset(TradePhase.Failed, -1, now); break;
            case 7 or 8: Reset(TradePhase.Cancelled, -1, now); break;
            case 9: Reset(TradePhase.Open, b, now); break;
            case 11 or 12: Reset(TradePhase.Cancelled, -1, now); break;
            case 14 or 18 or 22 or 26 or 32: LastError = ((int)e.B, (int)e.A - 1); break;
            case 15: if ((uint)e.C < BoardSlots) _mine[e.C] = b; MyLocked = MyDecided = false; break;
            case 16: if ((uint)b < BoardSlots) { _theirItem[b] = (int)e.C; _theirLot[b] = (int)e.X; } TheirLocked = TheirDecided = false; break;
            case 19: if ((uint)b < BoardSlots) _mine[b] = -1; MyLocked = MyDecided = false; break;
            case 20: if ((uint)b < BoardSlots) _theirItem[b] = -1; TheirLocked = TheirDecided = false; break;
            case 23: MyCen = e.C; MyLocked = MyDecided = false; break;
            case 24: TheirCen = e.C; TheirLocked = TheirDecided = false; break;
            case 27: MyLocked = true; break;
            case 28: TheirLocked = true; break;
            case 29: MyLocked = MyDecided = false; break;
            case 30: TheirLocked = TheirDecided = false; break;
            case 33: MyDecided = true; break;
            case 34: TheirDecided = true; break;
            case 35: LastError = ((int)e.B, 35); Phase = TradePhase.Failed; Since = now; break;
            case 36: Phase = TradePhase.Done; Since = now; break;
        }
    }
}

/// <summary>Instance scenario state of the current map (reset on a map change).</summary>
public sealed class ScenarioState
{
    /// <summary>Trigger areas the server asked us to confirm, oldest first, with when (ms); cleared when confirmed.</summary>
    public List<(string Area, long At)> Asked { get; } = new();
    /// <summary>Areas confirmed on this map.</summary>
    public HashSet<string> Confirmed { get; } = new(StringComparer.Ordinal);
    /// <summary>Doors by handle: state (0 closed as the client draws it; the meaning is logged, not assumed), block name.</summary>
    public Dictionary<int, (int State, string Block, uint X, uint Y)> Doors { get; } = new();
    /// <summary>Objects the scenario turned into mobs (5) / NPCs (4), by handle.</summary>
    public Dictionary<int, int> ObjTypes { get; } = new();
    /// <summary>The scenario timer: seconds when set and when (ms); (-1, -1) none.</summary>
    public (long Seconds, long At) Timer { get; internal set; } = (-1, -1);
    /// <summary>Last scenario message (system message text or notice id).</summary>
    public string LastMessage { get; internal set; } = "";
    /// <summary>Any scenario packet seen on this map.</summary>
    public bool Active { get; internal set; }
    /// <summary>The current wave: the mobs that appeared since the last area confirm (handles) and when it began (ms, -1
    /// none). A room's wave is cleared when every one of them is dead or gone.</summary>
    public HashSet<int> Wave { get; } = new();
    /// <summary>When the current wave began (the last area confirm), -1 none.</summary>
    public long WaveAt { get; private set; } = -1;
    /// <summary>Begin a wave (an area was confirmed).</summary>
    public void BeginWave(long now) { Wave.Clear(); WaveAt = now; }

    internal void Clear() { Asked.Clear(); Confirmed.Clear(); Doors.Clear(); ObjTypes.Clear(); Timer = (-1, -1); LastMessage = ""; Active = false; Wave.Clear(); WaveAt = -1; }

    internal void Apply(in InboundEvent e, long now)
    {
        Active = true;
        switch (e.A)
        {
            case 5 when e.Text is { } a: if (!Asked.Exists(x => x.Area == a)) Asked.Add((a, now)); break;
            case 9: Doors[e.Handle] = Doors.TryGetValue(e.Handle, out var d) ? d with { State = (int)e.B } : ((int)e.B, "", 0, 0); break;
            case 1000: Doors[e.Handle] = ((int)e.B, e.Text ?? "", e.X, e.Y); break;
            case 11: ObjTypes[e.Handle] = (int)e.B; break;
            case 22: Timer = (e.B, now); break;
            case 34: Timer = (-1, -1); break;
            case 27: LastMessage = e.Text ?? ""; break;
            case 4: LastMessage = $"notice {e.B}"; break;
        }
    }
}

/// <summary>Current map.</summary>
public sealed class MapState
{
    /// <summary>Map id (-1 unknown).</summary>
    public int MapId { get; internal set; } = -1;
    /// <summary>Map short name.</summary>
    public string MapName { get; internal set; } = "";
    /// <summary>Instance map?</summary>
    public bool IsInstance { get; internal set; }
    /// <summary>The server's field map type for this map (MAP_FIELD_ATTRIBUTE; -1 not received yet).</summary>
    public int FieldType { get; internal set; } = -1;
    /// <summary>Revive items allowed here (MAP_CAN_USE_REVIVEITEM).</summary>
    public bool ReviveItems { get; internal set; } = true;
}

/// <summary>The open shop / menu / dialogue state the NPC procedures read.</summary>
public sealed class NpcState
{
    /// <summary>The last soul stone window: HP price, HP cap, SP price, SP cap, when (ms; -1 never).</summary>
    public (int HpPrice, int HpCap, int SpPrice, int SpCap, long At) StonePrices { get; internal set; } = (-1, -1, -1, -1, -1);
    /// <summary>Shop list: npc handle, opened at, items (slot, item id).</summary>
    public int ShopNpc { get; internal set; } = -1;
    /// <summary>Opcode of the shop table.</summary>
    public int ShopKind { get; internal set; }
    /// <summary>When the shop list arrived (ms), -1 none.</summary>
    public long ShopAt { get; internal set; } = -1;
    /// <summary>Shop items.</summary>
    public List<(int Slot, int ItemId)> ShopItems { get; } = new();
    /// <summary>Last server menu (title, npc, options).</summary>
    public (string Title, int Npc, (byte Reply, string Text)[] Options, long At)? Menu { get; internal set; }
    /// <summary>Last NPC menu request (mob id, at).</summary>
    public (int MobId, long At)? NpcMenu { get; internal set; }
    /// <summary>Last quest script step.</summary>
    public (int Quest, int Cmd, long Data, int Npc, long At)? Script { get; internal set; }
    /// <summary>Last death menu (seconds, at).</summary>
    public (long Seconds, long At)? DeadMenu { get; internal set; }
    /// <summary>Last chat (speaker, text).</summary>
    public (int Speaker, string Text)? LastChat { get; internal set; }
    /// <summary>Last whisper (name, text).</summary>
    public (string Name, string Text)? LastWhisper { get; internal set; }
}

/// <summary>Everything one bot knows, owned by its tick thread. Inbound events are applied at the start of the tick.</summary>
public sealed class WorldState
{
    /// <summary>A hit within this long keeps us in combat (bot behaviour).</summary>
    /// <summary>How soon after a revive the state the game puts on us counts as the revive's stasis (the map login that
    /// follows the revive; bot behaviour, wider than the 54 ms seen).</summary>
    public const long ReviveGuardWindowMs = 2000;
    public const int CombatWindowMs = 8000;
    private readonly int[] _versions = new int[8];
    /// <summary>Self.</summary>
    public SelfState Self { get; } = new();
    /// <summary>Entities.</summary>
    public EntityTable Entities { get; } = new();
    /// <summary>Spatial index over entities.</summary>
    public SpatialGrid Grid { get; } = new();
    /// <summary>The mob whose run at us in the move just applied made it aggro (it was not on us before); -1 none.</summary>
    public int NewChaser { get; private set; } = -1;
    // handles of mobs that were on us (or we on them) when they left our view: one that comes back still wanting us runs
    // at us from anywhere, which is no first sight of us (the slot it comes back in knows nothing of it). Kept per map.
    private readonly int[] _hadUsH = new int[HadUsCap];
    private int _hadUsN, _hadUsAt;
    /// <summary>Handles remembered as having had us (bot behaviour: more than ever chase one bot on a map visit).</summary>
    public const int HadUsCap = 64;
    // a fight we left: a mob we damaged that leaves our view or that we leave behind (a map change) alive - the time we
    // spent on it counts against its type, so a type we keep failing to finish is not priced as cheap as one we kill
    // (fights left or fled cost nothing before: only kills added fight time)
    private static int StateIx(ClientData cd, string? name) => name is { Length: > 0 } && name != "-" ? cd.StateIndexByName(name) : -1;
    private void Abandoned(int s)
    {
        if (s < 0 || Entities.DamageByUs[s] <= 0 || Entities.IsDead(s) || Entities.Mob[s] < 0 || Entities.FirstHitByUsAt[s] < 0) return;
        Economy.Abandoned(Entities.Mob[s], Math.Max(0, Entities.LastHitByUsAt[s] - Entities.FirstHitByUsAt[s]));
    }
    private void RememberHadUs(int h)
    {
        for (var i = 0; i < _hadUsN; i++) if (_hadUsH[i] == h) return;
        if (_hadUsN < HadUsCap) _hadUsH[_hadUsN++] = h;
        else { _hadUsH[_hadUsAt] = h; _hadUsAt = (_hadUsAt + 1) % HadUsCap; }
    }
    private bool HadUsBefore(int h)
    {
        for (var i = 0; i < _hadUsN; i++) if (_hadUsH[i] == h) return true;
        return false;
    }
    /// <summary>That mob's distance from us where its chase leg started.</summary>
    public double NewChaserDist { get; private set; }
    /// <summary>The new chaser's leg before this one was a run already: it was chasing (us before a death or a revive,
    /// someone else) or running home - its run is no first sight of us.</summary>
    public bool NewChaserRan { get; private set; }
    /// <summary>Bag and equipment.</summary>
    public Inventory Bag { get; } = new();
    /// <summary>Skills.</summary>
    public SkillBook Skills { get; } = new();
    /// <summary>Quests.</summary>
    public QuestLog Quests { get; } = new();
    /// <summary>Party.</summary>
    public PartyState Party { get; } = new();
    /// <summary>Trade.</summary>
    public TradeState Trade { get; } = new();
    /// <summary>What our fighting measures (damage per skill, swings, cast spacing, stone heals).</summary>
    public CombatStats Fight { get; } = new();
    /// <summary>Active charged buffs: key -> ChargedEffect handle (from the login list).</summary>
    public readonly Dictionary<long, int> ChargedBuffs = new();
    /// <summary>When the last HP (0) / SP (1) soul stone was taken (monotonic ms), -1 none.</summary>
    public readonly long[] StoneUsedAt = [-1, -1];
    /// <summary>Exp, money, stone spend and deaths over the last hour.</summary>
    public Economy Economy { get; } = new();
    /// <summary>Every money change with its cause (persisted by the supervisor).</summary>
    public MoneyLedger Ledger { get; } = new();

    /// <summary>Wires the ledger's finished entries into the economy (trade income = donated cen).</summary>
    public WorldState()
    {
        Ledger.Emitted = e =>
        {
            if (e.Cause == MoneyCause.Trade && e.Delta > 0) Economy.Donated(e.Delta);
            // a shop buy of what is bought once (worn, or does not stack: gear, a mount, a book) is not upkeep (Economy.Spend)
            if (e.Cause == MoneyCause.Buy && e.Delta < 0 && Data?.Item(e.Id) is { } it && (it.Equip > 0 || it.MaxLot <= 1))
                Economy.OneOffSpent(-e.Delta);
        };
    }
    /// <summary>Instance scenario state.</summary>
    public ScenarioState Scenario { get; } = new();
    /// <summary>Map.</summary>
    public MapState Map { get; } = new();
    /// <summary>Open shop / menus / dialogue.</summary>
    public NpcState Npc { get; } = new();
    /// <summary>Client data (for names, bodies).</summary>
    public IClientData? Data { get; set; }
    /// <summary>Knowledge (learners write).</summary>
    public IKnowledgeStore? Knowledge { get; set; }
    /// <summary>Link up.</summary>
    public bool LinkUp { get; internal set; }
    /// <summary>Events applied (lifetime).</summary>
    public long Applied { get; private set; }

    /// <summary>Version of a component (incremented on every change).</summary>
    public int Version(WorldComponent component) => _versions[(int)component];
    private void Bump(WorldComponent c) => _versions[(int)c]++;

    /// <summary>The slot's kind with the dynamic bits folded in (Alive, Aggro, Huntable).</summary>
    // a swing or a cast between a mob and another player (either way round): the mob is that player's fight. Not one of
    // ours: our party's fights are ours to join.
    private void Engage(int attacker, int defender, int me, long now)
    {
        if (attacker < 0 || defender < 0 || attacker == me || defender == me) return;
        var a = Entities.SlotOf(attacker); var d = Entities.SlotOf(defender);
        if (a < 0 || d < 0) return;
        var ka = Entities.Kinds[a]; var kd = Entities.Kinds[d];
        int mob, player;
        if ((ka & EntityKind.Mob) != 0 && (kd & EntityKind.Player) != 0) { mob = a; player = d; }
        else if ((ka & EntityKind.Player) != 0 && (kd & EntityKind.Mob) != 0) { mob = d; player = a; }
        else return;
        if ((Entities.Kinds[player] & EntityKind.Party) != 0) return;
        Entities.EngagedH[mob] = Entities.Handle[player]; Entities.EngagedAt[mob] = now;
    }

    public EntityKind KindOf(int slot, long now)
    {
        var k = Entities.Kinds[slot];
        if (!Entities.Dead[slot]) k |= EntityKind.Alive;
        var hit = Entities.HitUsAt[slot];
        var tat = Entities.TargetAt[slot];
        // only the living are on us: a mob killed seconds after its last hit still read Aggro, the flee check picked it as
        // the nearest attacker, its burst said 'no target' (= not commit) and NextA ran at 43 % HP from a MasicStaff that
        // had died 8 s before - and died running (EldCem01 15:09:55-15:10:16)
        // ... and only since it last gave up on us (a run home, away from us): its last hit kept it 'on us' for 10 s while it
        // ran 1,800 u home, and L1Mage rode after a Fox and a SubFox into their pack on 'the fight with them is ours'
        // (EldCem01 13:14:21-43)
        var gave = Entities.GaveUpAt[slot];
        // (a mob on the players' side - a town guard - is never on us, whatever it runs at)
        if (!Entities.Dead[slot] && Data?.Mob(Entities.Mob[slot]) is not { IsPlayerSide: true }
            && ((hit >= 0 && hit > gave && now - hit < EntityTable.AggroWindowMs)
                || (Entities.TargetH[slot] == Self.Handle && Self.Handle >= 0 && tat >= 0 && tat > gave && now - tat < EntityTable.AggroWindowMs))) k |= EntityKind.Aggro;
        // busy with another player and not with us: it runs at them, away from us. L1Cleric chased SkelArchers and a
        // SkelWarrior that were fighting L1Joker - 'not closing' (529 -> 625 u while we ran 618 u), out of its zone, back,
        // 41 go <-> work rounds in 10 min (RouTemDn01 16:04-16:08)
        var engaged = !Entities.Dead[slot] && (k & EntityKind.Aggro) == 0 && Entities.EngagedAt[slot] >= 0 && now - Entities.EngagedAt[slot] < EntityTable.AggroWindowMs;
        if (engaged) k |= EntityKind.Engaged;
        // huntable: a live mob that has hit points and is not on the player side (gathering nodes have MaxHP 0), and not
        // another player's fight
        if (!engaged && (k & EntityKind.Mob) != 0 && !Entities.Dead[slot] && Data?.Mob(Entities.Mob[slot]) is not { IsPlayerSide: true } && Data?.Mob(Entities.Mob[slot]) is not { MaxHp: 0 }) k |= EntityKind.Huntable;
        return k;
    }

    /// <summary>Filter: the type bits of the mask (Mob/Npc/Player/Gate/Drop) are alternatives, the flag bits
    /// (Huntable/Aggro/Party/Alive) are all required. A mask of 0 means Huntable.</summary>
    public bool Matches(int slot, EntityKind mask, long now)
    {
        if (mask == EntityKind.None) mask = EntityKind.Huntable;
        var k = KindOf(slot, now);
        var type = mask & EntityKind.All; var flags = mask & ~EntityKind.All;
        return (type == 0 || (k & type) != 0) && (k & flags) == flags;
    }

    /// <summary>Apply one inbound event and raise the derived brain events.</summary>
    /// <summary>Our revive request went unanswered while our HP is above 0: the game holds us alive (revived where we fell,
    /// with no revive answer or map entry) - L1Joker had 31 HP on its death spot and every revive request unanswered for 5
    /// min, the brain reading it dead while mobs ran at it (ValDn01 11:02:39-11:07). True when it cleared the dead flag.</summary>
    public bool AliveAfterAll(BrainEventBus ev, long now)
    {
        if (!Self.Dead || Self.Hp <= 0) return false;
        Self.Dead = false; Self.SpawnedAt = now;
        Bump(WorldComponent.Self);
        ev.Raise(EventKind.Revived, Map.MapId);
        return true;
    }

    public void Apply(in InboundEvent e, BrainEventBus ev, long now)
    {
        Applied++;
        Ledger.Advance(now);
        var me = Self.Handle;
        switch (e.Kind)
        {
            case InboundKind.EntityAppeared:
            {
                if (e.Handle == me) { Self.ServerPos = (e.X, e.Y); break; }
                var kind = (EntityKind)(int)(e.A & ~Fiesta.Bot.Protocol.EntityDecoder.KSpawning);
                var s = Entities.Add(e.Handle, kind, (int)e.B, e.X, e.Y, now);
                if (s < 0) break;
                if ((e.A & Fiesta.Bot.Protocol.EntityDecoder.KSpawning) != 0) Entities.SpawnAt[s] = now;
                if (e.C >= 0) Entities.Lvl[s] = (int)e.C;
                Entities.Name[s] = e.Text;
                if (HadUsBefore(e.Handle)) Entities.HadUs[s] = true;
                if (Scenario.WaveAt >= 0 && (kind & EntityKind.Mob) != 0) Scenario.Wave.Add(e.Handle);
                if ((kind & (EntityKind.Mob | EntityKind.Npc)) != 0 && Data?.Mob((int)e.B) is { } mi)
                {
                    if (Entities.Lvl[s] < 0) Entities.Lvl[s] = mi.Level;
                    Entities.MaxHpV[s] = mi.MaxHp; Entities.HpV[s] = mi.MaxHp;
                    Entities.Body[s] = GameRules.MobBody(mi);
                    Entities.Name[s] ??= mi.Name;
                }
                else Entities.Body[s] = GameRules.PlayerBody;
                // a ground item names what it fell from (DROPEDITEM dropmobhandle): that type drops it
                if ((kind & EntityKind.Drop) != 0 && e.Handle2 >= 0 && Knowledge is KnowledgeStore kds)
                {
                    var ds = Entities.SlotOf(e.Handle2);
                    if (ds >= 0 && Entities.Mob[ds] >= 0) kds.SampleDrop(Entities.Mob[ds], (int)e.B);
                }
                Grid.Update(s, e.X, e.Y);
                Bump(WorldComponent.Entities);
                ev.Raise(EventKind.EntityAppeared, e.Handle, (long)kind);
                break;
            }
            case InboundKind.EntityLeft:
            {
                var s = Entities.SlotOf(e.Handle);
                if (s < 0) break;
                var wasAggro = Entities.HitUsAt[s] >= 0 && now - Entities.HitUsAt[s] < EntityTable.AggroWindowMs;
                if (Entities.HadUs[s] || Entities.HitUsAt[s] >= 0 || Entities.TargetH[s] == me || Entities.DamageByUs[s] > 0) RememberHadUs(e.Handle);
                Abandoned(s);
                Grid.Remove(s);
                Entities.Remove(e.Handle);
                Bump(WorldComponent.Entities);
                ev.Raise(EventKind.EntityLeft, e.Handle, 0);
                if (wasAggro) ev.Raise(EventKind.AggroLost, e.Handle);
                break;
            }
            case InboundKind.EntityMoved:
            {
                if (e.Handle == me) break;
                var s = Entities.SlotOf(e.Handle);
                if (s < 0) break;
                NewChaser = -1;
                // A mob that has picked us runs at us in short legs, each ending on our position (capture 2026-11-28,
                // AggroAndHerbs: a Fire Nix's RUN legs ended 4-10 u from the player, then STOP, SWING_START, the hit).
                // That is aggro seconds before the first swing: a bot that only counted hits dragged a tail of chasers
                // through Marlone Clan's Hideout and met them all at once.
                // (never one on the players' side: a Town Guard runs to us to fight what chases us, and read as our attacker
                // L1Archer 'committed' a 5,238 s fight on two of them 34 times in 10 min, every swing and skill refused, its
                // hand-in trip held in Urg - 13:41-13:45)
                if (e.Handle2 == 1 && me >= 0 && Entities.Mob[s] >= 0 && !Entities.IsDead(s) && Data?.Mob(Entities.Mob[s]) is not { IsPlayerSide: true })
                {
                    var dSelf = Math.Min(Math.Sqrt((e.X - Self.Pos.X) * (e.X - Self.Pos.X) + (e.Y - Self.Pos.Y) * (e.Y - Self.Pos.Y)),
                                         Math.Sqrt(((double)e.X - Self.ServerPos.X) * ((double)e.X - Self.ServerPos.X) + ((double)e.Y - Self.ServerPos.Y) * ((double)e.Y - Self.ServerPos.Y)));
                    // ... or at the end of the run leg we are on: a chaser runs at where we run to. Three GiantElvenTrees ran
                    // to within 50 u of L1Archer's leg ends, 200 u ahead of it, through 27 s of a kite that none of them hit;
                    // read as off us, the kite ended on '0 on us' and they were on it 1.2 s later, dead (EldSleep01
                    // 19:12:46-48)
                    if (Self.RunToUntil > now)
                        dSelf = Math.Min(dSelf, Math.Sqrt((e.X - Self.RunTo.X) * (e.X - Self.RunTo.X) + (e.Y - Self.RunTo.Y) * (e.Y - Self.RunTo.Y)));
                    // ... or at its reach from us, coming closer: a chase leg ends where the mob can hit us, not on us. A
                    // WereBearFighter (reach 72 u learned) ran at L1Cleric in legs ending 72 u off for 1.2 s before one
                    // landed on it; the fight committed to a GoblinSwordman alone, got off the mount and one 1,119-HP hit
                    // killed it (EldGbl01 17:41:31.9-34.8)
                    var chaseTol = GameRules.PlayerBody;
                    if (Knowledge is { } kr && Entities.Mob[s] >= 0)
                    {
                        var sw = kr.Mob(Entities.Mob[s], MobFact.Reach); var sp = kr.Mob(Entities.Mob[s], MobFact.SpellReach);
                        var r = Math.Max(sw.Samples > 0 ? sw.Value : 0, sp.Samples > 0 ? sp.Value : 0);
                        if (r > 0) chaseTol += r;
                    }
                    var dFrom = Math.Sqrt((e.A - Self.Pos.X) * (e.A - Self.Pos.X) + (e.B - Self.Pos.Y) * (e.B - Self.Pos.Y));
                    // ... or aimed at us, ending within the farthest reach the type has shown: the run's line passes through
                    // us (within our body) and stops short of us. The reach estimate sits below some of its readings (a
                    // WereBear's at 49 u, readings up to 70): its leg from 165 u ending 63 u off L1Mage, on a line through
                    // it, was not read as aggro, the flight 'held - nothing after us within 400 u', and its first hit stunned
                    // the mage in the saddle (EldGbl01 20:30:12.28-13.68, dead at 16.7)
                    var aimed = false;
                    if (dSelf < dFrom && Knowledge is { } kh)
                    {
                        double lx = (double)e.X - e.A, ly = (double)e.Y - e.B, len = Math.Sqrt(lx * lx + ly * ly);
                        double ux = Self.Pos.X - e.A, uy = Self.Pos.Y - e.B;
                        if (len > 1 && (ux * lx + uy * ly) / len >= len && Math.Abs(ux * ly - uy * lx) / len <= GameRules.PlayerBody)
                        {
                            var sw = kh.Mob(Entities.Mob[s], MobFact.Reach); var sp = kh.Mob(Entities.Mob[s], MobFact.SpellReach);
                            var far = Math.Max(sw.Samples > 0 && !double.IsNaN(sw.High) ? sw.High : 0, sp.Samples > 0 && !double.IsNaN(sp.High) ? sp.High : 0);
                            aimed = dSelf <= GameRules.PlayerBody + far;
                        }
                    }
                    if (dSelf <= GameRules.PlayerBody || (dSelf <= chaseTol && dSelf < dFrom) || aimed)
                    {
                        var wasOnUs = (KindOf(s, now) & EntityKind.Aggro) != 0;
                        Entities.TargetH[s] = me; Entities.TargetAt[s] = now;
                        if (!wasOnUs)
                        {
                            NewChaser = e.Handle;
                            if (Entities.ChaseFromX[s] < 0) { Entities.ChaseFromX[s] = e.A; Entities.ChaseFromY[s] = e.B; }
                            NewChaserRan = Entities.Ran[s];
                            NewChaserDist = Math.Sqrt((e.A - Self.Pos.X) * (e.A - Self.Pos.X) + (e.B - Self.Pos.Y) * (e.B - Self.Pos.Y));
                            ev.Raise(EventKind.AggroGained, e.Handle);
                        }
                    }
                }
                Entities.Move(s, e.A, e.B, e.X, e.Y, e.C > 0 ? e.C : 100, now, e.Handle2 == 1);
                Grid.Update(s, e.A, e.B);
                break;
            }
            case InboundKind.SkillWarp:
            {
                // a skill put someone at (X,Y) at once: us (a dash) or a mob - where it stands now, standing
                if (e.Handle == me) { Self.ServerPos = (e.X, e.Y); Self.Pos = (e.X, e.Y); break; }
                var s = Entities.SlotOf(e.Handle);
                if (s < 0) break;
                Entities.Stop(s, e.X, e.Y, now);
                Grid.Update(s, e.X, e.Y);
                break;
            }
            case InboundKind.EntityStopped:
            {
                if (e.Handle == me) { Self.ServerPos = (e.X, e.Y); break; }
                var s = Entities.SlotOf(e.Handle);
                if (s < 0) break;
                Entities.Stop(s, e.X, e.Y, now);
                Grid.Update(s, e.X, e.Y);
                break;
            }
            case InboundKind.EntityHp:
            {
                var s = Entities.SlotOf(e.Handle);
                if (s < 0) break;
                Entities.HpV[s] = e.A; Entities.MaxHpV[s] = e.B;
                if (e.C > 0) Entities.Lvl[s] = (int)e.C;
                break;
            }
            case InboundKind.EntityTarget:
                break;
            case InboundKind.EntityDied:
            {
                if (e.Handle == me) break;
                var s = Entities.SlotOf(e.Handle);
                if (s < 0) break;
                Entities.Dead[s] = true; Entities.HpV[s] = 0; Entities.Spd[s] = 0; Entities.AbN[s] = 0;   // a corpse shows no states (the server never resets them)
                var mob = Entities.Mob[s];
                if (mob >= 0 && Knowledge is KnowledgeStore kds) kds.SampleDeathSeen(mob);   // (the drop rates' denominator)
                if (e.Handle2 == me || Entities.DamageByUs[s] > 0)
                {
                    // the plan's pace: our real time from the first hit to the kill over its prediction, on a target we did
                    // nearly all the damage to (a kill shared with others is quicker than ours)
                    var maxHp = Entities.MaxHpV[s] > 0 ? Entities.MaxHpV[s] : (Data?.Mob(mob)?.MaxHp ?? 0);
                    if (Entities.PredKillS[s] > 0 && Entities.FirstHitByUsAt[s] >= 0 && maxHp > 0 && Entities.DamageByUs[s] >= 0.9 * maxHp)
                    {
                        var real = (now - Entities.FirstHitByUsAt[s]) / 1000.0;
                        if (real >= 1) Fight.KillPaceSample(real / Entities.PredKillS[s]);
                    }
                    Economy.Killed(mob, Entities.FirstHitByUsAt[s], now, Self.Level);
                    Self.Kills++;
                    ev.Raise(EventKind.Kill, e.Handle, mob);
                }
                if (Entities.HitUsAt[s] >= 0 && now - Entities.HitUsAt[s] < EntityTable.AggroWindowMs) ev.Raise(EventKind.AggroLost, e.Handle);
                ev.Raise(EventKind.TargetDied, e.Handle, mob);
                Bump(WorldComponent.Entities);
                break;
            }
            case InboundKind.SelfHp:
            {
                var old = Self.Hp;
                Self.Hp = e.A;
                var hotOn = false;
                if (Data is ClientData hcd0)
                    for (var i = 0; i < Self.AbstateCount; i++) { var (id0, until0) = Self.AbstateAt(i); if (until0 > now && hcd0.IsHotState(id0)) { hotOn = true; break; } }
                var healRise = Fight.HpChanged(Self.Hp, Self.MaxHp, now, hotOn);
                // a rise while a heal over time of ours runs: its measure (Fight.HotRate) - not a heal cast's landing
                if (!healRise && Self.Hp > old && old > 0 && !Self.Dead && Data is ClientData hcd)
                    for (var i = 0; i < Self.AbstateCount; i++)
                    {
                        var (id, until) = Self.AbstateAt(i);
                        if (until > now && hcd.IsHotState(id)) { Fight.HotGained(Self.Hp - old, now); break; }
                    }
                if (Self.Hp > Self.MaxHp && Self.MaxHp > 0) Self.MaxHp = Self.Hp;
                // an HP above 0 revives us - but not while the death menu is up with no respawn since it opened: an HP update
                // in flight at the death landed 44 ms after it, L1Mage read itself alive, never asked to revive and spent the
                // whole 180 s menu pitching a tent the game refused as 'not in this mode' (RouVal02 09:29:48-09:32:56). A real
                // revive comes as the revive answer or a map login, both of which stamp SpawnedAt.
                if (Self.Dead && Self.Hp > 0 && !(Npc.DeadMenu is { } dm && Self.SpawnedAt < dm.At)) { Self.Dead = false; ev.Raise(EventKind.Revived); }
                if (old != Self.Hp) { Bump(WorldComponent.Self); ev.Raise(EventKind.HpChanged, (long)Self.Hp, (long)Self.MaxHp); }
                break;
            }
            case InboundKind.ItemUseResult:
                // an item taken (a potion's heal is not a heal over time's: Fight.HotGained)
                if (e.A == 0x0700) Fight.LastItemAt = now;
                // the summon refused while 'still in a fight': hold the next ask, doubling (Self.MountHoldUntil)
                if (e.A == 0x10C3)
                {
                    var hold = Math.Min(SelfState.MountHoldMaxMs, SelfState.MountHoldMinMs << Math.Min(4, Self.MountRefusals));
                    Self.MountRefusals++;
                    Self.MountHoldUntil = now + hold;
                }
                break;
            case InboundKind.SelfSp:
                if (Self.Sp != e.A) { Self.Sp = e.A; Bump(WorldComponent.Self); ev.Raise(EventKind.SpChanged, e.A, (long)Self.MaxSp); }
                break;
            case InboundKind.SelfMaxHpSp:
                if (e.A >= 0) Self.MaxHp = e.A;
                if (e.B >= 0) Self.MaxSp = e.B;
                Bump(WorldComponent.Self);
                break;
            case InboundKind.SelfBase:
            {
                // a loss frame the game's own exp contradicts was no death's cost: L1Cleric's gate into EldGbl02 drew a dead
                // menu and a 35468-exp loss (96 % of level 28) before the zone's login, whose char data still held the exp;
                // recorded, every level-28 death was priced at nearly the whole level and every quest scored below a grind
                // at -0.93 exp/s (16:41-16:59)
                var pl = Self.PendingLoss;
                if (pl.At >= 0 && now - pl.At <= SelfState.LossCheckMs && (int)e.A == pl.Level && e.B > pl.Before - pl.Amount / 2)
                {
                    Economy.UndoLoss(pl.Level, pl.Amount, pl.Span);
                    Self.LossUndone = (pl.Amount, pl.Level, pl.Before);
                }
                Self.PendingLoss = (-1, 0, 0, 0, 0);
            }
                Self.Level = (int)e.A; Self.Exp = e.B; Self.Money = e.C; Self.MoneyKnown = true;
                Self.HpStones = (int)e.X; Self.SpStones = (int)e.Y; Bag.Stones = (Self.HpStones, Self.SpStones);
                if (!string.IsNullOrEmpty(e.Text)) SetMap(Data?.Map(e.Text!)?.Id ?? -1, e.Text!);
                Bump(WorldComponent.Self);
                break;
            case InboundKind.MapLoginAck:
                Self.Handle = e.Handle;
                Self.ServerPos = (e.X, e.Y); Self.Pos = (e.X, e.Y);
                if (e.A > 0) Self.MaxHp = e.A;
                if (e.B > 0) Self.MaxSp = e.B;
                // entering the world alive after a death is a revive: one that takes us to a town on another zone server
                // comes as a map link and this entry, never as REVIVE - the 'dead' state waited for it 7 min while the
                // upkeep trip stood still (L1Sentinel, Eld 00:45:09-00:52)
                var revived = Self.Dead;
                Self.InWorld = true; Self.SpawnedAt = now; Self.BattleMode = false; Self.Dead = false;
                // a fresh entry into the world: the rooms a scenario asked in the session before are not asked now - a relog that
                // put L1Joker outside its job change kept 'Zone_Mob02' asked, and its instance layer held a room on RouVal01
                Scenario.Clear();
                Bump(WorldComponent.Self);
                ev.Raise(EventKind.MapChanged, Map.MapId, -1);
                if (revived) ev.Raise(EventKind.Revived, Map.MapId);
                break;
            case InboundKind.SelfExpBand:
                Self.PrevExp = e.A; Self.NextExp = e.B;
                break;
            case InboundKind.SelfLevel:
                Self.Level = (int)e.A;
                if (e.C > 0) { Self.PrevExp = e.B; Self.NextExp = e.C; }
                Bump(WorldComponent.Self);
                ev.Raise(EventKind.LevelUp, e.A);
                break;
            case InboundKind.ExpLost:
                Self.LastExpLost = e.A;
                Self.PendingLoss = (now, Self.Exp, e.A, Self.Level, Self.NextExp - Self.PrevExp);
                Self.Exp = Math.Max(Self.PrevExp, Self.Exp - e.A);   // the game never takes us below the level's start
                Economy.LostExp(e.A);
                Economy.LostAt(Self.Level, e.A, Self.NextExp - Self.PrevExp);
                Bump(WorldComponent.Self);
                break;
            case InboundKind.SelfExp:
                Self.Exp += e.A;
                if (e.A > 0)
                {
                    Self.ExpGained += e.A; Economy.Exp(e.A, now);
                    // EXPGAIN names the mob that paid it; exp with no mob in view came from a quest
                    var xs = e.Handle >= 0 ? Entities.SlotOf(e.Handle) : -1;
                    if (xs >= 0 && Entities.Mob[xs] >= 0) Economy.KillExp(Entities.Mob[xs], e.A, now, Self.Level); else Economy.OtherExp(e.A, now);
                }
                Bump(WorldComponent.Self);
                break;
            case InboundKind.SelfMoney:
            {
                var d = e.A - Self.Money;
                if (Self.MoneyKnown && Self.InWorld)
                {
                    Economy.Money(d, now); Economy.MoneyAfterStones(d, now);
                    Ledger.Changed(now, SystemClock.UnixMs(now), d, e.A, Self.Level, Map.MapId);
                }
                Self.Money = e.A; Self.MoneyKnown = true;
                Bump(WorldComponent.Self);
                ev.Raise(EventKind.MoneyChanged, e.A, d);
                break;
            }
            case InboundKind.SelfSpeed:
                // the self speed packet's values ARE units per second, as every mover's on the wire: mobs cover their run
                // packets' speed to within 1 % (Orc, Pixy, Greenky at 127, OrcHunter at 100: measured / wire 0.99-1.01 over
                // hundreds of runs) and players' straight stretches reach it too (on foot at 127: 0.997, 1.003; mounted at
                // 355: 0.996, 0.999 - lower ratios are their stops and turns). Read as 127 raw = 120 u/s, every mob at 127
                // was 'faster' than us on foot when it only keeps pace (L1Archer's kite read 4 of 7 Stonies 'faster',
                // EldPriDn01 2026-12-04 15:50:11), and every ride ran 6 % slower than we moved. A mount's 355 is the 280 % of
                // its description ('200+80') on the 127 base on foot
                if (e.B > 0) Self.RunSpeed = e.B;
                if (e.A > 0) Self.WalkSpeed = e.A;
                if (e.B > 0 && !Self.Mounted) Self.FootRunSpeed = Self.RunSpeed;
                break;
            case InboundKind.SelfAbstate:
                // ours (no handle on the wire, or our own) or an entity in view (allies and enemies alike)
                if (e.Handle < 0 || e.Handle == me || me < 0)
                {
                    Self.SetAbstate((int)e.A, e.B == 1, e.C > 0 ? now + e.C : long.MaxValue, now);
                    if (e.B == 1 && e.C > 0 && Self.ReviveGuardState < 0 && Self.RevivedAt >= 0 && now - Self.RevivedAt <= ReviveGuardWindowMs)
                        Self.ReviveGuardState = (int)e.A;
                    if (e.B == 1 && e.C > 0 && Data is ClientData hcd && hcd.IsHotState((int)e.A)) Fight.HotStarted(e.C);
                    // (a no-act abstate - stun, fear - is charged to the type that brought it by the StunLearner)
                }
                else if (Entities.SlotOf(e.Handle) is var es and >= 0 && !Entities.Dead[es]) { Entities.SetAbstate(es, (int)e.A, e.B == 1, e.C > 0 ? now + e.C : long.MaxValue); Bump(WorldComponent.Entities); }
                break;
            case InboundKind.Damage:
            case InboundKind.SkillDamage:
            {
                if (e.Handle == me && me >= 0)
                {
                    if (e.Kind == InboundKind.SkillDamage) Fight.SkillHit((int)e.C, e.A);
                    else Fight.SwingHit(e.Handle2, e.A, now);
                }
                // a tick of damage over time on a mob we fight: one of our skills' states (CombatStats.DotTickOnTarget)
                if (e.Kind == InboundKind.Damage && e.Handle < 0 && e.C > 0 && e.Handle2 != me && e.A > 0)
                {
                    var ts = Entities.SlotOf(e.Handle2);
                    if (ts >= 0 && Entities.DamageByUs[ts] > 0) Fight.DotTickOnTarget((int)e.C, e.A);
                }
                if (e.Handle2 == me)
                {
                    Self.LastHitAt = now;
                    var dmg = e.A >= 0 ? e.A : Math.Max(0, (long)Self.Hp - e.B);
                    // a tick of damage over time (DOTDAMAGE: no attacker, its abstate)
                    if (e.Kind == InboundKind.Damage && e.Handle < 0 && e.C > 0) Self.DotTick((int)e.C, dmg, now);
                    else Self.LastStruckAt = now;
                    if (e.B >= 0) { Self.Hp = e.B; ev.Raise(EventKind.HpChanged, e.B, (long)Self.MaxHp); }
                    var s = Entities.SlotOf(e.Handle);
                    // a swing begun before our last spawn (a revive, a map entry) was aimed at where we were then: the game
                    // revives us at once, and hits already in flight land after the revive moved us - NextM took 14 such
                    // hits in a day, some 0.1-0.9 s after REVIVESAME, and a mob's reach was learned as the distance from the
                    // revive point to the death spot (ArchMageBook 6284 u, two mobs 13k; operator's call). Its damage is
                    // real; where it came from, and that the mob is on us, are not.
                    var started = s < 0 ? -1 : e.Kind == InboundKind.Damage ? Entities.SwingStartAt[s] : Entities.SkillStartAt[s];
                    var stale = s >= 0 && Self.SpawnedAt >= 0 && started >= 0 && started < Self.SpawnedAt;
                    if (s >= 0 && stale)
                    {
                        if (Knowledge is { } ks && Entities.Mob[s] >= 0) ks.SampleHitOn(Entities.Mob[s], Self.Name, dmg);
                    }
                    else if (s >= 0)
                    {
                        var prevHit = Entities.HitUsAt[s];
                        var first = prevHit < 0 || now - prevHit > 15000;
                        Entities.HitUsAt[s] = now; Entities.TargetH[s] = me; Entities.TargetAt[s] = now;
                        var (mx, my) = Entities.Pos(s, now);
                        var d = Math.Sqrt((mx - Self.Pos.X) * (mx - Self.Pos.X) + (my - Self.Pos.Y) * (my - Self.Pos.Y));
                        Entities.HitDist[s] = d;
                        // the time between its hits on us of ANY kind, a swing or a spell: the fight math pairs it with the
                        // mean of all its hits (HitOn samples both). Sampled from swing to swing alone, a caster's spells
                        // (its hits nearly all) were counted at its swing rate: MasicStaff read 268 a hit every 2.49 s (89
                        // swing pairs against 1,403 spell readings) - 84 dps on L1Joker, which fled it at 100 % HP while
                        // its won fights with one lost ~16 dps (EldCem01 13:00:48)
                        if (prevHit > 0 && Knowledge is { } k && Entities.Mob[s] >= 0)
                        {
                            var iv = now - prevHit;
                            if (iv is > 300 and < 6000) k.Sample(Entities.Mob[s], MobFact.AttackInterval, iv);
                        }
                        if (e.Kind == InboundKind.Damage) Entities.LastSwingAt[s] = now;
                        // (its damage to us, for the incoming pace: IncomingLearner)
                        Entities.DmgToUs[s] += dmg; Entities.HitsOnUs[s]++;
                        if (Entities.FirstHitUsAt[s] < 0) Entities.FirstHitUsAt[s] = now;
                        if (Knowledge is { } kk && Entities.Mob[s] >= 0)
                        {
                            kk.SampleHitOn(Entities.Mob[s], Self.Name, dmg);
                            if (e.Kind == InboundKind.Damage) kk.ObserveAtLeast(Entities.Mob[s], MobFact.Reach, Math.Max(0, d - GameRules.PlayerBody));
                            // a skill it began at us after our spawn: how far its spells reach
                            else if (Entities.SkillStartAt[s] >= 0) kk.ObserveAtLeast(Entities.Mob[s], MobFact.SpellReach, Math.Max(0, d - GameRules.PlayerBody));
                        }
                        if (first && Entities.ChaseFromX[s] < 0) { Entities.ChaseFromX[s] = mx; Entities.ChaseFromY[s] = my; }
                        if (first) ev.Raise(EventKind.AggroGained, e.Handle);
                    }
                    ev.Raise(EventKind.Damaged, e.Handle, dmg);
                }
                else
                {
                    var s = Entities.SlotOf(e.Handle2);
                    if (s >= 0)
                    {
                        if (e.B >= 0) Entities.HpV[s] = e.B;
                        Entities.DamagedAt[s] = now;
                        var (px, py) = Entities.Pos(s, now);
                        Entities.HitPosX[s] = px; Entities.HitPosY[s] = py;
                        Entities.AnchorX[s] = px; Entities.AnchorY[s] = py;   // (its chase range counts from here now)
                        if (e.Handle == me && e.A > 0)
                        {
                            if (Entities.DamageByUs[s] == 0) { Entities.FirstHitByUsAt[s] = now; Economy.FightStart(Entities.Mob[s], now); }
                            Entities.DamageByUs[s] += e.A; Entities.LastHitByUsAt[s] = now; Self.LastHitOutAt = now; ev.Raise(EventKind.Hit, e.Handle2, e.A);
                        }
                    }
                }
                break;
            }
            case InboundKind.Souls:
                Self.SoulTarget = e.Handle; Self.Souls = (int)e.A;
                break;
            case InboundKind.SkillUsed:
            {
                // our skill went off: its cooldown runs from here, as the client's does (it records the use on the blast, not
                // on the cast's start) - started at the cast's start, Multi-Shot (a 1.45 s cast) was asked again its cast
                // time early and refused 'still cooling' about 5 times an hour (L1Archer, 18:32-19:00)
                if (e.Handle >= 0 && Self.Handle >= 0 && e.Handle != Self.Handle) break;
                var sk = Data?.Skill((int)e.A);
                if (sk is null || !Skills.Has((int)e.A)) break;
                var cd = sk.CooldownMs(Skills.Empower((int)e.A).Cd);
                Skills.Started((int)e.A, now, cd, sk.DelayGroup, sk is { DelayGroupMs: > 0 } ? cd : 0);
                break;
            }
            case InboundKind.SkillCastStart:
            {
                var sk = Data?.Skill((int)e.A);
                // the cooldown less what our cool-time empower points take off it, and the group's the same when it has one
                // (the client: Skill::RecordSkillUse gives the group's other skills the use's own reduced time). Devastate
                // at 5 points was cast every 20 s on its 14 s cooldown (NextA 15:47-15:48)
                var cd = sk is null ? 0 : sk.CooldownMs(Skills.Empower((int)e.A).Cd);
                Skills.Started((int)e.A, now, cd, sk?.DelayGroup ?? 0, sk is { DelayGroupMs: > 0 } ? cd : 0);
                Fight.CastStarted((int)e.A, (int)e.B, now);
                // the states it lands on its target: their damage over time is credited per cast (CombatStats.DotOf)
                if (sk is not null && Data is ClientData cdx)
                {
                    Fight.CastLandsState(StateIx(cdx, sk.StaNameA)); Fight.CastLandsState(StateIx(cdx, sk.StaNameB));
                    Fight.CastLandsState(StateIx(cdx, sk.StaNameC)); Fight.CastLandsState(StateIx(cdx, sk.StaNameD));
                }
                // aimed at us (a heal, a buff): its heal is learned by the HP it brings (Fight.Heal)
                if (e.Handle2 == Self.Handle && Self.Handle >= 0) Fight.SelfCastStarted((int)e.A, sk?.CastTimeMs ?? 0, Self.Hp, now);
                Bump(WorldComponent.Skills);
                break;
            }
            case InboundKind.CastFail:
                // 0x0FC0: the server has us out of battle mode (we only thought we were in it): the next cast re-enters
                // it (CHANGEMODE). NextM cast into 0x0FC0 every 10 s for 15 minutes (live 22:58-23:12) before this.
                if (e.A == 0x0FC0) Self.BattleMode = false;
                ev.Raise(EventKind.CastResult, -1, e.A);
                break;
            case InboundKind.EntityMode when e.Handle == me && me >= 0:
                // SOMEONECHANGEMODE for us: mode 2 battle, 1 normal (the server leaves battle mode on its own)
                Self.BattleMode = e.A == 2;
                Bump(WorldComponent.Self);
                break;
            case InboundKind.SwingStart:
                if (e.Handle2 == me)
                {
                    var s = Entities.SlotOf(e.Handle);
                    if (s >= 0) { Entities.TargetH[s] = me; Entities.TargetAt[s] = now; Entities.SwingStartAt[s] = now; }
                    if (e.A > 0) Self.SwingDueAt = Math.Max(Self.SwingDueAt, now + e.A);
                }
                else Engage(e.Handle, e.Handle2, me, now);
                break;
            case InboundKind.OtherSkillStart:
                // a mob casting at us has us as its target, from wherever it stands
                if (e.Handle2 == me && me >= 0)
                {
                    var s = Entities.SlotOf(e.Handle);
                    if (s >= 0) { Entities.TargetH[s] = me; Entities.TargetAt[s] = now; Entities.SkillStartAt[s] = now; }
                }
                else Engage(e.Handle, e.Handle2, me, now);
                break;
            case InboundKind.MoveFail:
                Self.ServerPos = (e.X, e.Y);
                break;
            case InboundKind.ItemCell:
            {
                if (e.B < 0) { Bag.ClearBox((int)e.A); Bump(WorldComponent.Bag); break; }
                var (oldItem, oldLot) = Bag.Set((int)e.A, (int)e.B, (int)e.C, (int)e.X);
                Bump(WorldComponent.Bag);
                if (e.A == 9 && Self.InWorld)
                {
                    if (e.C >= 0 && (e.C != oldItem || e.X > oldLot))
                    {
                        ev.Raise(EventKind.ItemGained, e.C, e.C == oldItem ? e.X - oldLot : e.X);
                        Ledger.Cause(now, MoneyCause.Buy, (int)e.C, (int)(e.C == oldItem ? e.X - oldLot : e.X), -1);
                    }
                    if (oldItem >= 0 && (e.C != oldItem || e.X < oldLot))
                    {
                        ev.Raise(EventKind.ItemLost, oldItem, e.C == oldItem ? oldLot - e.X : oldLot);
                        Ledger.Cause(now, MoneyCause.Sell, oldItem, (int)(e.C == oldItem ? oldLot - e.X : oldLot), +1);
                    }
                    if (Bag.Free == 0) ev.Raise(EventKind.BagFull);
                }
                break;
            }
            case InboundKind.PickAck:
                Ledger.Cause(now, MoneyCause.Loot, (int)e.A, 1, +1);
                if (e.C == 0x0346) ev.Raise(EventKind.BagFull);
                break;
            case InboundKind.StoneReserve:
                if (e.C == 1)
                {
                    Economy.StonesBought(now);
                    var had = e.A == 0 ? Self.HpStones : Self.SpStones;
                    Ledger.Cause(now, e.A == 0 ? MoneyCause.StoneHp : MoneyCause.StoneSp, -1, (int)Math.Max(0, e.B - had), -1);
                }
                if (e.A == 0) Self.HpStones = (int)e.B; else Self.SpStones = (int)e.B;
                Bag.Stones = (Self.HpStones, Self.SpStones);
                Bump(WorldComponent.Self);
                break;
            case InboundKind.ChargedBuff:
                if (e.A < 0) { ChargedBuffs.Clear(); }
                else ChargedBuffs[e.A] = (int)e.B;
                {
                    var pages = 0;
                    foreach (var id in ChargedBuffs.Values)
                        if (Data?.ChargedEffect(id) is { Effect: IClientData.ChargedEffectInventory } ce) pages += ce.Value;
                    Bag.ChargedPages = pages;
                }
                Bump(WorldComponent.Bag);
                break;
            case InboundKind.StoneUse:
                if (e.A is 0 or 1)
                {
                    // the stone's cooldown for the view runs from the last use (GameRules.SoulStoneCooldownMs)
                    var k = (int)e.A;
                    StoneUsedAt[k] = now;
                    Bump(WorldComponent.Self);
                }
                if (e.A is 0 or 1 && Self.InCombat(now)) Economy.StoneUsed();
                if (e.A == 0) Fight.StoneAccepted(Self.Hp, now);
                if (e.A == 0 && Self.HpStones > 0) Self.HpStones--;
                else if (e.A == 1 && Self.SpStones > 0) Self.SpStones--;
                Bag.Stones = (Self.HpStones, Self.SpStones);
                break;
            case InboundKind.SkillLearned:
                Skills.Learn((int)e.A, now + e.B);
                Bump(WorldComponent.Skills);
                break;
            case InboundKind.SkillEmpower:
                Skills.SetEmpower((int)e.A, (int)e.B);
                break;
            case InboundKind.EmpowerPoints:
                Skills.FreeEmpower = (int)e.A;
                Bump(WorldComponent.Skills);
                break;
            case InboundKind.EmpowerAck:
                // done (GameRules.EmpowAllocOk): the plus we asked for is ours now
                if (Skills.PendingEmpower.Remove((int)e.A, out var plus) && e.B == GameRules.EmpowAllocOk)
                {
                    Skills.AddEmpower((int)e.A, plus & 0xF, (plus >> 4) & 0xF, (plus >> 8) & 0xF, (plus >> 12) & 0xF);
                    // ... and the free points go down by what was placed: the server re-sends the count only now and then,
                    // and the bots asked on with points they no longer had (answered 0x0883, 14:54)
                    if (Skills.FreeEmpower > 0)
                        Skills.FreeEmpower = Math.Max(0, Skills.FreeEmpower - ((plus & 0xF) + ((plus >> 4) & 0xF) + ((plus >> 8) & 0xF) + ((plus >> 12) & 0xF)));
                    Bump(WorldComponent.Skills);
                }
                break;
            case InboundKind.QuestProgress:
            {
                var was = Quests.IsActive((int)e.A);
                Quests.Set((int)e.A, (int)e.B, e.C);
                Bump(WorldComponent.Quests);
                if (!was && Self.InWorld) ev.Raise(EventKind.QuestAccepted, e.A);
                break;
            }
            case InboundKind.QuestState:
                Quests.Done((int)e.A, now);
                Ledger.Cause(now, MoneyCause.Quest, (int)e.A, 1, +1);
                Bump(WorldComponent.Quests);
                if (Self.InWorld) ev.Raise(EventKind.QuestDone, e.A);
                break;
            case InboundKind.QuestAvailable:
                Quests.AddAvailable((int)e.A);
                Bump(WorldComponent.Quests);
                break;
            case InboundKind.QuestMobKill:
            {
                // NC_QUEST_NOTIFY_MOB_KILL_CMD carries {nMobID, nQuestID} pairs: the KILLED MOB, not an objective
                // index. It was passed on as the index, failed the 0..4 guard, and no credited kill was ever counted - NextA
                // killed 27 credited Bats for quest 83 in an hour and its log still read 0/8, so the quest was hunted and given
                // up as 'no progress' over and over (10:23-11:29). The kill counts on the kill objective for that mob (the
                // server's counters run over the kill objectives in order, QuestDef.CounterOf).
                var qd = Data?.Quest((int)e.A);
                var counter = -1;
                if (qd is not null)
                    for (var i = 0; i < qd.Objectives.Count && counter < 0; i++)
                        if (qd.Objectives[i].Kind == QuestObjectiveKind.Kill && qd.Objectives[i].MobId == e.B) counter = qd.CounterOf(i);
                if (counter >= 1) Quests.Kill((int)e.A, counter - 1);
                Bump(WorldComponent.Quests);
                ev.Raise(EventKind.QuestProgress, e.A, e.B);
                break;
            }
            case InboundKind.QuestDialog:
                Npc.Script = ((int)e.A, (int)e.B, e.C, e.Handle2, now);
                // the quest script's ACCEPT is the only notice of a new quest (no quest list follows it on the wire)
                if (e.B is 6) { if (!Quests.IsActive((int)e.A)) Quests.Set((int)e.A, 0, 0); Bump(WorldComponent.Quests); ev.Raise(EventKind.QuestAccepted, e.A); }
                if (e.B is 10) { Quests.Done((int)e.A, now); Bump(WorldComponent.Quests); ev.Raise(EventKind.QuestDone, e.A); }
                break;
            case InboundKind.NpcMenu:
                Npc.NpcMenu = ((int)e.A, now);
                break;
            case InboundKind.ServerMenu:
                Npc.Menu = (e.Text ?? "", e.Handle, e.Options ?? [], now);
                break;
            case InboundKind.ShopList:
                Npc.ShopNpc = e.Handle; Npc.ShopKind = (int)e.A; Npc.ShopAt = now; Npc.ShopItems.Clear();
                break;
            case InboundKind.ShopItem:
                Npc.ShopItems.Add(((int)e.A, (int)e.B));
                break;
            case InboundKind.Chat:
                Npc.LastChat = (e.Handle, e.Text ?? "");
                ev.Raise(EventKind.Chat, e.Handle);
                break;
            case InboundKind.Whisper:
            {
                var t = e.Text ?? ""; var nl = t.IndexOf('\n');
                Npc.LastWhisper = nl < 0 ? ("", t) : (t[..nl], t[(nl + 1)..]);
                ev.Raise(EventKind.Whisper);
                break;
            }
            case InboundKind.MapLink:
            {
                var prev = Map.MapId;
                for (var i = 0; i < Entities.Count; i++) Abandoned(Entities.LiveSlot(i));
                Entities.Clear(); Grid.Clear(); _hadUsN = 0;
                Bag.StorageOpenAt = -1;
                Scenario.Clear();
                var name = Data?.Map((int)e.A)?.MapName ?? "";
                SetMap((int)e.A, name);
                Self.ServerPos = (e.X, e.Y); Self.Pos = (e.X, e.Y);
                Self.SpawnedAt = now; Self.BattleMode = false;
                Bump(WorldComponent.Entities);
                ev.Raise(EventKind.MapChanged, e.A, prev);
                break;
            }
            case InboundKind.Revive:
            {
                Self.Dead = false;
                if (e.B == 0 && e.A != Map.MapId)
                {
                    for (var i = 0; i < Entities.Count; i++) Abandoned(Entities.LiveSlot(i));
                    Entities.Clear(); Grid.Clear(); _hadUsN = 0; SetMap((int)e.A, Data?.Map((int)e.A)?.MapName ?? "");
                }
                Self.ServerPos = (e.X, e.Y); Self.Pos = (e.X, e.Y); Self.SpawnedAt = now;
                Self.RevivedAt = now; Self.ReviveGuardState = -1;
                // again at the revive: hits and chases that landed between the death menu and here re-marked their mobs as
                // on us (judged against the old spawn), and the fight picked the Zombie that killed us and walked 7.9k u back
                // into the pack from the revive point (NextA, EldCem01 10:13:37). We now stand elsewhere: a mob that still
                // wants us hits or targets us again and is counted afresh.
                for (var i = 0; i < Entities.Count; i++)
                {
                    var sl = Entities.LiveSlot(i);
                    if (Entities.HitUsAt[sl] >= 0 || Entities.TargetH[sl] == Self.Handle) Entities.HadUs[sl] = true;
                    Entities.HitUsAt[sl] = -1;
                    if (Entities.TargetH[sl] == Self.Handle) Entities.TargetH[sl] = -1;
                }
                Bump(WorldComponent.Entities);
                ev.Raise(EventKind.Revived, e.A);
                break;
            }
            case InboundKind.DeadMenu:
                Self.Dead = true; Self.Deaths++; Self.Hp = 0;
                Economy.Death(now);
                Economy.DeathBegins();
                {   // the death counts against every mob type that hit us in the fight (within the combat window), once each - not
                    // only the last hitter: a boss fought with its adds died to an add's last swing and the boss type never
                    // learned it kills us alone (operator: the bot figures party content out itself)
                    // ... and each type's share of it for the work's price (MobCost.DeathShare): its mobs among all that hit us
                    Span<int> seen = stackalloc int[16]; Span<int> nOf = stackalloc int[16]; var ns = 0; var all = 0;
                    for (var i = 0; i < Entities.Count; i++)
                    {
                        var sl = Entities.LiveSlot(i); var at = Entities.HitUsAt[sl];
                        if (at < 0 || now - at >= CombatWindowMs) continue;
                        var mob = Entities.Mob[sl]; if (mob < 0) continue;
                        all++;
                        var k = 0; while (k < ns && seen[k] != mob) k++;
                        if (k < ns) { nOf[k]++; continue; }
                        if (ns == seen.Length) continue;
                        seen[ns] = mob; nOf[ns] = 1; ns++;
                    }
                    for (var k = 0; k < ns; k++) Economy.DiedTo(seen[k], Self.Level, now, (double)nOf[k] / Math.Max(1, all));
                }
                // dead, nothing is fighting us any more: forget who hit us and whose target we were (the "aggro on us" count
                // kept every attacker after the death, operator 2026-11-27); a mob that still wants us after the revive hits
                // or targets us again and is counted afresh
                for (var i = 0; i < Entities.Count; i++)
                {
                    var sl = Entities.LiveSlot(i);
                    if (Entities.HitUsAt[sl] >= 0 || Entities.TargetH[sl] == Self.Handle) Entities.HadUs[sl] = true;
                    Entities.HitUsAt[sl] = -1;
                    if (Entities.TargetH[sl] == Self.Handle) Entities.TargetH[sl] = -1;
                }
                Bump(WorldComponent.Entities);
                Npc.DeadMenu = (e.A, now);
                Bump(WorldComponent.Self);
                ev.Raise(EventKind.Died, e.A);
                break;
            case InboundKind.Mount:
                if (Self.Mounted && e.A != 1) Self.DismountedAt = now;
                // a ride takes us out of battle mode (observed: 73 of 77 casts refused 0x0FC0 'not in battle mode' across four
                // bots, 02:00-03:07 on 2026-12-03, came after a ride on / off since our last CHANGEMODE; the first cast after
                // a dismount was refused and cost the retry ~0.7 s - L1Mage, a Wd_Prock left at 82 HP when it died, 02:49:26)
                Self.BattleMode = false;
                Self.Mounted = e.A == 1;
                if (Self.Mounted) { Self.MountRefusals = 0; Self.MountHoldUntil = -1; }
                Self.MountHandle = e.A == 1 ? e.Handle : -1;
                Bump(WorldComponent.Self);
                break;
            case InboundKind.MountSpeed when Self.Mounted && e.Handle == Self.MountHandle:
                // riding, our speed is the mount's (the self speed packet sends the foot speed back before RIDE_OFF)
                // (units per second, as the self speed above)
                if (e.B > 0) Self.RunSpeed = e.B;
                if (e.A > 0) Self.WalkSpeed = e.A;
                Bump(WorldComponent.Self);
                break;
            case InboundKind.MountHunger:
                Self.MountHunger = (int)e.A;
                break;
            case InboundKind.SelfStat:
                if (Self.SetStat((int)e.A, e.B)) Bump(WorldComponent.Self);
                break;
            case InboundKind.StatPoints:
                Self.StatPoints = (int)e.A;
                break;
            case InboundKind.PartyProposal:
                Party.Invite = (e.Text ?? "", now);
                ev.Raise(EventKind.PartyInvite, 0);
                break;
            case InboundKind.FriendProposal when e.Text is { } ft && ft.IndexOf('\t') is var tab and >= 0:
                Party.FriendRequest = (ft[..tab], ft[(tab + 1)..], now);
                break;
            // QUEST_GIVE_UP_ACK {quest, error}: 0x0B41 = given up (0x0B49 = refused: asked within GameRules.GiveUpAfterTalkMs
            // of our last quest dialogue answer)
            case InboundKind.QuestAck when e.A == 0x4408 && e.B == 0x0B41:
                Quests.Drop((int)e.C);
                Bump(WorldComponent.Quests);
                break;
            case InboundKind.StatPointSpent:
                if (Self.StatPoints > 0) Self.StatPoints--;   // the client counts the point spent (no REMAINPOINT follows)
                Bump(WorldComponent.Self);
                break;
            case InboundKind.Promoted:
                Self.ClassId = (int)e.A;
                if (Data is not null) Self.ClassFamily = Data.ClassFamily((int)e.A);
                Bump(WorldComponent.Self);
                ev.Raise(EventKind.Promoted, e.A);
                break;
            case InboundKind.Scenario:
                Scenario.Apply(e, now);
                // a scripted character (the job change's shadow copy of us) turned into a mob (5) or back (4): the same
                // entity, made fightable in place - never a copy with a made-up mob id (it has none)
                if (e.A == 11 && Entities.SlotOf(e.Handle) is var cs and >= 0)
                {
                    if (e.B == 5) Entities.Kinds[cs] |= EntityKind.Mob; else Entities.Kinds[cs] &= ~EntityKind.Mob;
                    Bump(WorldComponent.Entities);
                }
                break;
            case InboundKind.SkillExp:
                Skills.Mastery[(int)e.A] = e.B;
                break;
            case InboundKind.FieldAttribute:
                // the server's word on the map we entered: field map type 0 is the open world, any other an instance
                // (1 on entering the job change's dungeon, Z:/JCQ.pcapng). The only signal used: scenarios also run on
                // open maps, indoor maps (MapInfo InSide) are not instances, and the KingdomMap column is unconfirmed.
                Map.FieldType = (int)e.A;
                Map.IsInstance = e.A != 0;
                Bump(WorldComponent.Map);
                break;
            case InboundKind.ReviveItemAllowed:
                Map.ReviveItems = e.A != 0;
                break;
            case InboundKind.UpgradeAck:
                Bag.LastUpgradeCode = (int)e.A;
                break;
            case InboundKind.Tent:
                if (e.A == 1 && e.B == 0x0A81) Self.TentPitched = true;
                else if (e.A is 0 or 2 && e.B == 0x0A81) Self.TentPitched = false;
                // a pitched or folded tent leaves us out of battle mode with no mode broadcast: the next attack must ask
                // for it again (NextA folded at 02:48:21, its BASHSTART was ignored in silence until a CHANGEMODE 2 at 02:48:47)
                if (e.B == 0x0A81) Self.BattleMode = false;
                Bump(WorldComponent.Self);
                break;
            case InboundKind.ProduceField when e.B == 0x0B01:
                Skills.Fields.Add((int)e.A);
                break;
            case InboundKind.StorageList:
                // the first page of a window open clears the box; the other pages follow within moments
                if (Bag.StorageOpenAt < 0 || now - Bag.StorageOpenAt > 2000) Bag.ClearBox(6);
                Bag.StorageCen = e.A; Bag.StoragePages = (int)e.B; Bag.StorageOpenAt = now;
                Bump(WorldComponent.Bag);
                break;
            // MENU_OPENSTORAGE_FAIL {01 08} arrives on the 2026 wire right after a successful storage window (and once more
            // later on its own): not a refusal there, so it does not close the window here; a procedure still waiting for
            // the window fails on it
            case InboundKind.TradeEvent:
            {
                var was = Trade.Phase;
                Trade.Apply(e, now);
                if (Trade.Phase == TradePhase.Done && was != TradePhase.Done) Ledger.Cause(now, MoneyCause.Trade, -1, 1, 0);
                if (e.A == 2) ev.Raise(EventKind.TradeAsked, e.B);
                if (e.A == 9) ev.Raise(EventKind.TradeStarted, e.B);
                if (Trade.Phase != was && Trade.Phase is TradePhase.Done or TradePhase.Failed or TradePhase.Cancelled && was is TradePhase.Open or TradePhase.Proposed or TradePhase.Asked)
                    ev.Raise(EventKind.TradeEnded, Trade.Phase == TradePhase.Done ? 1 : 0);
                break;
            }
            case InboundKind.StoneShop:
                Npc.StonePrices = ((int)e.A, (int)e.B, (int)e.C, (int)e.X, now);
                break;
            case InboundKind.LinkChanged:
                LinkUp = e.A == (long)Fiesta.Bot.Net.LinkState.Ready;
                if (!LinkUp) Self.InWorld = false;
                break;
        }
    }

    private void SetMap(int id, string name)
    {
        Map.MapId = id; Map.MapName = name;
        // until the server's FIELD_ATTRIBUTE for this map arrives (right after the entry), it is the open world
        Map.IsInstance = false; Map.FieldType = -1; Map.ReviveItems = true;
        Bump(WorldComponent.Map);
    }
}
