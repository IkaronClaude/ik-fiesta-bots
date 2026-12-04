using Fiesta.Bot.Services;
namespace Fiesta.Bot.Agent;

/// <summary>The bot's economy over time, in one-minute buckets kept for an hour: exp gained, money earned and spent,
/// money spent on soul stones, deaths. Fed by WorldState as the events arrive; read by the brain (econ.*) as rates per
/// hour over the last N minutes. No allocation after construction.</summary>
public sealed class Economy
{
    private const int Minutes = 60;
    private readonly long[] _exp = new long[Minutes], _earn = new long[Minutes], _spend = new long[Minutes], _stones = new long[Minutes], _oneOff = new long[Minutes];
    private readonly int[] _deaths = new int[Minutes];
    // ms spent walking on foot per minute (what a mount would shorten)
    private readonly long[] _walkMs = new long[Minutes];
    private readonly long[] _bucketMinute = new long[Minutes];
    private long _lastDropAt = -1, _lastDrop;
    // when the ledger began (local ms; negative for a ledger restored from before this process started - so 'not begun'
    // is a flag, never a sentinel value: a restored start below 0 used to read as unset and the rates were taken over a
    // minute, 98040 exp/h right after a restart)
    private long _startedAt;
    private bool _begun;

    private int Bucket(long now)
    {
        if (!_begun) { _startedAt = now; _begun = true; }
        var m = now / 60_000; var i = (int)(((m % Minutes) + Minutes) % Minutes);
        if (_bucketMinute[i] != m) { _bucketMinute[i] = m; _exp[i] = _earn[i] = _spend[i] = _stones[i] = _oneOff[i] = _walkMs[i] = 0; _deaths[i] = 0; }
        return i;
    }

    internal void Exp(long amount, long now) { if (amount > 0) _exp[Bucket(now)] += amount; }
    internal void Money(long delta, long now)
    {
        var i = Bucket(now);
        if (delta > 0) _earn[i] += delta;
        else if (delta < 0) { _spend[i] -= delta; _lastDrop = -delta; _lastDropAt = now; _lastSpendAt = now; }
    }
    private long _lastSpendAt = -1;
    /// <summary>The money drop just recorded was a one-off purchase (gear, a mount, a book: what is bought once, not as
    /// upkeep) - kept apart so the upkeep rate is the recurring spend only (see <see cref="Spend"/>).</summary>
    internal void OneOffSpent(long amount)
    {
        if (amount <= 0 || _lastSpendAt < 0) return;
        _oneOff[Bucket(_lastSpendAt)] += amount;
    }
    /// <summary>A soul stone buy was acked: the money drop just before (or right after) it was spent on stones.</summary>
    internal void StonesBought(long now)
    {
        if (_lastDropAt >= 0 && now - _lastDropAt < 2000) { _stones[Bucket(now)] += _lastDrop; _lastDropAt = -1; }
        else _pendingStones = now;
    }
    private long _pendingStones = -1;
    internal void MoneyAfterStones(long delta, long now)
    {
        if (_pendingStones >= 0 && delta < 0 && now - _pendingStones < 2000) { _stones[Bucket(now)] += -delta; _pendingStones = -1; }
    }
    internal void Death(long now)
    {
        _deaths[Bucket(now)]++;
        if (_recoverFrom < 0) _recoverFrom = now;   // a death while still recovering from the last is part of its cost
    }

    // ---- what a death costs in time, measured: from the death to the next exp earned (a kill or a quest), the revive, a
    // second death at the revive point, the ride back and the refill included
    private long _recoverFrom = -1;
    private readonly List<long> _recoveries = new();
    /// <summary>Death costs kept (the newest; bot behaviour).</summary>
    public const int RecoveriesKept = 20;
    /// <summary>A recovery longer than this is not one death's cost (a break, a long trip; bot behaviour).</summary>
    public const long RecoveryCapMs = 30 * 60_000;
    private void Recovered(long now)
    {
        if (_recoverFrom < 0) return;
        var ms = now - _recoverFrom; _recoverFrom = -1;
        if (ms <= 0 || ms > RecoveryCapMs) return;
        _recoveries.Add(ms);
        if (_recoveries.Count > RecoveriesKept) _recoveries.RemoveAt(0);
    }
    /// <summary>The time a death costs, the median of the measured ones (s); -1 none measured yet.</summary>
    public double DeathCostS()
    {
        if (_recoveries.Count == 0) return -1;
        var a = _recoveries.ToArray(); Array.Sort(a);
        return a[a.Length / 2] / 1000.0;
    }
    /// <summary>We walked on foot for <paramref name="ms"/> (the tick's step while moving unmounted).</summary>
    internal void Walked(long ms, long now) { if (ms > 0) _walkMs[Bucket(now)] += ms; }

    /// <summary>The share of the last <paramref name="minutes"/> minutes we spent walking on foot (0..1), and the minutes
    /// measured (a share over a few minutes is noise: the caller decides how many it needs).</summary>
    public (double Share, double Minutes) WalkShare(int minutes, long now)
    {
        minutes = Math.Clamp(minutes, 1, Minutes);
        var m = now / 60_000; long walk = 0;
        for (var k = 0; k < minutes; k++)
        {
            var i = (int)((((m - k) % Minutes) + Minutes) % Minutes);
            if (_bucketMinute[i] == m - k) walk += _walkMs[i];
        }
        var span = Math.Min(minutes * 60_000.0, !_begun ? 0 : now - _startedAt);
        return span <= 0 ? (0, 0) : (Math.Min(1, walk / span), span / 60_000.0);
    }

    // ---- per mob type, learned as we play: what a kill costs (time, stones) and pays (exp); deaths by it
    /// <summary>Kills a type's recent kill time follows (bot behaviour).</summary>
    public const int RecentKills = 20;
    /// <summary>Recent kills before that time is used over the lifetime's (bot behaviour).</summary>
    public const int RecentMin = 3;
    /// <summary>What we measured against one mob type.</summary>
    public struct MobCost
    {
        /// <summary>Kills, total fight ms over them, stones used in them, exp they paid, deaths by this type.</summary>
        public int Kills; public long FightMs; public int Stones; public long Exp; public int Deaths;
        /// <summary>Fights left with the mob alive (their time is in FightMs too: the cost of a kill includes the tries).</summary>
        public int Abandons;
        /// <summary>A kill's time over the recent kills of this type (ms, an average of about the last <see cref="RecentKills"/>,
        /// the tries abandoned since the kill before counted in), and how many kills it holds; PendingMs: the abandoned tries
        /// since the last kill. FightMs / Kills is the lifetime's: L1Joker's Hobs read 17.1 s from its kills at lower levels while
        /// it killed them in ~7 s at 40, and its whole band priced as a loss (EldCem02, 2026-12-03 00:47).</summary>
        public long RecentKillMs; public int RecentN; public long PendingMs;
        /// <summary>A kill's time: the recent kills' once there are a few, else the lifetime's (-1 none).</summary>
        public readonly double KillMs => RecentN >= RecentMin ? RecentKillMs : Kills > 0 ? (double)FightMs / Kills : -1;
        /// <summary>On trips: ms we spent fighting this type, and the distance walked inside its spawn areas.</summary>
        public long TripFightMs; public long TripStretch;
        /// <summary>Deaths on trips with this type among what hit us: over <see cref="TripStretch"/> the deaths a walk through
        /// its areas costs (the route search prices a leg by it - TravelProcedure).</summary>
        public int TripDeaths;
        /// <summary>Flights off a trip with this type among what chased us: each is a fight the trip could not take, priced by
        /// what a flight costs in deaths (<see cref="TripFlightRisk"/>) - deaths alone priced L1Joker's CemDn01 corridor at 0.00
        /// per pass through 13 flights, and it died there the next time (2026-12-03 00:57).</summary>
        public int TripFlights;
        /// <summary>Times this type held us in place (a no-move state: an entangle) - the mount's outrun is void while it holds,
        /// so a ride through its areas among stronger mobs is priced near a death (TravelProcedure.TripDeathRate). Nox's
        /// StaNoxEntangle held NextA 6 s among nine lv-61-69 mobs twice, both deaths, and its type showed 0 ms disabled
        /// (the stun record counts no-act states only).</summary>
        public int Roots;
        /// <summary>Of <see cref="Roots"/>, the holds taken on a trip (a TRAVEL or a gate under way): what a ride through its
        /// areas is priced by. Counted from every hold, the Pixies L1Sentinel3 grinds on Linkfield02 (1,147 kills, 0 trip
        /// deaths) read 44 'ride deaths' from entangles in its own fights, and every route out of its grind priced 0.41-0.46
        /// deaths a pass - it rode to RouCos01 for a 95-exp event quest over its 65 exp/s grind (2026-12-04 05:36, 06:37).</summary>
        public int TripRoots;
        /// <summary>The times a hit of this type slowed us (StunLearner, the hit paired with the slow state): a kite cannot
        /// run from it (Burst.Kites).</summary>
        public int Slows;
        /// <summary>Kills and their exp at our level <see cref="ExpLevel"/> (the latest level we killed the type at): what a
        /// kill pays falls as we outlevel the type, and the all-time average kept paying for kills long worthless - NextA's
        /// 187 SilverySlime kills read 34 exp each while at level 41 its kills paid nothing for 20 min (RouTemDn01 08:17-08:37).</summary>
        public int ExpLevel; public int LvKills; public long LvExp;
        /// <summary>Deaths to this type at <see cref="ExpLevel"/>: with no kill there, the type beats us at this level
        /// (Burst.OneOnOne); a level-up asks again.</summary>
        public int LvDeaths;
        /// <summary>The deaths as the WORK prices them (value.kill's death risk per fight with the type): each death split
        /// over the mobs that hit us - a type's share is its mobs among them - and a death on the way to a work taken back
        /// (it counts to the route: <see cref="Economy.DeathNotAtWork"/>). Counted whole for every type on us, L1Joker's
        /// flights through the EldPri01 gate with KingCall1stBrother and five more on it priced KingCall (3 deaths in 12
        /// fights at lv 52), LightingViVi and Harkan - its whole level band - as a loss (2026-12-04 00:53-02:18). The whole
        /// counts above stay the type's strength record (Burst.OneOnOne).</summary>
        public double DeathShare, LvDeathShare;
        /// <summary>Ms we spent disabled (a no-act abstate: fear, stun - no moving, attacking or casting) while this type was
        /// on us. Over its fight time it is the share of a fight we lose doing nothing (operator 2026-12-01: fear and stun
        /// make a boss MUCH stronger; Robo's StaKQ_BossRoboFear held NextA before it died, EldCem02 09:16).</summary>
        public long DisabledMs;
        /// <summary>Ms of that spent under a fear (walked about at random, often into other mobs): a type with any fears us,
        /// and is fought from a corner far from other mobs (operator 2026-12-01).</summary>
        public long FearMs;
        /// <summary>The longest single disable (stun, fear) this type put on us (ms): the window a fight with it must survive
        /// with no heal, stone or potion (Burst.Decide).</summary>
        public long MaxDisableMs;
        /// <summary>When a death was last counted against this type (unix ms - it outlives the process; 0 never): its deaths fade from then
        /// (EconModule.DeathFade) - counted whole for the rest of the level, L1Mage's goblin deaths priced its whole level band
        /// as a loss and it ground lv-35 mobs at 17 exp a kill for an hour and a half without dying (EldCem01 13:45-15:17).</summary>
        public long LastDeathAt;
        /// <summary>The share of a fight with this type we spend disabled (0..0.95).</summary>
        public readonly double DisabledShare => DisabledMs <= 0 ? 0 : Math.Min(0.95, (double)DisabledMs / Math.Max(DisabledMs, FightMs + TripFightMs));
        /// <summary>Exp per kill at <paramref name="level"/>: measured there, else at the latest level measured (what the
        /// type paid most recently), else the all-time average; -1 no kill.</summary>
        public readonly double ExpPerKillAt(int level) =>
            LvKills > 0 && ExpLevel > 0 && ExpLevel <= level ? (double)LvExp / LvKills : Kills > 0 ? (double)Exp / Kills : -1;
        internal void AtLevel(int level) { if (level > 0 && ExpLevel != level) { ExpLevel = level; LvKills = 0; LvExp = 0; LvDeaths = 0; LvDeathShare = 0; } }
    }
    /// <summary>A trip walked <paramref name="units"/> inside a spawn area of this type.</summary>
    internal void TripWalked(int mobId, double units) { if (mobId < 0 || units <= 0) return; var c = _mobs.GetValueOrDefault(mobId); c.TripStretch += (long)units; _mobs[mobId] = c; }
    /// <summary>A trip lost <paramref name="ms"/> to a fight with this type.</summary>
    internal void TripFought(int mobId, long ms) { if (mobId < 0 || ms <= 0) return; var c = _mobs.GetValueOrDefault(mobId); c.TripFightMs += ms; _mobs[mobId] = c; }
    /// <summary>We died on a trip with this type among what hit us.</summary>
    internal void TripDied(int mobId) { if (mobId < 0) return; var c = _mobs.GetValueOrDefault(mobId); c.TripDeaths++; _mobs[mobId] = c; }
    /// <summary>Time a trip lost to a type outside the trip's own clock (the wait before going back to a map we fled through
    /// its gate with it after us): priced like a trip's fight time (TravelProcedure.TripFightCost).</summary>
    public void TripLostToWait(int mobId, long ms) => TripFought(mobId, ms);
    internal void TripFled(int mobId) { if (mobId < 0) return; var c = _mobs.GetValueOrDefault(mobId); c.TripFlights++; _mobs[mobId] = c; }
    /// <summary>Prior of the trip flight risk: one death in this many flights (bot behaviour), worth that many flights.</summary>
    public const int FlightRiskPrior = 10;
    /// <summary>Deaths a flight off a trip costs, on our record: our trip deaths over our trip flights, with a prior of one in
    /// <see cref="FlightRiskPrior"/> (each type's flights count once per type that chased: a flight from three types adds
    /// three, the deaths too).</summary>
    public double TripFlightRisk()
    {
        long d = 0, f = 0;
        foreach (var c in _mobs.Values) { d += c.TripDeaths; f += c.TripFlights; }
        return Math.Min(0.5, (d + 1.0) / (f + FlightRiskPrior));
    }
    private readonly Dictionary<int, MobCost> _mobs = new();
    private int _fightMob = -1; private long _fightStart = -1;
    private long _questExp;
    private long _expLostSum; private int _expLostN;
    /// <summary>Exp lost to deaths as the game reported it (BAT_EXPLOST): the total and the number of losses.</summary>
    public (long Sum, int Count) ExpLost => (_expLostSum, _expLostN);
    internal void LostExp(long amount) { _expLostSum += amount; _expLostN++; }

    // the exp a death costs, measured per level from the game's loss frames (BAT_EXPLOST). Every death costs exp (1 % of
    // the level, unless a Blessing of Teva item is active - operator); a death is never learned to be free. (A no-loss
    // learner used to live here: the loss frame comes BEFORE the dead menu, its flag was reset by the menu, and deaths that
    // cost 312 exp were "learned" to cost none, up to level 27 - NextA 18:07.)
    private int _lossMin = -1;
    private readonly Dictionary<int, (long Sum, long Span, int N)> _lossByLevel = new();
    /// <summary>The lowest level a death was measured to cost exp at (-1 none).</summary>
    public int LossMinLevel => _lossMin;
    /// <summary>The loss frame of a death at a level, with the level's span (for the fraction).</summary>
    internal void LostAt(int level, long amount, long span)
    {
        var c = _lossByLevel.GetValueOrDefault(level);
        _lossByLevel[level] = (c.Sum + amount, c.Span + Math.Max(0, span), c.N + 1);
        if (_lossMin < 0 || level < _lossMin) _lossMin = level;
    }
    /// <summary>Take back a loss the game did not take (its own exp, sent next, still holds what the loss frame said was
    /// gone): the frame is not a death's cost.</summary>
    internal void UndoLoss(int level, long amount, long span)
    {
        if (!_lossByLevel.TryGetValue(level, out var c) || c.N <= 0) return;
        if (c.N == 1) _lossByLevel.Remove(level);
        else _lossByLevel[level] = (Math.Max(0, c.Sum - amount), Math.Max(0, c.Span - Math.Max(0, span)), c.N - 1);
        if (_expLostN > 0) { _expLostSum = Math.Max(0, _expLostSum - amount); _expLostN--; }
    }
    /// <summary>The fraction of a level's span a death takes at a level: the measured fraction (the nearest measured level
    /// at or below, else the nearest above), -1 none measured yet (use the prior).</summary>
    public double LossFraction(int level)
    {
        int below = -1, above = int.MaxValue;
        foreach (var k in _lossByLevel.Keys) { if (k <= level && k > below) below = k; if (k > level && k < above) above = k; }
        var pick = below >= 0 ? below : above;
        if (pick == int.MaxValue) return -1;
        var c = _lossByLevel[pick];
        return c.Span > 0 ? (double)c.Sum / c.Span : -1;
    }

    /// <summary>A mob type's measured numbers (all 0 when never fought).</summary>
    public MobCost Mob(int mobId) => _mobs.GetValueOrDefault(mobId);
    /// <summary>Every type with a record at the level it was last measured at (kills or deaths there).</summary>
    public IEnumerable<(int Mob, MobCost Cost)> LevelRecords()
    {
        foreach (var (id, c) in _mobs) if (c.ExpLevel > 0 && (c.LvKills > 0 || c.LvDeaths > 0)) yield return (id, c);
    }
    /// <summary>The mob types that have stunned, rooted or feared us (their disable time or root count).</summary>
    public IEnumerable<int> Disablers()
    {
        foreach (var (id, c) in _mobs) if (c.DisabledMs > 0 || c.MaxDisableMs > 0 || c.Roots > 0) yield return id;
    }
    /// <summary>A copy of every type's numbers (for work off the tick: a job must not read the live table).</summary>
    public Dictionary<int, MobCost> CopyMobs() => new(_mobs);
    /// <summary>Trip deaths and the stretch walked, summed by how far above <paramref name="level"/> each type stands (its
    /// level from <paramref name="levelOf"/>, -1 unknown and skipped): index g of the spans gets the types g or more levels
    /// above (gaps past the spans' end count in the last).</summary>
    public void TripsAbove(Func<int, int> levelOf, int level, Span<double> deaths, Span<double> stretch)
    {
        deaths.Clear(); stretch.Clear();
        var n = Math.Min(deaths.Length, stretch.Length);
        if (n <= 0) return;
        foreach (var (id, c) in _mobs)
        {
            if (c.TripStretch <= 0 && c.TripDeaths <= 0) continue;
            var ml = levelOf(id); if (ml < 0) continue;
            var g = Math.Min(n - 1, ml - level);
            if (g < 1) continue;
            deaths[g] += c.TripDeaths; stretch[g] += c.TripStretch;
        }
        for (var g = n - 2; g >= 1; g--) { deaths[g] += deaths[g + 1]; stretch[g] += stretch[g + 1]; }
    }
    /// <summary>Our measured fight seconds per mob HP point over every type we killed (-1 none measured).</summary>
    public double SecondsPerHp(Func<int, double> maxHp)
    {
        double ms = 0, hp = 0;
        foreach (var (id, c) in _mobs)
        {
            if (c.Kills <= 0 || c.FightMs <= 0) continue;
            var h = maxHp(id); if (h <= 0) continue;
            ms += c.FightMs; hp += h * c.Kills;
        }
        return hp > 0 ? ms / 1000.0 / hp : -1;
    }
    /// <summary>Exp that came with no kill (quest rewards), in the last-hour buckets' total.</summary>
    public long QuestExp => _questExp;

    /// <summary>Our first hit on a mob starts a fight against its type (the next stones are charged to it).</summary>
    internal void FightStart(int mobId, long now) { if (_fightMob != mobId || _fightStart < 0) { _fightMob = mobId; _fightStart = now; } }
    /// <summary>Kills of every type over the record's life (it survives a relog and a host restart, unlike the session's
    /// count): a grind round measured on the session's count read 0 kills across the 10:57 deploy, and NextA's EldPri02
    /// round of several kills was written down as 'no kill, every pull refused' (10:58:36).</summary>
    public int TotalKills { get { var n = 0; foreach (var c in _mobs.Values) n += c.Kills; return n; } }

    /// <summary>Exp a kill of a type not yet killed at <paramref name="level"/>, from the types we have killed at it: their exp
    /// a kill weighted by mob-level closeness (1 / (1 + gap)^2) and kills (up to 20), the same grade only when any is known
    /// (-1 none). A mob's exp is the server's (no client column): an unknown type read as our average kill - 427 exp for
    /// L1Archer (lv 63) of a lv-57 EldPri01 type, and it rode to grind it at '55 exp/s' (11:55).</summary>
    public double ExpPrior(int level, int mobLevel, int grade, Func<int, (int Level, int Grade)> info)
    {
        double sw = 0, sx = 0, gw = 0, gx = 0;
        foreach (var (id, c) in _mobs)
        {
            if (c.LvKills <= 0 || c.ExpLevel != level || c.LvExp <= 0) continue;
            var (ml, mg) = info(id);
            if (ml <= 0) continue;
            var gap = Math.Abs(ml - mobLevel);
            var w = Math.Min(c.LvKills, 20) / ((1.0 + gap) * (1.0 + gap));
            var x = (double)c.LvExp / c.LvKills;
            sw += w; sx += w * x;
            if (mg == grade) { gw += w; gx += w * x; }
        }
        return gw > 0 ? gx / gw : sw > 0 ? sx / sw : -1;
    }

    /// <summary>Our recent kill time over every type (ms, the running mean of the last RecentKills kills; -1 none yet): how
    /// long one kill keeps us on a spot when the work names no type (a grind fights its whole band).</summary>
    public double RecentAnyKillMs => _anyKillN > 0 ? _anyKillMs : -1;
    private double _anyKillMs; private int _anyKillN;

    internal void Killed(int mobId, long firstHitAt, long now, int level = 0)
    {
        if (mobId < 0) return;
        var c = _mobs.GetValueOrDefault(mobId);
        c.Kills++; if (firstHitAt >= 0) c.FightMs += now - firstHitAt;
        if (firstHitAt >= 0)
        {
            var sample = now - firstHitAt + c.PendingMs; c.PendingMs = 0;
            if (_anyKillN < RecentKills) _anyKillN++;
            _anyKillMs += (sample - _anyKillMs) / _anyKillN;
            if (c.RecentN < RecentKills) { c.RecentN++; c.RecentKillMs += (sample - c.RecentKillMs) / c.RecentN; }
            else c.RecentKillMs += (sample - c.RecentKillMs) / RecentKills;
        }
        if (level > 0) { c.AtLevel(level); c.LvKills++; }
        _mobs[mobId] = c;
        if (_fightMob == mobId) { _fightMob = -1; _fightStart = -1; }
    }
    /// <summary>A fight against this type left with the mob alive: its time counts toward the type's kill time.</summary>
    internal void Abandoned(int mobId, long ms)
    {
        if (mobId < 0 || ms < 0) return;
        var c = _mobs.GetValueOrDefault(mobId);
        c.FightMs += ms; c.Abandons++; c.PendingMs += ms;
        _mobs[mobId] = c;
        if (_fightMob == mobId) { _fightMob = -1; _fightStart = -1; }
    }
    internal void StoneUsed() { if (_fightMob >= 0) { var c = _mobs.GetValueOrDefault(_fightMob); c.Stones++; _mobs[_fightMob] = c; } }
    internal void KillExp(int mobId, long exp, long now = -1, int level = 0)
    {
        if (mobId >= 0)
        {
            var c = _mobs.GetValueOrDefault(mobId); c.Exp += exp;
            if (level > 0) { c.AtLevel(level); c.LvExp += exp; }
            _mobs[mobId] = c;
        }
        if (now >= 0 && exp > 0) Recovered(now);
    }
    internal void OtherExp(long exp, long now = -1) { _questExp += exp; if (now >= 0 && exp > 0) Recovered(now); }
    /// <summary>A no-act abstate of <paramref name="ms"/> landed on us while this type was on us.</summary>
    internal void Slowed(int mobId) { if (mobId < 0) return; var c = _mobs.GetValueOrDefault(mobId); c.Slows++; _mobs[mobId] = c; }
    internal void Rooted(int mobId, bool onTrip = false) { if (mobId < 0) return; var c = _mobs.GetValueOrDefault(mobId); c.Roots++; if (onTrip) c.TripRoots++; _mobs[mobId] = c; }
    internal void Disabled(int mobId, long ms, bool fear = false) { if (mobId < 0 || ms <= 0) return; var c = _mobs.GetValueOrDefault(mobId); c.DisabledMs += ms; if (fear) c.FearMs += ms; c.MaxDisableMs = Math.Max(c.MaxDisableMs, ms); _mobs[mobId] = c; }
    /// <param name="share">This type's share of the death for the work's price (its mobs among those that hit us).</param>
    internal void DiedTo(int mobId, int level, long now = 0, double share = 1)
    {
        if (mobId < 0 || !_deathTypes.Add(mobId)) return;
        var c = _mobs.GetValueOrDefault(mobId); c.Deaths++; c.DeathShare += share;
        if (level > 0) { c.AtLevel(level); c.LvDeaths++; c.LvDeathShare += share; }
        if (now > 0) c.LastDeathAt = SystemClock.UnixMs(now);
        _mobs[mobId] = c;
        _deathShares[mobId] = (share, level > 0);
    }
    internal void DiedTo(int mobId) { if (mobId >= 0 && _deathTypes.Add(mobId)) { var c = _mobs.GetValueOrDefault(mobId); c.Deaths++; c.DeathShare += 1; _mobs[mobId] = c; _deathShares[mobId] = (1, false); } }
    // the work-price shares the current death booked (DeathNotAtWork takes them back)
    private readonly Dictionary<int, (double Share, bool AtLevel)> _deathShares = new();
    /// <summary>The death just suffered was on the way to a work, not at it (operator 2026-12-01: it counts to the route):
    /// the shares it booked come off the types' work price (<see cref="MobCost.DeathShare"/>); their whole death counts
    /// stay. Once per death; false when there was nothing to take back.</summary>
    public bool DeathNotAtWork()
    {
        if (_deathShares.Count == 0) return false;
        foreach (var (id, (share, atLv)) in _deathShares)
        {
            if (!_mobs.TryGetValue(id, out var c)) continue;
            c.DeathShare = Math.Max(0, c.DeathShare - share);
            if (atLv) c.LvDeathShare = Math.Max(0, c.LvDeathShare - share);
            _mobs[id] = c;
        }
        _deathShares.Clear();
        return true;
    }
    // the mob types the current death was counted against (each once)
    private readonly HashSet<int> _deathTypes = new();
    /// <summary>Cen given to us in trades, over the bot's life (persisted): the only money a production bot spends on
    /// recipes (operator 2026-11-30).</summary>
    public long DonatedCen { get; private set; }
    internal void Donated(long cen) { if (cen > 0) DonatedCen += cen; }

    /// <summary>Our death rate per fight outcome over every mob type: deaths / (kills + deaths), the per-type credits summed
    /// (-1 none yet). The prior a mob type's own record starts from (value.kill).</summary>
    public double DeathRate()
    {
        long k = 0, d = 0;
        foreach (var c in _mobs.Values) { k += c.Kills; d += c.Deaths; }
        return k + d == 0 ? -1 : (double)d / (k + d);
    }

    /// <summary>A new death: the types it counts against start empty.</summary>
    internal void DeathBegins() { _deathTypes.Clear(); _deathShares.Clear(); }
    /// <summary>The death also counts against a type that did not hit us (the target we died hunting), once.</summary>
    /// <summary>The weight a type's deaths keep at <paramref name="unixNow"/>: halves every <paramref name="halfLifeMs"/>
    /// since the last death counted against it (1 when it has none or the time is unknown).</summary>
    public double DeathFade(int mobId, long unixNow, double halfLifeMs) => FadeOf(Mob(mobId).LastDeathAt, unixNow, halfLifeMs);
    /// <summary>The weight a record kept since <paramref name="at"/> (unix ms, 0 unknown: whole) has at <paramref name="unixNow"/>,
    /// halving every <paramref name="halfLifeMs"/>.</summary>
    public static double FadeOf(long at, long unixNow, double halfLifeMs)
        => at <= 0 || halfLifeMs <= 0 || unixNow <= at ? 1 : Math.Pow(0.5, (unixNow - at) / halfLifeMs);
    public bool CreditDeath(int mobId, int level = 0, long now = 0) { if (mobId < 0 || _deathTypes.Contains(mobId)) return false; DiedTo(mobId, level, now); return true; }

    /// <summary>Per-hour rates over the last <paramref name="minutes"/> minutes (or since the first sample when younger):
    /// exp, money earned minus spent, deaths, money spent on stones.</summary>
    public (double ExpH, double MoneyH, double DeathsH, double StonesH) Rates(int minutes, long now)
    {
        minutes = Math.Clamp(minutes, 1, Minutes);
        var m = now / 60_000;
        long exp = 0, net = 0, stones = 0; int deaths = 0;
        for (var k = 0; k < minutes; k++)
        {
            // minutes before this process started are negative (a restored ledger): index them modulo, never skip them
            var i = (int)((((m - k) % Minutes) + Minutes) % Minutes);
            if (_bucketMinute[i] != m - k) continue;
            exp += _exp[i]; net += _earn[i] - _spend[i]; stones += _stones[i]; deaths += _deaths[i];
        }
        var hours = Math.Max(1.0 / 60, Math.Min(minutes, !_begun ? 1 : (now - _startedAt) / 60_000.0 + 1) / 60.0);
        return (exp / hours, net / hours, deaths / hours, stones / hours);
    }

    /// <summary>Money spent per hour over the last <paramref name="minutes"/> minutes: everything, the part that went on soul
    /// stones, and the part that went on one-off purchases (gear, mounts, books); the rest is the recurring upkeep (potions,
    /// repairs). A 290,000-cen armour counted as upkeep put the reserve far above L1Sentinel's money for the next hour and
    /// a stone visit bought nothing (19:53).</summary>
    public (double SpendH, double StonesH, double OneOffH) Spend(int minutes, long now)
    {
        minutes = Math.Clamp(minutes, 1, Minutes);
        var m = now / 60_000; long spend = 0, stones = 0, oneOff = 0;
        for (var k = 0; k < minutes; k++)
        {
            var i = (int)((((m - k) % Minutes) + Minutes) % Minutes);
            if (_bucketMinute[i] != m - k) continue;
            spend += _spend[i]; stones += _stones[i]; oneOff += _oneOff[i];
        }
        var hours = Math.Max(1.0 / 60, Math.Min(minutes, !_begun ? 1 : (now - _startedAt) / 60_000.0 + 1) / 60.0);
        return (spend / hours, stones / hours, oneOff / hours);
    }

    // ---- persistence across sessions and host restarts (times as Unix minutes / ms)
    /// <summary>The ledger as plain data: the last hour's buckets keyed by Unix minute, the per-mob numbers, quest exp.</summary>
    public sealed record Saved(long StartedUnixMs, long QuestExp, List<long[]> Buckets, Dictionary<int, long[]> Mobs, long ExpLostSum = 0, int ExpLostCount = 0,
        int NoLossMaxLevel = -1, Dictionary<int, long[]>? LossByLevel = null, List<long>? DeathRecoveries = null, long DonatedCen = 0,
        int DisabledV = 0);

    /// <summary>How a type's disabled time is charged: 1 (or absent) spread over every type on us when a stun landed; 2 to the
    /// type whose hit brought it (StunLearner). Shares charged the old way are dropped on load: a type present when another
    /// stunned us read up to 95 % 'disabled', and with the pack's worst share counted every pack holding one gave our heals
    /// ~no weight (L1Cleric, L1Joker: 7 flights to 3 kills in 5 min after 03:15).</summary>
    public const int DisabledModelV = 2;

    /// <summary>Export for saving (<paramref name="unixNow"/> is the wall clock matching <paramref name="now"/>).</summary>
    public Saved Export(long now, long unixNow)
    {
        var shift = unixNow / 60_000 - now / 60_000;
        var buckets = new List<long[]>();
        for (var i = 0; i < Minutes; i++)
            if (_exp[i] != 0 || _earn[i] != 0 || _spend[i] != 0 || _stones[i] != 0 || _deaths[i] != 0)
                buckets.Add([_bucketMinute[i] + shift, _exp[i], _earn[i], _spend[i], _stones[i], _deaths[i], _oneOff[i]]);
        var mobs = _mobs.ToDictionary(kv => kv.Key, kv => new long[] { kv.Value.Kills, kv.Value.FightMs, kv.Value.Stones, kv.Value.Exp, kv.Value.Deaths, kv.Value.TripFightMs, kv.Value.TripStretch, kv.Value.Abandons, kv.Value.ExpLevel, kv.Value.LvKills, kv.Value.LvExp, kv.Value.DisabledMs, kv.Value.LvDeaths, kv.Value.FearMs, kv.Value.TripDeaths, kv.Value.Roots,
            kv.Value.RecentKillMs, kv.Value.RecentN, kv.Value.PendingMs, kv.Value.TripFlights, kv.Value.MaxDisableMs, kv.Value.LastDeathAt,
            (long)Math.Round(kv.Value.DeathShare * 1000), (long)Math.Round(kv.Value.LvDeathShare * 1000), kv.Value.TripRoots, kv.Value.Slows });
        return new Saved(!_begun ? -1 : _startedAt + (unixNow - now), _questExp, buckets, mobs, _expLostSum, _expLostN,
            -1, _lossByLevel.ToDictionary(kv => kv.Key, kv => new long[] { kv.Value.Sum, kv.Value.Span, kv.Value.N }), _recoveries.ToList(), DonatedCen,
            DisabledModelV);
    }

    /// <summary>Restore a saved ledger (buckets older than an hour are dropped). Returns how many mob types had disabled time
    /// charged by an older model (dropped, see <see cref="DisabledModelV"/>).</summary>
    public int Import(Saved s, long now, long unixNow)
    {
        var dropped = 0;
        var shift = unixNow / 60_000 - now / 60_000;
        var m = now / 60_000;
        foreach (var b in s.Buckets)
        {
            if (b.Length < 6) continue;
            var local = b[0] - shift;
            if (local <= m - Minutes || local > m) continue;
            var i = (int)(((local % Minutes) + Minutes) % Minutes);
            _bucketMinute[i] = local; _exp[i] = b[1]; _earn[i] = b[2]; _spend[i] = b[3]; _stones[i] = b[4]; _deaths[i] = (int)b[5];
            _oneOff[i] = b.Length >= 7 ? b[6] : 0;
        }
        foreach (var (id, v) in s.Mobs)
            if (v.Length >= 5) _mobs[id] = new MobCost { Kills = (int)v[0], FightMs = v[1], Stones = (int)v[2], Exp = v[3], Deaths = (int)v[4],
                TripFightMs = v.Length >= 7 ? v[5] : 0, TripStretch = v.Length >= 7 ? v[6] : 0, Abandons = v.Length >= 8 ? (int)v[7] : 0,
                ExpLevel = v.Length >= 11 ? (int)v[8] : 0, LvKills = v.Length >= 11 ? (int)v[9] : 0, LvExp = v.Length >= 11 ? v[10] : 0,
                DisabledMs = v.Length >= 12 ? v[11] : 0, LvDeaths = v.Length >= 13 ? (int)v[12] : 0, FearMs = v.Length >= 14 ? v[13] : 0,
                TripDeaths = v.Length >= 15 ? (int)v[14] : 0, Roots = v.Length >= 16 ? (int)v[15] : 0,
                RecentKillMs = v.Length >= 19 ? v[16] : 0, RecentN = v.Length >= 19 ? (int)v[17] : 0, PendingMs = v.Length >= 19 ? v[18] : 0,
                TripFlights = v.Length >= 20 ? (int)v[19] : 0, MaxDisableMs = v.Length >= 21 ? v[20] : 0,
                // (deaths saved before the time was kept fade from this load on)
                LastDeathAt = v.Length >= 22 && v[21] > 0 ? v[21] : (v[4] > 0 ? unixNow : 0),
                // (shares kept in thousandths; a record from before them takes its deaths whole)
                DeathShare = v.Length >= 24 ? v[22] / 1000.0 : v[4], LvDeathShare = v.Length >= 24 ? v[23] / 1000.0 : (v.Length >= 13 ? v[12] : 0),
                // (holds kept before trips were told apart: none known to be a trip's)
                TripRoots = v.Length >= 25 ? (int)v[24] : 0, Slows = v.Length >= 26 ? (int)v[25] : 0 };
        if (s.DisabledV < DisabledModelV)
            foreach (var id in _mobs.Keys.ToList())
            {
                var c = _mobs[id];
                if (c.DisabledMs <= 0 && c.FearMs <= 0) continue;
                c.DisabledMs = 0; c.FearMs = 0; _mobs[id] = c; dropped++;
            }
        _questExp = s.QuestExp;
        DonatedCen = Math.Max(DonatedCen, s.DonatedCen);
        if (s.DeathRecoveries is { } dr) { _recoveries.Clear(); foreach (var ms in dr.TakeLast(RecoveriesKept)) if (ms > 0) _recoveries.Add(ms); }
        _expLostSum = s.ExpLostSum; _expLostN = s.ExpLostCount;
        if (s.LossByLevel is { } lb)
            foreach (var (lv, v) in lb) if (v.Length >= 3) { _lossByLevel[lv] = (v[0], v[1], (int)v[2]); if (_lossMin < 0 || lv < _lossMin) _lossMin = lv; }
        if (s.StartedUnixMs >= 0) { _startedAt = Math.Max(now - 3_600_000, s.StartedUnixMs - (unixNow - now)); _begun = true; }
        return dropped;
    }
}
