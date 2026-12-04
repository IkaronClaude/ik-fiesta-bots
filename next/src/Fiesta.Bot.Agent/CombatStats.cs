namespace Fiesta.Bot.Agent;

/// <summary>A running mean and spread (Welford).</summary>
public struct RunningStat
{
    /// <summary>Samples.</summary>
    public int N;
    /// <summary>Mean.</summary>
    public double Mean;
    private double _m2;
    /// <summary>Add a sample.</summary>
    public void Add(double x) { N++; var d = x - Mean; Mean += d / N; _m2 += d * (x - Mean); }
    /// <summary>Add a sample, the stat following the last <paramref name="window"/> samples or so: below it a plain mean,
    /// past it each sample moves the mean and spread by 1/window (an exponential moving average), N held at the window.
    /// What we deal grows with our level and gear; a lifetime mean does not follow - L1Joker's swing read 45 (its whole
    /// history from level 1) against the ~90 its level-40 blades hit for, and its fights read twice as long as they ran.</summary>
    public void Add(double x, int window)
    {
        if (window <= 1 || N < window) { Add(x); return; }
        var a = 1.0 / window;
        var d = x - Mean;
        var variance = (1 - a) * (_m2 / (N - 1) + a * d * d);
        Mean += a * d;
        N = window;
        _m2 = variance * (N - 1);
    }
    /// <summary>Standard deviation (0 below two samples).</summary>
    public readonly double Sd => N > 1 ? Math.Sqrt(_m2 / (N - 1)) : 0;
    /// <summary>The state as (samples, mean, sum of squared deviations), to keep across restarts.</summary>
    public readonly double[] Export() => [N, Mean, _m2];
    /// <summary>A stat restored from <see cref="Export"/> (empty on a malformed row).</summary>
    public static RunningStat Import(double[]? a) =>
        a is { Length: 3 } && a[0] >= 0 ? new RunningStat { N = (int)a[0], Mean = a[1], _m2 = a[2] } : default;
}

/// <summary>What our own fighting measures on the wire (per character): damage per skill, swing damage and interval,
/// (the damage and interval follow the recent samples, <see cref="SwingWindow"/> / <see cref="SkillWindow"/>: they change
/// with level and gear)
/// the spacing between our consecutive casts, the HP a soul stone restores and the gap between two accepted stones. The
/// burst decision reads these; data-derived priors stand in until a value has samples.</summary>
public sealed class CombatStats
{
    private readonly Dictionary<int, RunningStat> _skill = new();
    private readonly Dictionary<int, int> _castOfIndex = new();   // HIT_OBJ_START index -> skill, to pair the damage
    /// <summary>Our swing damage.</summary>
    public RunningStat Swing;
    /// <summary>Swings the swing stats follow (bot behaviour: a few minutes of fighting).</summary>
    public const int SwingWindow = 200;
    /// <summary>Casts a skill's damage stat follows (bot behaviour).</summary>
    public const int SkillWindow = 30;
    /// <summary>The time between our swings on one target (ms).</summary>
    public RunningStat SwingInterval;
    /// <summary>The shortest spacing seen between two of our cast starts (ms; the game's global / animation delay is at
    /// most this), -1 none yet.</summary>
    public double CastSpacing { get; private set; } = -1;
    /// <summary>HP a soul stone restored (only uncapped samples: a heal that reached max HP is not counted).</summary>
    public RunningStat StoneHeal;
    /// <summary>Our kills' real time from our first hit to the kill over the burst plan's predicted time for it (the plan
    /// unscaled), on targets we did nearly all the damage to. The plans ran slow by a lot: solo committed wins took 0.47
    /// (L1Joker) to 0.76 (NextA) of the predicted time, the run-in excluded, and with the mobs' damage over-read too the bots
    /// backed off fights they win - NextA backed off 166 times against 146 commits, 89 % of its flights began at 80 %+ HP
    /// (12:30-14:48). The plan's own damage is scaled by <see cref="KillPaceFactor"/>.</summary>
    public RunningStat KillPace;
    /// <summary>Kills the pace follows (bot behaviour: about an hour of fighting).</summary>
    public const int KillPaceWindow = 60;
    /// <summary>Kills measured before the pace is used (bot behaviour).</summary>
    public const int KillPaceMin = 10;
    /// <summary>The bounds the pace is used within (bot behaviour: a broken measure must not make the plan fearless).</summary>
    public const double KillPaceLo = 0.4, KillPaceHi = 1.5;
    /// <summary>The factor the plan's time to kill is scaled by (1 until <see cref="KillPaceMin"/> kills are measured).</summary>
    public double KillPaceFactor => KillPace.N >= KillPaceMin ? Math.Clamp(KillPace.Mean, KillPaceLo, KillPaceHi) : 1.0;
    /// <summary>A kill's real time from our first hit over the plan's unscaled prediction.</summary>
    public void KillPaceSample(double ratio) => KillPace.Add(Math.Clamp(ratio, 0.2, 3.0), KillPaceWindow);
    /// <summary>The damage the mobs we killed really dealt us (from their first hit to their last plus one attack interval)
    /// over what the burst's model of their type says over that time (IncomingLearner). The model's damage ran high: on
    /// committed fights NextA and L1Joker lost ~0.55 of the HP the plan predicted (12:30-14:48), and L1Joker backed off a
    /// pack of three Q_SandRatmen 8 levels below it on 'all dead inf vs ttd 12.5 s' (EldPri02 16:30:16). Attackers' hit rates
    /// in the plan are scaled by <see cref="IncomingPaceFactor"/>.</summary>
    public RunningStat IncomingPace;
    /// <summary>The factor the plan's incoming damage is scaled by (1 until <see cref="KillPaceMin"/> samples).</summary>
    public double IncomingPaceFactor => IncomingPace.N >= KillPaceMin ? Math.Clamp(IncomingPace.Mean, IncomingPaceLo, IncomingPaceHi) : 1.0;
    /// <summary>The bounds the incoming pace is used within (bot behaviour: a broken measure must not make the plan fearless).</summary>
    public const double IncomingPaceLo = 0.5, IncomingPaceHi = 1.5;
    /// <summary>One mob's real damage rate on us over the model's for its type.</summary>
    public void IncomingPaceSample(double ratio) => IncomingPace.Add(Math.Clamp(ratio, 0.1, 3.0), KillPaceWindow);
    /// <summary>The HP stone cooldown (ms): <see cref="GameRules.SoulStoneCooldownMs"/>. The shortest gap seen used before
    /// over-stated it (it only converges from above) and kept the burst decision from counting a stone that was ready.</summary>
    public double StoneGap => GameRules.SoulStoneCooldownMs;
    /// <summary>When the last accepted HP stone was taken (ms), -1 none.</summary>
    public long LastStoneAt { get; private set; } = -1;
    private long _lastCastAt = -1, _lastSwingAt = -1; private int _lastSwingTarget = -1;
    private long _stoneAt = -1; private double _stoneHpBefore;

    /// <summary>Damage of one skill: (mean, sd, samples).</summary>
    public (double Mean, double Sd, int N) Skill(int skill) => _skill.TryGetValue(skill, out var s) ? (s.Mean, s.Sd, s.N) : (0, 0, 0);
    /// <summary>The HP one cast of a skill of ours aimed at us restores (mean, sd, samples) - learned by its effect: the
    /// first rise in our HP after such a cast within its cast time plus <see cref="HotQuietMs"/>, no stone, item or heal over
    /// time landing then. The burst counted stones and heals over time only: L1Cleric (lv 35) cast Heal [06] in its fights,
    /// read 'BACK OFF ... ttd 13 s' against a lone ZombieKnight of its level, fled and was run down (EldCem01 04:04-04:05).</summary>
    public (double Mean, double Sd, int N) Heal(int skill) => _heal.TryGetValue(skill, out var s) ? (s.Mean, s.Sd, s.N) : (0, 0, 0);
    /// <summary>The skills whose heal is measured.</summary>
    public IEnumerable<int> HealSkills => _heal.Keys;
    private readonly Dictionary<int, RunningStat> _heal = new();
    /// <summary>The last heal measured (skill, HP, when; skill -1 none) - logged by the HealLog learner.</summary>
    public (int Skill, double Hp, long At) LastHeal { get; private set; } = (-1, 0, -1);
    private int _healSkill = -1; private long _healUntil = -1; private double _healHpBefore;
    /// <summary>Measured skills (for the prior scale).</summary>
    public IEnumerable<int> MeasuredSkills => _skill.Keys;

    /// <summary>The measurements as kept across host restarts: a restart forgot every one, and the burst fought on priors -
    /// L1Mage's spells read at the skill's own few points refused every pull for 30 min after the restarts (06:52-07:22).</summary>
    public sealed record Saved(Dictionary<int, double[]> Skills, double[] Swing, double[] SwingInterval, double[] StoneHeal, double CastSpacing,
        Dictionary<int, double[]>? Heals = null, Dictionary<int, double>? DotByState = null, Dictionary<int, double>? CastsByState = null,
        double[]? KillPace = null, Dictionary<int, double[]>? SelfCastGaps = null, double[]? IncomingPace = null, int[]? NoKite = null);
    /// <summary>The measurements to save.</summary>
    public Saved Export() => new(_skill.ToDictionary(kv => kv.Key, kv => kv.Value.Export()), Swing.Export(), SwingInterval.Export(), StoneHeal.Export(), CastSpacing,
        _heal.ToDictionary(kv => kv.Key, kv => kv.Value.Export()), new Dictionary<int, double>(_dotByState), new Dictionary<int, double>(_castsByState),
        KillPace.Export(), _selfCastGap.ToDictionary(kv => kv.Key, kv => kv.Value.Export()), IncomingPace.Export(), _noKite.ToArray());
    /// <summary>Restore saved measurements (what this session measured already is kept; a saved stat fills only an empty one).</summary>
    public void Import(Saved s)
    {
        foreach (var (id, a) in s.Skills ?? new())
            if (!_skill.ContainsKey(id) && RunningStat.Import(a) is { N: > 0 } st) _skill[id] = st;
        if (Swing.N == 0) Swing = RunningStat.Import(s.Swing);
        if (SwingInterval.N == 0) SwingInterval = RunningStat.Import(s.SwingInterval);
        if (StoneHeal.N == 0) StoneHeal = RunningStat.Import(s.StoneHeal);
        if (KillPace.N == 0 && s.KillPace is { } kp) KillPace = RunningStat.Import(kp);
        if (IncomingPace.N == 0 && s.IncomingPace is { } ip) IncomingPace = RunningStat.Import(ip);
        foreach (var (id, a) in s.SelfCastGaps ?? new())
            if (!_selfCastGap.ContainsKey(id) && RunningStat.Import(a) is { N: > 0 } st) _selfCastGap[id] = st;
        if (CastSpacing < 0 && s.CastSpacing > 0) CastSpacing = s.CastSpacing;
        foreach (var id in s.NoKite ?? []) _noKite.Add(id);
        foreach (var (id, a) in s.Heals ?? new())
            if (!_heal.ContainsKey(id) && RunningStat.Import(a) is { N: > 0 } st) _heal[id] = st;
        if (_dotByState.Count == 0 && _castsByState.Count == 0)
        {
            foreach (var (st, v) in s.DotByState ?? new()) _dotByState[st] = v;
            foreach (var (st, v) in s.CastsByState ?? new()) _castsByState[st] = v;
        }
    }

    // ---- damage over time our skills leave on their targets: the ticks (DOTDAMAGE, its abstate) on a mob we fight, summed
    // per state, and our casts of skills that land each state - a state's DoT per cast is its sum over those casts, a skill's
    // the sum over its states (the burst adds it to the skill's hit; counted per state, the ranks of a skill share it). Uncredited, L1Joker's poison and bleed (Venomous Strike, Lacerate) were no part of its plans: 'BACK OFF
    // ttk inf' one second into a fight with a Prisoner it killed in 8 s, the ticks taking it from 737 HP to 12 (EldPri02
    // 09:51:59-09:52:03); its plans ran 2.16x its won fights
    private readonly Dictionary<int, double> _dotByState = new();
    private readonly Dictionary<int, double> _castsByState = new();
    /// <summary>A tick of a damage-over-time state on a mob we fight.</summary>
    internal void DotTickOnTarget(int state, long damage)
    {
        if (state <= 0 || damage <= 0) return;
        _dotByState[state] = _dotByState.GetValueOrDefault(state) + damage;
    }
    /// <summary>Every tick of the state on mobs we fought (sum of damage).</summary>
    public double DotOf(int state) => _dotByState.GetValueOrDefault(state);
    /// <summary>A cast of ours began whose skill lands this state on its target.</summary>
    internal void CastLandsState(int state) { if (state > 0) _castsByState[state] = _castsByState.GetValueOrDefault(state) + 1; }
    /// <summary>Our casts of skills landing the state.</summary>
    public double CastsOfState(int state) => _castsByState.GetValueOrDefault(state);

    /// <summary>A cast of ours aimed at us began: the next rise in our HP within its cast time plus HotQuietMs is its heal.</summary>
    internal void SelfCastStarted(int skill, int castMs, double hp, long now)
    {
        _healSkill = skill; _healUntil = now + Math.Max(0, castMs) + HotQuietMs; _healHpBefore = hp;
        // the time since our last cast of it, capped (a heal cast once in a long while counts as that rare)
        if (_selfCastAt.TryGetValue(skill, out var prev) && now > prev)
        {
            var st = _selfCastGap.GetValueOrDefault(skill); st.Add(Math.Min(now - prev, SelfCastGapCapMs), SelfCastGapWindow); _selfCastGap[skill] = st;
        }
        _selfCastAt[skill] = now;
    }
    private readonly Dictionary<int, long> _selfCastAt = new();
    private readonly Dictionary<int, RunningStat> _selfCastGap = new();
    /// <summary>The mob types that caught us on a kite (the brain's catch rule: a hit after the kite's grace, twice, or a
    /// death): never kited again (operator 2026-12-04: kite forever, or die once to a faster one and never try it again).</summary>
    private readonly HashSet<int> _noKite = new();
    /// <summary>Did this type catch us on a kite (<see cref="MarkNoKite"/>)?</summary>
    public bool NoKite(int mobId) => _noKite.Contains(mobId);
    /// <summary>The type caught us on a kite: it is not kited again.</summary>
    public void MarkNoKite(int mobId) => _noKite.Add(mobId);
    /// <summary>Forget every mark; how many there were.</summary>
    public int ClearNoKite() { var n = _noKite.Count; _noKite.Clear(); return n; }
    /// <summary>A gap between two of our casts of one skill on us counts at most this (bot behaviour: about a long fight).</summary>
    public const long SelfCastGapCapMs = 60000;
    /// <summary>Gaps the self-cast cadence follows (bot behaviour).</summary>
    public const int SelfCastGapWindow = 40;
    /// <summary>Gaps measured before the cadence is used (bot behaviour).</summary>
    public const int SelfCastGapMin = 3;
    /// <summary>How often we really cast a skill on us (s): the mean time between our casts of it, each gap capped at
    /// <see cref="SelfCastGapCapMs"/>; -1 before <see cref="SelfCastGapMin"/> gaps. The burst credited our heals at every
    /// cooldown, but the brain heals below its heal line: L1Cleric cast Heal [11] (3 s cooldown) at gaps of 4.9 s at the least,
    /// 10 s or more three times in four, and Rejuvenate (2,000 HP) at 111 s and more - and committed at 38 % HP under ~500 dps
    /// on 'ttd inf', no heal cast in the 6 s it took to die (EldFor01 16:20:43-49; 6 deaths in the hour).</summary>
    public double SelfCastGapS(int skill) => _selfCastGap.TryGetValue(skill, out var g) && g.N >= SelfCastGapMin ? g.Mean / 1000.0 : -1;

    internal void CastStarted(int skill, int index, long now)
    {
        _castOfIndex[index] = skill;
        if (_lastCastAt >= 0) { var gap = now - _lastCastAt; if (gap > 0 && (CastSpacing < 0 || gap < CastSpacing)) CastSpacing = gap; }
        _lastCastAt = now;
    }
    internal void SkillHit(int index, long damage)
    {
        if (damage <= 0 || !_castOfIndex.TryGetValue(index, out var skill)) return;
        var s = _skill.GetValueOrDefault(skill); s.Add(damage, SkillWindow); _skill[skill] = s;
    }
    internal void SwingHit(int target, long damage, long now)
    {
        if (damage > 0) Swing.Add(damage, SwingWindow);
        if (_lastSwingTarget == target && _lastSwingAt >= 0) { var iv = now - _lastSwingAt; if (iv > 0) SwingInterval.Add(iv, SwingWindow); }
        _lastSwingAt = now; _lastSwingTarget = target;
    }
    /// <summary>HP restored while a heal over time of ours ran (no stone or item in the moment), and how long such states
    /// ran (ms, their full lengths as they landed): HotRate is what the burst counts as healing against what hits us.
    /// Measured, not read: the heal's size is not in the client's skill row. L1Sentinel's Lifeline heals ~110 HP/s and the
    /// burst counted none of it - 'BACK OFF' from fights it won, flights through packed EldPri01 instead (12:58-13:08).</summary>
    public double HotGain { get; private set; }
    /// <summary>See <see cref="HotGain"/>.</summary>
    public double HotMs { get; private set; }
    /// <summary>HP per second our heals over time restore while they run, 0 until <see cref="HotMinMs"/> of them was seen.</summary>
    public double HotRate => HotMs >= HotMinMs ? HotGain / (HotMs / 1000.0) : 0;
    /// <summary>Heals over time that landed on us (their lengths are summed in <see cref="HotMs"/>).</summary>
    public int HotStarts { get; private set; }
    /// <summary>The mean length of one (ms), 0 none seen.</summary>
    public double HotMeanMs => HotStarts > 0 ? HotMs / HotStarts : 0;
    /// <summary>The HP % below which the brain keeps its heal over time running in a fight (set by the brain, -1 unknown):
    /// the burst credits the HoT from the moment the fight takes us under it.</summary>
    public double HotLinePct { get; set; } = -1;
    /// <summary>Heal-over-time running time before its rate is trusted (bot behaviour: half of one Lifeline).</summary>
    public const double HotMinMs = 8000;
    /// <summary>When an item was last used (a potion's heal is no heal over time), -1 never.</summary>
    public long LastItemAt { get; set; } = -1;
    /// <summary>A heal over time of ours landed for <paramref name="ms"/>.</summary>
    public void HotStarted(long ms) { if (ms > 0) { HotMs += ms; HotStarts++; } }
    /// <summary>HP rose by <paramref name="hp"/> while one ran (not counted within HotQuietMs of a stone or an item).</summary>
    public void HotGained(double hp, long now)
    {
        if (hp <= 0) return;
        if (LastStoneAt >= 0 && now - LastStoneAt < HotQuietMs) return;
        if (LastItemAt >= 0 && now - LastItemAt < HotQuietMs) return;
        HotGain += hp;
    }
    /// <summary>A stone's or item's heal lands within this of its use (bot behaviour).</summary>
    public const long HotQuietMs = 1500;

    internal void StoneAccepted(double hp, long now)
    {
        LastStoneAt = now; _stoneAt = now; _stoneHpBefore = hp;
    }
    /// <summary>A stone the game took whose HP has not come yet (its HP change closes it; at most <see cref="HotQuietMs"/>).
    /// The HP change follows the take by ~30 ms: NextA drank a potion in between, the stone filled HP 11 ms later and the
    /// potion was refused as having no effect (EldGbl01 18:38:03.185-.216).</summary>
    public bool StoneLanding(long now) => _stoneAt >= 0 && now - _stoneAt < HotQuietMs;
    internal bool HpChanged(double hp, double maxHp, long now, bool hotRunning = false)
    {
        // a self cast's heal: the first rise after it, not a stone's, an item's or a heal over time's
        // (returns true when this rise was a heal cast's: it is not the heal over time's too - HotGained counted every rise while
        // one ran, heal casts included, and the burst credited both)
        var healRise = false;
        if (_healSkill >= 0)
        {
            if (now > _healUntil) _healSkill = -1;
            else if (hp > _healHpBefore)
            {
                healRise = true;
                var quiet = (LastStoneAt < 0 || now - LastStoneAt >= HotQuietMs) && (LastItemAt < 0 || now - LastItemAt >= HotQuietMs) && !hotRunning;
                if (quiet && hp < maxHp)
                {
                    var st = _heal.GetValueOrDefault(_healSkill); st.Add(hp - _healHpBefore); _heal[_healSkill] = st;
                    LastHeal = (_healSkill, hp - _healHpBefore, now);
                }
                _healSkill = -1;
            }
            else _healHpBefore = Math.Min(_healHpBefore, hp);
        }
        if (_stoneAt < 0) return healRise;
        if (hp > _stoneHpBefore && hp < maxHp) StoneHeal.Add(hp - _stoneHpBefore);
        if (hp != _stoneHpBefore) _stoneAt = -1;   // the stone's change (or a hit) closes the sample
        return healRise;
    }
}
