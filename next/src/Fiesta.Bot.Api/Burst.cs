using Fiesta.Bot.Agent;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;

namespace Fiesta.Bot.Api;

/// <summary>"Can I burst this before I die?" - the decision a player makes before committing to a fight, for any class
/// and any mob, from what the bot knows now:
///   * time to kill: our next actions simulated in order of soonest availability - each damage skill when its cooldown
///     (and group cooldown) is up, the SP is there and the previous cast has finished (cast time / the measured spacing
///     between our casts), plus auto-attack swings for a melee fighter - until the damage reaches the mob's HP (wire);
///   * time to die: our HP (and a soul stone if one is ready) against the incoming damage of everything on us and the
///     target, per attacker from its measured hit and attack interval;
///   * both on the pessimistic side of their measured spread (our damage minus <see cref="ConfidenceSd"/> sd; their total
///     damage plus ConfidenceSd sd of that total, which grows with the square root of the hits, not with each hit), so
///     the margin comes from the spread, not a constant. Commit when time to kill is shorter.
/// Damage per skill is measured (CombatStats); a skill never measured takes its data estimate scaled by how the measured
/// skills compare with theirs.</summary>
public static class Burst
{
    /// <summary>How many standard deviations of our damage the plan gives away (bot behaviour: one sd is the pessimistic
    /// side of ~84 % of hits; listed for review).</summary>
    public const double ConfidenceSd = 1.0;
    /// <summary>Join outcomes of a type measured before its join rate weights its joiners (bot behaviour).</summary>
    public const int JoinMinSamples = 5;
    /// <summary>Planned actions at most (bot behaviour: a cap on the simulation, far above any real fight's casts).</summary>
    public const int MaxSteps = 256;
    /// <summary>Casts of a skill before its measured damage over time per cast is credited (bot behaviour).</summary>
    public const int MinDotCasts = 3;
    /// <summary>The damage over time one cast of the skill leaves on its target, as measured: per state it lands (StaNameA to
    /// D, by wire index) the state's ticks on mobs we fought over our casts landing it (CombatStats); a state with fewer than
    /// MinDotCasts casts counts 0.</summary>
    public static double DotPerCast(AgentContext ctx, ActiveSkillRow sk)
    {
        if (ctx.Data is not ClientData cd) return 0;
        var f = ctx.World.Fight;
        return StateDot(cd, f, sk.StaNameA) + StateDot(cd, f, sk.StaNameB) + StateDot(cd, f, sk.StaNameC) + StateDot(cd, f, sk.StaNameD);
        static double StateDot(ClientData cd, CombatStats f, string? n)
        {
            if (n is not { Length: > 0 } || n == "-" || cd.StateIndexByName(n) is not (>= 0 and var ix)) return 0;
            var casts = f.CastsOfState(ix);
            return casts < MinDotCasts ? 0 : f.DotOf(ix) / casts;
        }
    }

    /// <summary>One decision.</summary>
    public readonly record struct Plan(bool Commit, double TtkS, double TtdS, int FirstSkill, int Steps, string Why, int UnknownAttackers,
        double AllDeadS = double.PositiveInfinity);

    /// <summary>Does a mob type beat us one on one, at our full HP (operator 2026-12-01: 'above us' is measured strength,
    /// not the level number)? Our time to kill it: our measured seconds per HP point over our kills, times its MobInfo HP.
    /// Its time to kill us: our max HP over its measured hit on us per its attack interval, less what our soul stones heal
    /// per second. Unknown (false) until its hit and our kill speed are measured. Robo (lv 39, 17,297 HP, ~123 dps) killed
    /// NextA (lv 42) twice at EldCem02 while its level kept the spot unpriced (08:23, 09:16).</summary>
    /// <summary>Deaths to a type at our level, with no kill there, that make it one that beats us (bot behaviour).</summary>
    public const int StrongerDeaths = 2;

    /// <summary>Our seconds per HP point over every kill (Economy.SecondsPerHp), worked out once a tick: it walks every
    /// type's record, and the pull's burst asks it for each mob it weighs.</summary>
    internal static double Sph(AgentContext ctx)
    {
        if (ctx.SphTick != ctx.Now)
        {
            ctx.SphTick = ctx.Now;
            ctx.OneOnOneSph = ctx.World.Economy.SecondsPerHp(id => ctx.Data.Mob(id)?.MaxHp ?? 0);
        }
        return ctx.OneOnOneSph;
    }

    public static (bool Stronger, double TtkS, double TtdS) OneOnOne(AgentContext ctx, int mobId)
    {
        if (ctx.OneOnOneTick != ctx.Now) { ctx.OneOnOneTick = ctx.Now; ctx.OneOnOneMemo.Clear(); }
        if (ctx.OneOnOneMemo.TryGetValue(mobId, out var r)) return r;
        r = OneOnOneNow(ctx, mobId, Sph(ctx));
        // ... a type we kite does not beat us: kited, it never reaches us (operator 2026-12-04: an archer at 51+ kites forever,
        // 0 % back-offs, or dies once to a faster type and never kites it again). Kite-blind, L1Archer's quests 113 / 150 / 170
        // / 293 read 'mob beats us one on one' and its quest spots '33 % of the hostile spawns in reach beat us' (S_Greenky,
        // EldFor01 18:53-18:58); kited, 150 and 113 were done at 100 % HP within 6 minutes (19:00-19:03)
        if (r.Stronger && Kites(ctx, mobId)) r = (false, r.TtkS, -1);
        ctx.OneOnOneMemo[mobId] = r;
        return r;
    }

    /// <summary>May a fight with this type be a kite: we have the kite skill (<see cref="HasKiteSkill"/>), the type never caught
    /// us on one (CombatStats.NoKite), does not hit from beyond its swing (a learned spell reach past its melee reach), and
    /// never rooted, stunned or feared us with its hits (the economy record's Roots / DisabledShare): a kite runs, and a hold
    /// stops it among the train. L1Archer kited three GiantElvenTrees and a pack with Noxes - their entangles had held it
    /// before (Nox 3 times) - and died rooted under both (EldSleep01 19:12:48, EldPriDn01 19:22:12).</summary>
    public static bool Kites(AgentContext ctx, int mobId) => KiteRefusal(ctx, mobId) is null;

    /// <summary>Why a fight with this type is no kite (<see cref="Kites"/>), null when it is one: the one reason, with the
    /// measure behind it - the brain logs it when a kite-capable bot flies instead ('not kited (hits from range, roots, slows
    /// or stuns us, or caught a kite)' named none, L1Archer's ElfKnightSoul flight that died on foot, 22:43:11).</summary>
    public static string? KiteRefusal(AgentContext ctx, int mobId)
    {
        if (!HasKiteSkill(ctx)) return "no kite skill learned";
        if (ctx.World.Fight.NoKite(mobId)) return "it caught a kite";
        var rec = ctx.World.Economy.Mob(mobId);
        if (rec.Roots > 0) return $"its hits rooted us {rec.Roots} time(s)";
        if (rec.Slows > 0) return $"its hits slowed us {rec.Slows} time(s)";
        if (rec.DisabledShare > 0) return $"it stunned or feared us ({rec.DisabledShare:P0} of a fight)";
        var sr = ctx.Fact(mobId, MobFact.SpellReach);
        var re = ctx.Fact(mobId, MobFact.Reach);
        var reach = re.Samples > 0 ? re.Value : 0;
        if (sr.Samples > 0 && sr.Value > 0 && sr.Value > reach) return $"it hits from {sr.Value:0} u, beyond its {reach:0} u swing";
        return null;
    }

    /// <summary>Have we learned a kite skill: a damage skill the game casts on the move (ActiveSkill IsMovingSkill) that lands
    /// on an area (Area, TargetNumber over 1) - cast back at a train it keeps every chaser's damage going without a stop (the
    /// archer's Nature's Mist; the brain's caster.kiteSkill picks the same).</summary>
    public static bool HasKiteSkill(AgentContext ctx)
    {
        var book = ctx.World.Skills;
        if (ctx.KiteSkillVersion == book.Version) return ctx.KiteSkillHas;
        var has = false;
        foreach (var id in book.Learned)
            if (ctx.Data.Skill(id) is { IsMovingSkill: true, CastTimeMs: <= 0, Area: > 0, TargetNumber: > 1, EffectType: not 5 } s && (s.MaxWc > 0 || s.MaxMa > 0))
            { has = true; break; }
        ctx.KiteSkillVersion = book.Version; ctx.KiteSkillHas = has;
        return has;
    }
    private static (bool Stronger, double TtkS, double TtdS) OneOnOneNow(AgentContext ctx, int mobId, double sph)
    {
        var w = ctx.World;
        if (ctx.Data.Mob(mobId) is not { MaxHp: > 0 } mi || w.Self.MaxHp <= 0) return (false, -1, -1);
        // what we measured against this very type first: never beaten and it has killed us - it beats us, whatever the
        // estimate below says. NextA fought Robo 216 s over 6 tries, died 3 times and never killed it, while the estimate
        // (our average seconds per HP point, stones healing 116 HP/s against its 120) read it as beatable (EldCem02 09:41)
        var rec = w.Economy.Mob(mobId);
        // at this level only (a level-up asks again, as 'beyond us' does), and at least StrongerDeaths deaths there with no
        // kill: one death (a pack, a route) says nothing about the type alone, and a record from before deaths had levels
        // says nothing about this level - both wrote off L1Archer's quest mobs 22, 34, 4000 and 4002 at level 29 and left it
        // grinding at 0.1 exp/s past six quests (11:17-11:20)
        if (rec.ExpLevel == w.Self.Level && rec.LvKills == 0 && rec.LvDeaths >= StrongerDeaths)
            return (true, double.PositiveInfinity, -1);
        // ... and a type one of whose hits on us has been as big as our whole HP: it kills us from full in one, whatever the
        // race of averages below says. A GiantElvenTree's skill hit L1Cleric for 1,474 of its 1,474 HP as it left the fight
        // ('roots us ... leaving before it lands'), its third death in quest 200's area (EldFor01 22:54:09; 17:40, 19:12)
        if (w.Self.MaxHp > 0 && ctx.Knowledge.HitOn(mobId, w.Self.Name) is { Samples: > 0 } big && big.High >= w.Self.MaxHp)
            return (true, 0, 0);
        var hit = ctx.Hits.Of(ctx, mobId);
        var gap = ctx.Fact(mobId, MobFact.AttackInterval);
        // its hits measured and not its interval (it never swung at us twice in a row before we died or fled): the band's
        // measured interval stands in - unknown, the type read as 'not stronger', and NextA took the Giant Goblin King's own
        // quest at level 45 (8 hits of ~606 measured, 0 kills / 4 deaths at 44; EldGbl01 17:52)
        var ivMs = gap.Value > 0 ? gap.Value : IntervalPrior(ctx, mi.Level, mi.GradeType);
        if (sph <= 0) return (false, -1, -1);
        // ... and a type whose hits on us were never measured takes its level band's measured dps, of its grade where that
        // was measured (LevelPrior, as the fight's own plan does for an unmeasured attacker): read 'not stronger' until met,
        // PriDn01's D_KingCalls (lv 51, 8,285 HP, ~119 dps) priced NextA's quest-294 spot at 0.00 deaths, and it spent 30 min
        // fleeing them (20:35-21:07)
        var measured = hit.Samples > 0 && hit.Value > 0 && ivMs > 0;
        double ivS, dpsIn, priorVar = 0;
        // (at the pace they really hit us: CombatStats.IncomingPace)
        var inPace1 = Math.Max(0.1, w.Fight.IncomingPaceFactor);
        if (measured) { ivS = ivMs / 1000.0 / inPace1; dpsIn = hit.Value / ivS; }
        else
        {
            var (pd, pv) = LevelPrior(ctx, mi.Level, mi.GradeType, mobId);
            if (pd <= 0) return (false, -1, -1);
            ivS = (ivMs > 0 ? ivMs / 1000.0 : 1) / inPace1; dpsIn = pd * inPace1; priorVar = pv * inPace1;
        }
        // the abstates it puts on us (fear, stun): that share of the fight we deal nothing and use no stone, while it keeps
        // hitting (operator 2026-12-01). No kite or flight is credited either way: a boss often runs faster than we do
        var off = rec.DisabledShare;
        var ttk = sph * mi.MaxHp / (1 - off);
        // no kill yet: we fought it this long per try without bringing it down, so it takes at least that
        var tries = rec.Deaths + rec.Abandons;
        if (rec.Kills == 0 && tries > 0 && rec.FightMs > 0) ttk = Math.Max(ttk, rec.FightMs / 1000.0 / tries);
        // the time to die by the fight's own model (Decide's Damage, one attacker standing on us): its dps plus ConfidenceSd
        // of its hits' spread, against a soul stone every cooldown while the bag has them - each the stone's mean heal less
        // ConfidenceSd of its spread, each healing what is missing (below) - and our heal over time, less the share it keeps us
        // disabled. Stones as an endless rate at their mean read Q_GhostSlime (88 dps, 4.5k HP) as beatable for L1Archer
        // (804 HP: 60 HP/s of stones, 'ttd 28 s') while the fight backed off it at 'ttd 15.6 s' each time - the plan sent it
        // back three times and it died to it (EldCem01 19:30-19:38); NextA's Robo and WereBearFighter the same. One model
        // for both: the plan no longer picks what the fight then refuses.
        var sd = hit.Sd >= 0 ? hit.Sd : hit.Samples > 1 ? Math.Max(0, hit.High - hit.Value) : 0;
        var dpsVar = measured ? sd * sd / ivS : priorVar;
        var fs = w.Fight;
        var stones = w.Self.HpStones;
        var stoneHeal = stones > 0 && fs.StoneHeal.N > 0 ? Math.Max(0, fs.StoneHeal.Mean - ConfidenceSd * fs.StoneHeal.Sd) : 0;
        var gapS = fs.StoneGap > 0 ? fs.StoneGap / 1000.0 : 0;
        var hpEff = w.Self.MaxHp;
        var hot = fs.HotRate;
        // ... and our heal skills as we start a fight rested (full SP, every heal ready), like the full HP above: read at the
        // moment's SP and cooldowns, L1Sentinel3's quest-440 spot priced 1.00 deaths planned mid-fight (02:59:52) and 0.47
        // three minutes later at full SP (03:02:46) - the type's strength must not swing with the tick it is asked on
        var heals = HealSkills(ctx, rested: true);
        // the stones as the fight counts them (Decide): the ready one now, each next a cooldown later, each healing what is
        // missing when it lands - the ready one at our full HP heals nothing (it sat on top of the bar here too). Worked out
        // once, in time order, then summed per question.
        var stoneN = stoneHeal <= 0 ? 0 : gapS > 0 ? Math.Min(stones, StoneMemo) : 1;
        var stoneSum = t_stoneVal ??= new double[StoneMemo];   // (here: the running sum of the first i + 1 stones)
        {
            double st = 0;
            for (var i = 0; i < stoneN; i++)
            {
                var sAt = i * gapS;
                var missing = dpsIn * sAt - ((hot * sAt + Healed(heals, sAt)) * (1 - off) + st);
                st += Math.Min(stoneHeal, Math.Max(0, missing));
                stoneSum[i] = st;
            }
        }
        double Damage(double at)
        {
            // (the share it keeps us disabled comes off our heal casts, not the stones: a stun does not stop a stone)
            var healed = (hot * at + Healed(heals, at)) * (1 - off);
            if (stoneN > 0) healed += stoneSum[gapS > 0 ? (int)Math.Min(stoneN - 1, Math.Floor(at / gapS)) : 0];
            return dpsIn * at + ConfidenceSd * Math.Sqrt(dpsVar * at) - healed;
        }
        double ttd;
        if (Damage(EffectiveTtdMaxS) < hpEff) ttd = double.PositiveInfinity;
        else
        {
            // the first time the damage reaches our HP (the stones make it a saw-tooth, so scanned per stone gap before
            // bisecting the crossing)
            double lo = 0, hi = EffectiveTtdMaxS, step = gapS > 0 ? gapS : EffectiveTtdMaxS / 64;
            for (var at = step; at <= EffectiveTtdMaxS; at += step)
                if (Damage(at) >= hpEff || Damage(Math.Max(0, at - 1e-3)) >= hpEff) { hi = at; lo = at - step; break; }
            for (var it = 0; it < 30; it++) { var mid = (lo + hi) / 2; if (Damage(mid) >= hpEff) hi = mid; else lo = mid; }
            ttd = hi;
        }
        // one of its hits has taken our whole max HP (a killing hit is read as the HP it took): it kills us from full in one
        // hit, whatever its mean says. A WereBearFighter (mean 477, sd 252 over 94 hits) read '115 dps, ttd 6 s' while one
        // hit of 852 killed L1Cleric at 100 % twice in 10 min (EldGbl01 17:32:59, 17:41:34)
        if (hit.Samples >= HitModel.OwnMin && hit.High >= w.Self.MaxHp) return (true, ttk, Math.Min(ttd, ivS));
        return (ttk > ttd, ttk, ttd);
    }

    /// <summary>Decide for target h. <paramref name="swings"/>: this character auto-attacks between casts (melee).
    /// <paramref name="atContact"/>: as if we stood within reach already (no walk in) - the fight itself, wherever the
    /// target stands now.</summary>
    public static Plan Decide(AgentContext ctx, int h, bool swings, System.Text.StringBuilder? sequence = null, System.Text.StringBuilder? attackers = null, bool atContact = false, bool joiners = true,
        double fightX = double.NaN, double fightY = double.NaN)
    {
        var w = ctx.World; var d = ctx.Data; var f = w.Fight;
        var slot = w.Entities.SlotOf(h);
        if (slot < 0 || w.Entities.IsDead(slot)) return new(false, double.PositiveInfinity, double.PositiveInfinity, -1, 0, "no target", 0);
        double mobHp = w.Entities.Hp(slot);
        // the walk in, as the game client does it: an action out of its reach (skillable / attackable + slack) starts
        // after walking to that distance less one, at our run speed
        var (tx, ty) = w.Entities.Pos(slot, ctx.Now);
        var dist = atContact ? 0 : MoveController.Dist(w.Self.Pos.X, w.Self.Pos.Y, tx, ty);
        // on foot: the fight dismounts first. At the mount's 335 u/s NextA read 'ttk 0.4 s vs ttd 1.2 s' on a MasicStaff
        // still out of reach, committed, got off at 313 HP and died to its spell before a swing (EldCem01 16:08:11)
        var speed = Math.Max(1, w.Self.Mounted ? w.Self.FootRunSpeed : w.Self.RunSpeed);
        double Approach(double reachTo, double slack) => dist < reachTo + slack ? 0 : Math.Max(0, dist - (reachTo - 1)) / speed;
        if (mobHp <= 0) mobHp = d.Mob(w.Entities.MobId(slot))?.MaxHp ?? 0;

        // the prior scale for skills never measured: measured mean over data estimate, averaged over the measured skills
        double ratio = 0, sdFrac = 0; var rn = 0;
        foreach (var m in f.MeasuredSkills)
        {
            var est = Estimate(d, m); var (mean, sd, n) = f.Skill(m);
            if (est > 0 && n > 0) { ratio += mean / est; sdFrac += mean > 0 ? sd / mean : 0; rn++; }
        }
        if (rn > 0) { ratio /= rn; sdFrac /= rn; } else ratio = 1;

        // the equipped weapon (client data): the swing's prior before swings are measured, and the base a physical skill adds
        // to - a fighter's skills carry little damage of their own, they scale the weapon (without this a fresh fighter
        // saw "no damage source", pulled nothing, and so never measured anything: NextA hunted 30 min without one fight)
        var weapon = d.Item(w.Bag.Equipped(WeaponSlot(d, w)));
        var weaponDmg = weapon is null ? 0 : (weapon.MinWc + weapon.MaxWc) / 2.0;
        // ... and a spell's: the weapon's magic attack (a staff's MA), which a magic skill adds to as a physical one adds to
        // the weapon damage. Without it a mage whose spells were not measured yet - every host restart forgets them - read
        // its spells at the skill's own few points, refused every pull and so never measured again: L1Mage, which killed
        // Kebings in 1-7 s with 2-3 casts all night, read 'ttk inf' against a lone one after the restarts (06:52-07:22)
        var weaponMa = weapon is null ? 0 : (weapon.MinMa + weapon.MaxMa) / 2.0;
        var weaponIv = weapon is { AtkSpeed: > 0 } ? weapon.AtkSpeed : 0;

        // the cast queue
        Span<int> ids = stackalloc int[32]; Span<double> ready = stackalloc double[32]; Span<double> dmg = stackalloc double[32];
        // our damage at the pace our kills measured against the plans (CombatStats.KillPace: real / predicted time, our first
        // hit to the kill; 1 until measured)
        var pace = f.KillPaceFactor;
        var k = 0; var skillReach = double.PositiveInfinity;
        foreach (var id in w.Skills.Learned)
        {
            if (k >= ids.Length) break;
            if ((SkillTags.Of(d, id) & (int)SkillTag.Damage) == 0 || d.Skill(id) is not { } sk) continue;
            // a skill our weapon cannot use is no part of the plan (Slice and Dice with an axe opened every plan and was
            // refused, NextA 17:27)
            if (!GameRules.WeaponMeets(ctx, sk.DemandType)) continue;
            // nor a rank a stronger one of its group supersedes (CanUse refuses it: CombatController.Superseded) - L1Joker's
            // plans opened with Claw Lunge [01] after it learned [03], and the melee refused it each time (EldCem01 21:25)
            if (ctx.Combat.Superseded(ctx, id)) continue;
            var (mean, sd, n) = f.Skill(id);
            if (n == 0)
            {
                var est = Estimate(d, id) + (sk.MinMa + sk.MaxMa > 0 ? weaponMa : weaponDmg);   // the weapon's part: magic or physical
                mean = est * ratio; sd = mean * sdFrac;
            }
            // the margin is the fight's, as for swings (below): over the hits a kill takes the spread averages out, so each
            // cast gives away its mean's own spread (sd / root n), not a whole sd. A whole sd off every cast and the plan's
            // ttk ran 1.4-2.2x the fights won by every bot, casters too (first commit to the kill, solo wins 16:00-18:09:
            // NextA 1.48, L1Archer 1.96, L1Cleric 1.46, L1Joker 2.16, L1Mage 1.41) - and bots backed off fights they win
            var low = Math.Max(0, mean - ConfidenceSd * sd / Math.Sqrt(Math.Max(1, mobHp / Math.Max(1, mean))));
            // ... and the damage over time it leaves on its target, per cast as measured (CombatStats.DotOf / CastsOf)
            low += DotPerCast(ctx, sk);
            if (low <= 0) continue;
            ids[k] = id; dmg[k] = low / pace;
            // ready: its cooldown, the walk into its reach, and a target that spawned moments ago (skills wait out its guard)
            ready[k] = Math.Max(Math.Max(w.Skills.ReadyInMs(id, sk.DelayGroup, ctx.Now), GameRules.SpawnGuardLeftMs(ctx, slot)) / 1000.0,
                Approach(GameRules.Skillable(ctx, sk, slot), GameRules.ClientSlack));
            skillReach = Math.Min(skillReach, GameRules.Skillable(ctx, sk, slot));
            k++;
        }
        // swings: measured, else the weapon's data (its damage at its attack interval)
        double swingDmg = 0, swingIv = 0;
        // the margin is the fight's, not each swing's: n swings average out, so it is the mean's own spread (sd / root n), as
        // the damage taken counts it (Damage: the variance summed over the fight). Taken off every swing, L1Joker's measured
        // 48.7 +- 27.4 a hit every 0.83 +- 1.55 s (the interval holds every pause: casts, kiting, a target out of reach) read
        // as 21 every 2.4 s - ~9 dps against the ~58 it deals - and every pack at its level as lost: one fight in three fled,
        // each of its quests parked after three flights, grinding at 4 exp/s to 0 cen (EldCem01 21:00-00:47). n: the swings
        // the target takes by swings alone, the fewest any fight of it takes.
        if (swings && f.Swing.N > 0 && f.SwingInterval.N > 0)
        {
            var root = Math.Sqrt(Math.Max(1, mobHp / Math.Max(1, f.Swing.Mean)));
            swingDmg = Math.Max(0, f.Swing.Mean - ConfidenceSd * f.Swing.Sd / root);
            // ... and the interval at its mean: the sample holds every pause (casts, walks, kiting) - its mean already pays
            // for them, and its spread is the pauses' (L1Joker: 852 +- 1874 ms). A margin of that spread counted them twice:
            // 1.16 s a swing against the ~0.8 s on the wire, and the plan's ttk ran 1.4-2.2x the fights won (median over the
            // solo wins of NextA, L1Archer, L1Cleric, L1Joker since 16:00; L1Joker 'ttk 19.7 s', won in 13 s, 17:46:11)
            swingIv = f.SwingInterval.Mean / 1000.0;
        }
        else if (swings && weaponDmg > 0 && weaponIv > 0) { swingDmg = weaponDmg; swingIv = weaponIv / 1000.0; }
        swingDmg /= pace;
        var nextSwing = swingDmg > 0
            ? Math.Max(Math.Max(0, swingIv - Math.Max(0, ctx.Now - ctx.Combat.LastSwingAt) / 1000.0), Approach(GameRules.Attackable(ctx, slot), GameRules.SwingStartSlack))
            : double.PositiveInfinity;
        var spacing = f.CastSpacing > 0 ? f.CastSpacing / 1000.0 : 0;
        // a cast in flight holds the next one by the spacing, and its motion (until its hit lands) by what is left of it
        var castFree = Math.Max(ctx.Combat.Casting(ctx.Now) ? spacing : 0.0, ctx.Combat.MotionLeftMs(ctx.Now) / 1000.0);

        // where we fight from: here when the target is in reach already, else at our reach from it on the way in - the swing's
        // for a melee or bow (attackable), the shortest damage skill's for a caster. A joiner is one whose sight covers that
        // spot: an archer shooting from 300 u is not seen by the target's neighbours, a melee beside it is. Judged at the
        // target's own spot, L1Archer saw every JokeKebing of RouCos03's camp 'joined' by its Kebings and TombRaiders and
        // pulled nothing for 8 min (22:17-22:25)
        var engage = swings && swingDmg > 0 ? GameRules.Attackable(ctx, slot) : !double.IsPositiveInfinity(skillReach) ? skillReach : GameRules.Attackable(ctx, slot);
        double fx = w.Self.Pos.X, fy = w.Self.Pos.Y;
        var realDist = MoveController.Dist(w.Self.Pos.X, w.Self.Pos.Y, tx, ty);   // (at contact too: where we would stand)
        if (realDist > engage && realDist > 0) { fx = tx + (w.Self.Pos.X - tx) * engage / realDist; fy = ty + (w.Self.Pos.Y - ty) * engage / realDist; }
        // ... or a spot given (a pull point: the target comes to us there - threat.pullPoint): who joins and when each
        // attacker arrives are judged from it. Judged where we stood, every SubFox of quest 263's spot read 'Fox joins,
        // SubFox joins, MasicStaff joins' and none was pulled, though the edge of its sight lay clear of them (L1Joker,
        // EldCem01 10:11-10:12)
        if (!double.IsNaN(fightX) && !double.IsNaN(fightY)) { fx = fightX; fy = fightY; }

        // time to die first: it bounds the simulation
        Span<int> pSlot = stackalloc int[MaxPack]; Span<double> pDps = stackalloc double[MaxPack], pVar = stackalloc double[MaxPack], pDelay = stackalloc double[MaxPack];
        var (ttd, unknown) = TimeToDie(ctx, slot, attackers, pSlot, pDps, pVar, pDelay, out var pn, out var restDps, out var restVar, out var hpEff, joiners ? fx : double.PositiveInfinity, fy);
        // each attacker hits from when it can reach the spot we fight from: a melee mob 400 u off runs there first (its
        // run speed, MobInfo; its reach, learned) - from t 0 a caster's every pull read as if the mob stood on it: L1Mage
        // (lv 20, 312 HP) refused every lone Kebing at 'ttk 14.7 s vs ttd 11.3 s' from 400 u (RouVal01 23:13-23:22)
        Span<double> pStart = stackalloc double[MaxPack];
        for (var i = 0; i < pn; i++)
        {
            var ms = pSlot[i];
            var (mx, my) = w.Entities.Pos(ms, ctx.Now);
            var gap = MoveController.Dist(mx, my, fx, fy) - MobSight.Reach(ctx, w.Entities.MobId(ms)) - GameRules.PlayerBody;
            var v = d.Mob(w.Entities.MobId(ms)) is { RunSpeed: > 0 } mi ? mi.RunSpeed : 0;
            pStart[i] = (gap > 0 && v > 0 ? gap / v : 0) + pDelay[i];   // (+ a walker's time to walk into sight)
        }
        // each measured attacker's hits as hits, not as a rate: its mean hit every attack interval from its first, which is
        // when the one it began at us lands plus an interval (a spell in the air is in hpEff already), one interval after
        // its last hit on us, else as it reaches us - one that has not struck yet strikes on arrival. As a rate the opening
        // volley read as a trickle: NextA under two GoblinMages and two GoblinCaptains (~300 dps) read 'ttd 9.9 s' and lost
        // 811 HP in 0.5 s to hits of 391, 230 and 190 - dead 3.1 s later (EldGbl01 07:15:37-41). Unmeasured ones keep the
        // rate (their prior).
        Span<double> pHit = stackalloc double[MaxPack], pIv = stackalloc double[MaxPack], pFirst = stackalloc double[MaxPack];
        for (var i = 0; i < pn; i++)
        {
            var ms = pSlot[i]; var id = w.Entities.MobId(ms);
            var hitI = ctx.Hits.Of(ctx, id); var ivI = ctx.Fact(id, MobFact.AttackInterval);
            if (hitI.Samples == 0 || ivI.Samples == 0 || ivI.Value <= 0 || pDps[i] <= 0) { pHit[i] = 0; pIv[i] = 0; pFirst[i] = 0; continue; }
            pHit[i] = hitI.Value; pIv[i] = ivI.Value / 1000.0 / Math.Max(0.1, w.Fight.IncomingPaceFactor);
            var firstHit = pStart[i];
            var last = w.Entities.LastHitUsAt(ms);
            if (last >= 0 && ctx.Now - last < ivI.Value) firstHit = Math.Max(firstHit, (last + ivI.Value - ctx.Now) / 1000.0);
            var cast = w.Entities.SkillAtUsStartedAt(ms);
            if (cast >= 0 && cast > last && ctx.Now - cast < ivI.Value) firstHit = Math.Max(firstHit, (cast + ivI.Value - ctx.Now) / 1000.0);
            pFirst[i] = firstHit;
        }

        // the fight is won when everything on us (and what joins it) is dead, not the target alone: NextA committed on a
        // Ghost at 'ttk 10.0 s vs ttd 10.0 s' with a Fox and two Ghosts joining, killed it in 18 s on two stones and its
        // last potion, and the three left killed it (EldGbl02 22:10:54-22:11:23). The target dies first, then the rest in
        // the order that takes their damage off us soonest (dps per HP), and what hits us falls as each one dies
        Span<int> order = stackalloc int[MaxPack]; Span<double> pHp = stackalloc double[MaxPack], pDead = stackalloc double[MaxPack];
        var on = 0;
        for (var i = 0; i < pn; i++)
        {
            var hpI = pSlot[i] == slot ? mobHp : Math.Max(1, w.Entities.Hp(pSlot[i]) > 0 ? w.Entities.Hp(pSlot[i]) : d.Mob(w.Entities.MobId(pSlot[i]))?.MaxHp ?? 1);
            pHp[i] = hpI; pDead[i] = double.PositiveInfinity; order[on++] = i;
        }
        // what is left of each (an area skill takes it off the rest of the pack as well as the target)
        Span<double> rem = stackalloc double[MaxPack];
        for (var i = 0; i < pn; i++) rem[i] = pHp[i];
        // target first, the rest by dps / hp (an insertion sort: a pack is a handful)
        for (var a = 0; a < on; a++)
            for (var b2 = a + 1; b2 < on; b2++)
            {
                int ia = order[a], ib = order[b2];
                var aFirst = pSlot[ia] == slot ? 2 : pDps[ia] / pHp[ia];
                var bFirst = pSlot[ib] == slot ? 2 : pDps[ib] / pHp[ib];
                if (pSlot[ib] == slot || (pSlot[ia] != slot && bFirst > aFirst)) { order[a] = ib; order[b2] = ia; }
            }
        // the stuns the plan lands: two windows per attacker (a 14-20 s cooldown fits two in any fight it plans), during which
        // it deals nothing. Devastate's (8 s on up to 10 round its target) was in NextA's plan and still every joiner's dps
        // counted through it: 'BACK OFF (the rest of the pack kills us): ttk 3.5 s vs ttd 11.5 s' on Goblin Camp's packs
        // (EldGbl01 16:14:34; operator: those quests are easily doable for it)
        // (sw: per attacker i, [4i] [4i+1] the latest window's from / to, [4i+2] [4i+3] the one before)
        Span<double> sw = stackalloc double[4 * MaxPack];
        sw.Fill(-1);
        // what heals us while the fight runs, as the one-on-one judgement counts it (OneOnOneNow): a soul stone every
        // cooldown while the bag has them (the ready one first: Damage below) and our heal over time, less the share of a
        // fight the target's type keeps us disabled. Only the ready stone counted: NextA backed off a GoblinMage with one
        // WereBear joining at 'ttk 7.3 s vs ttd 28.6 s' with 200+ stones in the bag - a 28 s fight takes four (EldGbl01
        // 16:36:36); L1Sentinel's Lifeline was never counted in a pull
        var fs = w.Fight;
        var stoneHeal = fs.StoneHeal.N > 0 ? Math.Max(0, fs.StoneHeal.Mean - ConfidenceSd * fs.StoneHeal.Sd) : 0;
        var gapS = fs.StoneGap > 0 ? fs.StoneGap / 1000.0 : 0;
        var readyNow = w.Self.HpStones > 0 && fs.StoneHeal.N > 0 && (fs.LastStoneAt < 0 || fs.StoneGap < 0 || ctx.Now - fs.LastStoneAt >= fs.StoneGap);
        var laterStones = w.Self.HpStones - (readyNow ? 1 : 0);
        var nextStoneAt = readyNow ? gapS : fs.LastStoneAt < 0 ? 0 : Math.Max(0, gapS - (ctx.Now - fs.LastStoneAt) / 1000.0);
        // ... by the type in the pack that keeps us disabled longest, not the target's alone: the stun that killed NextA came
        // with a LightingViVi's swing while it fought beside it (EldPri01 02:53:21)
        var disabled = w.Economy.Mob(w.Entities.MobId(slot)).DisabledShare;
        for (var i = 0; i < pn; i++) disabled = Math.Max(disabled, w.Economy.Mob(w.Entities.MobId(pSlot[i])).DisabledShare);
        var healOff = 1 - disabled;
        // ... the heal over time only for what is left of one running on us now (HotLeftS): credited for the whole fight it
        // turned L1Sentinel's pull of a Pinky with five Pixies joining (~470 dps) into a COMMIT - the real fight took 1655 -> 88
        // HP in 6 s on one stone (Linkfield02 17:32:09-15, dead in the flight)
        var hotS = HotLeftS(ctx);
        var heals = HealSkills(ctx);
        // ... and the heal over time the brain keeps running once the fight takes us under its line (survive.hotDue: in a fight
        // below HEALED_AT, renewed as it ends, CombatStats.HotLinePct): from the moment our HP crosses it at the fight's total
        // dps (or the running one ends), for as many casts as our SP pays, each its measured length, at its cooldown's share
        // when that is longer than the state. Counted for the running one alone, L1Cleric fled fights it won with its HP flat -
        // Restore (5 s cooldown, a 15 s state) healed ~2,660 HP in 130 s - at 'ttd 4.9 s' (Urg 06:47:36). (Not for the whole
        // fight from 0: that turned L1Sentinel's Pinky with five Pixies into a COMMIT, 17:32.)
        double hotFrom = double.PositiveInfinity, hotUntil = 0, hotShare = 0;
        if (fs.HotLinePct > 0 && fs.HotRate > 0 && fs.HotMeanMs > 0 && HotSkill(ctx) is { } hs)
        {
            var len = fs.HotMeanMs / 1000.0;
            var dpsTot = restDps; for (var i = 0; i < pn; i++) dpsTot += pDps[i];
            var above = w.Self.Hp - fs.HotLinePct / 100.0 * w.Self.MaxHp;
            var cross = above <= 0 ? 0 : dpsTot > 0 ? above / dpsTot : double.PositiveInfinity;
            hotFrom = Math.Max(hotS, Math.Max(cross, hs.ReadyS));
            var casts = hs.Sp > 0 ? Math.Floor(w.Self.Sp / hs.Sp) : 1000;
            hotShare = hs.CdS <= len ? 1 : len / hs.CdS;
            hotUntil = hotFrom + casts * Math.Max(len, hs.CdS);
        }
        double OtherHealed(double at) => fs.HotRate * (Math.Min(at, hotS) + hotShare * Math.Max(0, Math.Min(at, hotUntil) - hotFrom)) + Burst.Healed(heals, at);
        // the stones as the bot uses them under a pack that kills it within a cooldown (survive.needHeal): the ready one now,
        // each next one as its cooldown ends - and each heals only what is missing when it lands (HP stops at its max). Counted
        // as a bank, the ready stone sat on top of a full bar while the next came a cooldown from now: L1Sentinel3 (1858 HP,
        // stones of 1401 every 7 s) read 'COMMIT ... ttd inf' under three Greenkys and a Lips at full HP, got off for it, and
        // 1.7 s and one stone later read 'ttd 2.9 s' - it fled on foot and died (EldFor01 05:19:24-38)
        var hpBase = hpEff - (readyNow ? stoneHeal : 0);   // (TimeToDie put the ready stone on top of our HP: here it is a stone)
        var stoneN = stoneHeal <= 0 ? 0 : (readyNow ? 1 : 0) + (gapS > 0 ? Math.Max(0, laterStones) : 0);
        var maxHp = w.Self.MaxHp;
        var stoneVal = t_stoneVal ??= new double[StoneMemo];
        // the stun window (operator 2026-12-03: 'window everywhere'): the longest single stun a type of the pack has put on
        // us, from each stunner the fight leaves free to land it - not one our own plan stuns (a fighter's Devastate holds
        // it: worked out once the simulation has its windows, below), not one a ranged character outruns from beyond its reach
        // (it never comes close enough to land it)
        double stunL = 0, stunLiveUntil = 0;
        var footSpeed = Math.Max(1, w.Self.Mounted ? w.Self.FootRunSpeed : w.Self.RunSpeed);
        void StunWindow(Span<int> slots, Span<double> stunWin, Span<double> dead, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var mid = w.Entities.MobId(slots[i]);
                var md = w.Economy.Mob(mid).MaxDisableMs / 1000.0;
                if (md <= 0 || stunWin[4 * i + 1] > stunWin[4 * i]) continue;
                var mv = d.Mob(mid) is { RunSpeed: > 0 } mi2 ? mi2.RunSpeed : 0;
                if (mv > 0 && mv / footSpeed < MobSight.OutrunRatio && engage > MobSight.Reach(ctx, mid) + GameRules.PlayerBody) continue;
                if (md > stunL) stunL = md;
                stunLiveUntil = Math.Max(stunLiveUntil, double.IsPositiveInfinity(dead[i]) ? EffectiveTtdMaxS : dead[i]);
            }
        }
        var stonesKnown = 0;   // (each stone's heal worked out once: the world before it is settled by then - see Damage)
        double StoneAt(int i) => readyNow ? (i == 0 ? 0 : nextStoneAt + (i - 1) * gapS) : nextStoneAt + i * gapS;
        double Damage(double at, Span<double> dps, Span<double> var, Span<double> dead, Span<double> start, int count, Span<double> win,
            Span<double> hit, Span<double> iv, Span<double> first)
        {
            var raw = Raw(at, dps, var, dead, start, count, win, hit, iv, first, out var v);
            return raw - OtherHealed(at) * healOff - StonesBy(at, dps, var, dead, start, count, win, hit, iv, first) + ConfidenceSd * Math.Sqrt(Math.Max(0, v));
        }
        // the damage by 'at' when a stun held us for the stunL seconds before it: no heal cast (and no potion) from at - stunL
        // on, and none of our damage - each mob alive then dies that much later. Stones still land (a stun does not stop
        // them) and a heal over time already on us keeps healing (operator 2026-12-03)
        double StunDamage(double at, Span<double> dps, Span<double> var, Span<double> dead, Span<double> start, int count, Span<double> win,
            Span<double> hit, Span<double> iv, Span<double> first)
        {
            var from = Math.Max(0, at - stunL);
            Span<double> later = stackalloc double[MaxPack];
            for (var i = 0; i < count; i++) later[i] = dead[i] > from ? dead[i] + (at - from) : dead[i];
            var raw = Raw(at, dps, var, later, start, count, win, hit, iv, first, out var v);
            var cast = fs.HotRate * Math.Min(at, hotS) + Burst.Healed(heals, from);
            return raw - cast - StonesBy(at, dps, var, dead, start, count, win, hit, iv, first) + ConfidenceSd * Math.Sqrt(Math.Max(0, v));
        }
        // the stones landed by 'at'
        double StonesBy(double at, Span<double> dps, Span<double> var, Span<double> dead, Span<double> start, int count, Span<double> win,
            Span<double> hit, Span<double> iv, Span<double> first)
        {
            // the stones landed by 'at', each its heal capped at what was missing then (asked in time order by the simulation,
            // so the deaths and stuns before a stone are final when its heal is worked out)
            double stones = 0;
            for (var i = 0; i < stoneN; i++)
            {
                var sAt = StoneAt(i);
                if (sAt > at) break;
                if (i >= stoneVal.Length) { stones += stoneHeal; continue; }
                if (i >= stonesKnown)
                {
                    var missing = maxHp > 0
                        ? maxHp - (hpBase - Raw(sAt, dps, var, dead, start, count, win, hit, iv, first, out _) + OtherHealed(sAt) * healOff + stones)
                        : stoneHeal;
                    stoneVal[i] = Math.Min(stoneHeal, Math.Max(0, missing));
                    stonesKnown = i + 1;
                }
                stones += stoneVal[i];
            }
            return stones;
        }
        // the damage that reaches us by 'at' (its mean, no heal), and its variance
        double Raw(double at, Span<double> dps, Span<double> var, Span<double> dead, Span<double> start, int count, Span<double> win,
            Span<double> hit, Span<double> iv, Span<double> first, out double v)
        {
            double sum = restDps * at; v = restVar * at;
            for (var i = 0; i < count; i++)
            {
                var from = start[i]; var to = Math.Min(at, dead[i]);
                var tt = Math.Max(0, to - from);
                if (tt > 0 && win[4 * i + 1] > win[4 * i]) tt -= Math.Max(0, Math.Min(to, win[4 * i + 1]) - Math.Max(from, win[4 * i]));
                if (tt > 0 && win[4 * i + 3] > win[4 * i + 2]) tt -= Math.Max(0, Math.Min(to, win[4 * i + 3]) - Math.Max(from, win[4 * i + 2]));
                tt = Math.Max(0, tt);
                v += var[i] * tt;
                if (hit[i] > 0 && iv[i] > 0)
                {
                    // its hits that land by 'at' and before it dies (not at the moment it dies), less those inside the stun
                    // windows we land on it (asked only when there is one: this runs hundreds of times a decision, and three
                    // calls each made the burst 2.5x slower - 0.26 -> 0.64 ms on a six-mob pack - and NextA's combat layer
                    // overran its 2 ms budget and halted among EldPri01's packs, 10:44:36)
                    var f0 = Math.Max(first[i], from);
                    var end = dead[i] <= at ? dead[i] - 1e-6 : at;
                    if (end >= f0)
                    {
                        var n = (int)((end - f0) / iv[i] + 1e-9) + 1;
                        if (win[4 * i + 1] > win[4 * i]) n -= HitsIn(f0, iv[i], win[4 * i], Math.Min(end, win[4 * i + 1]));
                        if (win[4 * i + 3] > win[4 * i + 2]) n -= HitsIn(f0, iv[i], win[4 * i + 2], Math.Min(end, win[4 * i + 3]));
                        if (n > 0) sum += hit[i] * n;
                    }
                }
                else sum += dps[i] * tt;
            }
            return sum;
        }

        // (the model's own inputs first: the target's HP and the swing's credited damage and interval)
        sequence?.Append(" [hp ").Append(mobHp.ToString("0")).Append(", swing ").Append(swingDmg.ToString("0")).Append(" every ")
            .Append(swingIv.ToString("0.00")).Append(" s, kill pace x").Append(pace.ToString("0.00")).Append(" over ").Append(f.KillPace.N)
            .Append(", incoming x").Append(f.IncomingPaceFactor.ToString("0.00")).Append(" over ").Append(f.IncomingPace.N).Append(']');
        double t = 0, left = on > 0 ? pHp[order[0]] : mobHp, sp = w.Self.Sp; var steps = 0; var first = -1; var killedAt = double.PositiveInfinity;
        var firstDmgAt = double.NaN;
        var cur = 0; var allDeadAt = double.PositiveInfinity;
        while (left > 0 && steps < MaxSteps)
        {
            // the soonest action: a skill (ready, SP, the previous cast finished) or a swing
            var best = -1; var bestAt = double.PositiveInfinity;
            for (var i = 0; i < k; i++)
            {
                if (d.Skill(ids[i]) is not { } sk || sk.Sp > sp) continue;
                var at = Math.Max(ready[i], castFree);
                // the soonest; at the same moment the harder hitter (ranks of one skill share a group: the higher rank)
                if (at < bestAt || (at == bestAt && best >= 0 && dmg[i] > dmg[best])) { bestAt = at; best = i; }
            }
            if (best < 0 && double.IsPositiveInfinity(nextSwing)) break;
            if (nextSwing <= bestAt)
            {
                t = nextSwing; left -= swingDmg; nextSwing += swingIv; steps++;
                if (double.IsNaN(firstDmgAt)) firstDmgAt = t;
                sequence?.Append(" swing@").Append(t.ToString("0.0"));
            }
            else
            {
                var sk = d.Skill(ids[best])!;
                // the damage lands when the cast completes and its motion reaches the hit (measured start-to-hit: Devastate's
                // ~1 s), and the next cast waits for that hit as the real client does (CombatController's motion)
                var hit = Math.Max(sk.CastTimeMs, ctx.Combat.HitDelayMs(ids[best])) / 1000.0;
                t = bestAt + hit;
                left -= dmg[best]; sp -= sk.Sp; steps++;
                if (double.IsNaN(firstDmgAt)) firstDmgAt = t;
                // an area skill (ActiveSkill Area, TargetNumber) lands on the rest of the pack on us too, each its measured hit:
                // killed one at a time, L1Mage (lv 44) backed off three or four lv-34-38 Ghosts / OldFoxes / BabyWereBears it
                // takes with Magic Burst (300 u, 10 targets) - 'BACK OFF (the rest of the pack kills us): ttk 0.2 s vs ttd 5.5 s'
                // - and found no grind it would fight, 15 min without exp (EldCem02 11:31)
                if (sk.Area > 0 && on > 1)
                {
                    var cap = Math.Max(1, sk.TargetNumber) - 1;
                    for (var o = cur + 1; o < on && cap > 0; o++)
                    {
                        var i = order[o];
                        if (pDead[i] <= t || pStart[i] > t) continue;
                        rem[i] -= dmg[best]; cap--;
                    }
                }
                var cdMs = sk.CooldownMs(w.Skills.Empower(ids[best]).Cd);   // the empowered cooldown, as the use records it
                ready[best] = bestAt + cdMs / 1000.0;
                // the group's cooldown holds every skill of the group (the ranks of a skill share one)
                if (sk.DelayGroup > 0)
                    for (var j = 0; j < k; j++)
                        if (j != best && d.Skill(ids[j]) is { } sj && sj.DelayGroup == sk.DelayGroup)
                            ready[j] = Math.Max(ready[j], bestAt + cdMs / 1000.0);
                castFree = bestAt + Math.Max(hit, spacing);
                // a certain stun (client data: its state a no-act one, 100 % to land) silences its target and, with an Area,
                // the pack already on us round it, up to its TargetNumber, for its keep time and the empowered extra
                if (sk.StunKeepMs > 0 && sk.StunChance >= 1)
                {
                    var keep = sk.StunMs(w.Skills.Empower(ids[best]).Dur) / 1000.0;
                    var cap = Math.Max(1, sk.TargetNumber); var hitN = 0;
                    for (var o = 0; o < on && hitN < cap; o++)
                    {
                        var i = order[o];
                        if (pDead[i] <= t || (pSlot[i] != slot && (sk.Area <= 0 || pStart[i] > t))) continue;
                        if (sw[4 * i + 1] <= t) { sw[4 * i + 2] = sw[4 * i]; sw[4 * i + 3] = sw[4 * i + 1]; sw[4 * i] = t; sw[4 * i + 1] = t + keep; }
                        else sw[4 * i + 1] = Math.Max(sw[4 * i + 1], t + keep);
                        hitN++;
                    }
                }
                if (first < 0) first = ids[best];
                // (with the damage credited: which part of a plan runs low shows here - L1Joker's D_Spider read 31.6 s where its
                // fights take ~9.7 s, the skills credited near nothing while they did ~2800 of its ~4200 HP, 00:20:35)
                sequence?.Append(' ').Append(sk.Name).Append('@').Append(t.ToString("0.0")).Append('=').Append(dmg[best].ToString("0"));
            }
            if (left <= 0)
            {
                // the next of the pack (they stand on us: no walk) - and past any the area hits have killed already
                while (true)
                {
                    if (cur < on) pDead[order[cur]] = t;
                    if (cur == 0) killedAt = t;
                    cur++;
                    if (cur >= on) { allDeadAt = t; break; }
                    left = rem[order[cur]];
                    if (left > 0) break;
                }
                if (cur >= on) break;
            }
            if (Damage(t, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst) >= hpBase) break;   // dead by now: the answer is already no
        }
        if (on == 0 && left <= 0) allDeadAt = killedAt;
        // the step cap ran out with the pack still up and the damage not yet over our HP: the rest of it at the rate we dealt
        // damage so far, in the order the fight takes them. Left unanswered it read 'BACK OFF (the rest of the pack kills
        // us): ttk 2.7 s vs ttd 103.6 s' - NextA fled a SeniorTorturer and three at 100 % HP and came back to kill two of
        // them one at a time (EldPri01 14:56:26-55); 256 actions are ~100 s of a fast attacker's swings and skills
        if (steps >= MaxSteps && double.IsPositiveInfinity(allDeadAt) && t > 0 && on > 0 && cur < on
            && Damage(t, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst) < hpBase)
        {
            double dealt = pHp[order[cur]] - left;
            for (var c = 0; c < cur; c++) dealt += pHp[order[c]];
            var rate = dealt / t;
            if (rate > 0)
            {
                var tt = t + Math.Max(0, left) / rate;
                pDead[order[cur]] = tt;
                if (cur == 0) killedAt = tt;
                for (var c = cur + 1; c < on; c++) { tt += pHp[order[c]] / rate; pDead[order[c]] = tt; }
                allDeadAt = tt;
            }
        }
        StunWindow(pSlot, sw, pDead, pn);
        var commit = !double.IsPositiveInfinity(allDeadAt) && Damage(allDeadAt, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst) < hpBase;
        // ... and the fight must outlast one stun of the longest any stunner of the pack has held us: StunDamage at every moment
        // a stunner still lives (and the stun after it), just before each stone and on a grid. Averaged as a share of the
        // healing, 3-4 mobs round a stunner read 'COMMIT' and a 6 s StaMob3Stun killed through it - L1Sentinel3 among Greenkys
        // (EldFor01 05:19), L1Cleric among LightingViVis (EldPri01 / EldPri02 07:29, 07:43). (A stun stops our heal casts,
        // potions and damage, not the stones.)
        var stunDeath = StunWindowDeath(commit ? allDeadAt : EffectiveTtdMaxS, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst);
        var stunned = commit && stunDeath >= 0;
        if (stunned) commit = false;
        var why = commit ? "we kill first"
            : stunned ? $"a {stunL:0.#} s stun among them kills us"
            : k == 0 && swingDmg <= 0 ? "no damage source"
            : !double.IsPositiveInfinity(killedAt) && on > 1 ? "the rest of the pack kills us"
            : left > 0 && Damage(t, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst) < hpBase ? "runs out of SP / actions"
            : "it kills us first";
        // the time to die the decision used (the damage with each attacker's run-in and its death), not the all-at-once
        // rate: a 'COMMIT: ttk 10.2 s vs ttd 7.0 s' line read as a contradiction (L1Mage 23:27:57). The FIRST time the damage
        // reaches our HP: each stone that lands takes a step off it (a saw-tooth whose peaks sit just before the stones), so
        // bisected over the whole span it found a late crossing - L1Joker's pack read 'BACK OFF ... ttd 485.1 s' where the
        // simulation saw it dead at 28 s (EldCem01 00:40:01). Scanned on a grid and just before each stone, then bisected
        // inside the first step that crosses.
        double lo = 0, hi = double.PositiveInfinity;
        {
            double prev = 0, grid = TtdGridS;
            var landS = stoneHeal > 0 && gapS > 0 && laterStones > 0 ? nextStoneAt : double.PositiveInfinity;
            var landsLeft = laterStones;
            while (true)
            {
                double probe;
                if (landS <= grid) { probe = Math.Max(prev, landS - 1e-3); landS = --landsLeft > 0 ? landS + gapS : double.PositiveInfinity; }
                // (the step grows with the time scanned, TtdGridGrowth of it: the first crossing matters to the second early on,
                // and a pack that never kills us was probed 1,200 times out to EffectiveTtdMaxS - 875 damage lines a decision,
                // 0.53 ms on six mobs, and NextA's combat layer overran its budget and halted, EldPri01 10:44:36. Between two
                // stone landings the damage only rises, so a crossing inside a longer step is still found and bisected)
                else { probe = grid; grid += Math.Max(TtdGridS, grid * TtdGridGrowth); }
                probe = Math.Min(probe, EffectiveTtdMaxS);
                if (Damage(probe, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst) >= hpBase) { lo = prev; hi = probe; break; }
                if (probe >= EffectiveTtdMaxS) break;
                prev = probe;
            }
            if (!double.IsPositiveInfinity(hi))
                for (var it = 0; it < 30; it++) { var mid = (lo + hi) / 2; if (Damage(mid, pDps, pVar, pDead, pStart, pn, sw, pHit, pIv, pFirst) >= hpBase) hi = mid; else lo = mid; }
        }
        // (a stun that kills sooner sets the time to die: the flee's question as well - 'window everywhere')
        if (stunDeath >= 0 && stunDeath < hi) hi = stunDeath;
        // the prediction the plan's pace is measured on (its unscaled time from our first hit to the kill: CombatStats.KillPace),
        // whatever the decision: the time to kill does not depend on it, and a fight backed off and won anyway is the one the
        // pace most needs - L1Joker committed once in 19 decisions (it would have reached 10 samples in hours) and backed off
        // a KingCall predicted at 7.2 s that it then killed in 3 s (EldPri02 14:55:22)
        if (!double.IsPositiveInfinity(killedAt) && !double.IsNaN(firstDmgAt) && killedAt > firstDmgAt)
            w.Entities.PredictKill(slot, (killedAt - firstDmgAt) / pace);
        return new(commit, killedAt, hi, first, steps, why, unknown, allDeadAt);

        // the first moment a stun window kills us (-1 none) up to 'until' and while a counted stunner lives
        double StunWindowDeath(double until, Span<double> dps, Span<double> var, Span<double> dead, Span<double> start, int count, Span<double> win,
            Span<double> hit, Span<double> iv, Span<double> first)
        {
            if (stunL <= 0) return -1;
            var end = Math.Min(until, stunLiveUntil + stunL);
            double prev = 0, grid = TtdGridS;
            var landS = stoneHeal > 0 && gapS > 0 && laterStones > 0 ? nextStoneAt : double.PositiveInfinity;
            var landsLeft = laterStones;
            while (true)
            {
                double probe;
                // (just before a stone lands, plus the window: the stone it froze is the one that was about to save us)
                if (landS + stunL <= grid) { probe = Math.Max(prev, landS + stunL - 1e-3); landS = --landsLeft > 0 ? landS + gapS : double.PositiveInfinity; }
                else { probe = grid; grid += Math.Max(TtdGridS, grid * TtdGridGrowth); }
                probe = Math.Min(probe, end);
                if (StunDamage(probe, dps, var, dead, start, count, win, hit, iv, first) >= hpBase) return probe;
                if (probe >= end) return -1;
                prev = probe;
            }
        }
    }

    /// <summary>One heal skill of ours as a decision counts it: ready in (s), cooldown (s), HP a cast (mean, spread), and the
    /// casts our SP pays for.</summary>
    public readonly record struct HealSkill(double Ready, double Cd, double Mean, double Sd, int MaxCasts);

    /// <summary>Our heal skills for one decision: each learned skill whose heal is measured (CombatStats.Heal), else - a heal
    /// skill (EffectType 5) never measured yet - the client data's heal amount (ActiveSkill SpecialIndexA = SS_HEALAMOUNT,
    /// 1 in the client's SkillSpecial enum; SpecialValueA the HP). A heal is learned only when cast, and L1Cleric backed off
    /// its MasicStaffs at full HP, so none was ever measured (EldCem01 04:29-04:30). Casts are capped by our SP now.</summary>
    /// <param name="rested">As at the start of a rested fight - full SP, every heal ready (the one-on-one judgement of a
    /// type) - instead of the moment's SP and cooldowns (the fight's own plan).</param>
    /// <summary>Our heal-over-time skill (a HEAL skill landing a heal-over-time state, ClientData.IsHotState), its SP, its
    /// cooldown and when it is ready (s); null none learned. The highest rank learned.</summary>
    internal static (double Sp, double CdS, double ReadyS)? HotSkill(AgentContext ctx)
    {
        if (ctx.Data is not ClientData cd) return null;
        var w = ctx.World;
        (double, double, double)? best = null; var bestStep = -1;
        foreach (var id in w.Skills.Learned)
        {
            if (cd.Skill(id) is not { } sk || (SkillTags.Of(cd, id) & (int)SkillTag.Heal) == 0) continue;
            if (sk.StaNameA is not { Length: > 0 } n || n == "-" || cd.StateIndexByName(n) is not (>= 0 and var ix) || !cd.IsHotState(ix)) continue;
            if (sk.Step <= bestStep) continue;
            bestStep = sk.Step;
            best = (sk.Sp, sk.CooldownMs(w.Skills.Empower(id).Cd) / 1000.0, w.Skills.ReadyInMs(id, sk.DelayGroup, ctx.Now) / 1000.0);
        }
        return best;
    }
    public static HealSkill[] HealSkills(AgentContext ctx, bool rested = false)
    {
        var w = ctx.World; var f = w.Fight;
        List<HealSkill>? list = null;
        foreach (var id in w.Skills.Learned)
        {
            if (ctx.Data.Skill(id) is not { } sk) continue;
            var (mean, sd, n) = f.Heal(id);
            // (no prior from the data's heal amount: counted at every cooldown from now it out-healed a pack on paper - 610 HP
            // every 3 s against ~220 dps read 'COMMIT ... ttd inf' and L1Cleric died 1.5 s later, its HP 75 % -> 9 % in 0.8 s
            // between two heal chances (EldCem01 05:19:09-10); 5 deaths in the 35 min with it against 2 in the 50 before. The bot
            // heals below its heal line, not on cooldown, and spikes skip the chance - the model must follow that first)
            if (n <= 0) continue;
            if (mean <= 0) continue;
            var cd = sk.CooldownMs(w.Skills.Empower(id).Cd) / 1000.0;
            if (cd <= 0) continue;
            // (not a rank a stronger one of its group supersedes: the brain casts the stronger - as the damage plan skips them)
            if (ctx.Combat.Superseded(ctx, id)) continue;
            // ... at the cadence we really cast it (CombatStats.SelfCastGapS), not every cooldown
            var gap = f.SelfCastGapS(id);
            if (gap > cd) cd = gap;
            var maxCasts = sk.Sp > 0 ? (int)((rested ? w.Self.MaxSp : w.Self.Sp) / sk.Sp) : int.MaxValue;
            // ... and one not yet seen recast (its cadence unmeasured) counts once: at its data cooldown an old Restore rank
            // (one sample of 1,300 HP, 5 s cooldown) and a buff read as a heal credited L1Cleric ~300 HP a second, and it
            // committed at 28 % HP under ~600 dps on 'ttd inf' - dead 4.6 s later (EldFor01 17:40:38-42; at 17:34 the same)
            if (gap < 0) maxCasts = Math.Min(maxCasts, 1);
            if (maxCasts <= 0) continue;
            (list ??= new()).Add(new(rested ? 0 : w.Skills.ReadyInMs(id, sk.DelayGroup, ctx.Now) / 1000.0, cd, mean, sd, maxCasts));
        }
        return list is null ? [] : list.ToArray();
    }
    /// <summary>ActiveSkill EffectType of a heal (client data).</summary>
    public const int HealEffectType = 5;
    /// <summary>The client's SkillSpecial SS_HEALAMOUNT: SpecialValue is the HP the skill heals.</summary>
    public const int SpecialHealAmount = 1;

    /// <summary>What our heal skills restore by <paramref name="at"/> seconds: each once when it is ready and again every
    /// cooldown after, as far as our SP pays, at its mean less its spread over the casts. L1Cleric's Heal [06] went uncounted
    /// and it fled a lone ZombieKnight of its level it was healing through (EldCem01 04:04).</summary>
    public static double Healed(HealSkill[] heals, double at)
    {
        double sum = 0;
        foreach (var hs in heals)
        {
            if (at < hs.Ready) continue;
            var casts = Math.Min(hs.MaxCasts, 1 + Math.Floor((at - hs.Ready) / hs.Cd));
            sum += casts * Math.Max(0, hs.Mean - ConfidenceSd * hs.Sd / Math.Sqrt(casts));
        }
        return sum;
    }

    // the equipment slot weapons go in, from the client data of what we wear (the slot holding an item with weapon damage)
    private static int WeaponSlot(IClientData d, WorldState w)
    {
        for (var slot = 0; slot < 64; slot++)
            if (w.Bag.Equipped(slot) is var it and >= 0 && d.Item(it) is { } i && i.MaxWc > 0 && i.WeaponType > 0) return slot;
        return -1;
    }

    // a skill's own damage from data (the prior before it is measured)
    private static double Estimate(IClientData d, int id) => d.Skill(id) is { } s ? (s.MinWc + s.MaxWc + s.MinMa + s.MaxMa) / 2.0 : 0;

    /// <summary>Seconds until our HP is gone under everything on us and the target, a ready soul stone included: the time t
    /// at which their damage, at their measured mean hits and attack intervals, plus <see cref="ConfidenceSd"/> standard
    /// deviations of that sum reaches our HP - a t + b sqrt(t) = hp with a the mean damage per second and b the spread of
    /// one second's damage. Attackers with no measured hit are counted as unknown (and as the strongest measured one).</summary>
    /// <summary>When the mob's current walk brings its sight (centre cx,cy, radius r, carried along with it) over the spot
    /// (tx,ty): the first second of it, within the leg and the horizon, else -1. Only a walk we see counts - a standing mob,
    /// or one walking elsewhere, is not assumed to head for us: counting every mob in walking range of a long fight as if
    /// it came straight in made a lv-39 Robo (17k HP, a horizon of minutes) read six Procks, an EarthSpider and the
    /// BoneImps as joiners (NextA, EldCem02 18:48), and those walkers were in 9 of NextA's 9 BACK OFFs and 21 of
    /// L1Archer's 24 (18:43-19:08).</summary>
    /// <summary>Hits of a train that lands at first, first + iv, ... falling in [a, b] (0 when the span is empty).</summary>
    internal static int HitsIn(double first, double iv, double a, double b)
    {
        if (iv <= 0 || b < a || b < first) return 0;
        var lo = Math.Max(0, Math.Ceiling((a - first) / iv - 1e-9));
        var hi = Math.Floor((b - first) / iv + 1e-9);
        return hi < lo ? 0 : (int)(hi - lo + 1);
    }

    internal static double WalksIntoSight(AgentContext ctx, int slot, double cx, double cy, double r, double tx, double ty, double horizon)
    {
        var e = ctx.World.Entities;
        var (vx, vy) = e.Velocity(slot, ctx.Now);
        var vv = vx * vx + vy * vy;
        if (vv <= 0) return -1;
        var (mx, my) = e.Pos(slot, ctx.Now); var (ex, ey) = e.LegEnd(slot);
        var legS = MoveController.Dist(mx, my, ex, ey) / Math.Sqrt(vv);
        // |(c - t) + v s| < r: the first s of it
        double dx = cx - tx, dy = cy - ty;
        double b = dx * vx + dy * vy, c = dx * dx + dy * dy - r * r;
        var disc = b * b - vv * c;
        if (disc < 0) return -1;
        var s = (-b - Math.Sqrt(disc)) / vv;
        if (s < 0) return -1;   // (already inside is handled by the caller; behind us: it walks away)
        return s <= Math.Min(legS, horizon) ? s : -1;
    }

    /// <summary>When a mob that beats us one on one (OneOnOne) could walk its sight over the spot (tx,ty), whichever way
    /// its current leg points: at its walk speed (client data) across the gap, within the horizon; else -1. A roamer turns
    /// and comes back, and for a mob that beats us a wrong guess is a death: a WereBearFighter (lv 46, 165 dps) roamed
    /// 300-600 u from L1Archer's goblin fights, walking away at the pull ('COMMIT ttk 13.6 s'), and came back into sight
    /// 7 s later - dead 5 s after (EldGbl01 06:50:21-42; its second death to that type there). Weaker mobs keep the
    /// walk-we-see rule (WalksIntoSight), or every fight in a field reads every mob in walking range.</summary>
    internal static double RoamsIntoSight(AgentContext ctx, int slot, double tx, double ty, double horizon)
    {
        var e = ctx.World.Entities;
        if (ctx.Data.Mob(e.MobId(slot)) is not { WalkSpeed: > 0 } mi) return -1;
        // its sight for any facing: it turns as it roams, and comes back facing us
        var (cx, cy, r) = MobSight.Circle(ctx, slot, anyFacing: true);
        var gap = MoveController.Dist(cx, cy, tx, ty) - r;
        if (gap <= 0) return 0;
        var at = gap / mi.WalkSpeed;
        if (at > horizon) return -1;
        return OneOnOne(ctx, e.MobId(slot)).Stronger ? at : -1;
    }

    /// <param name="attackers">when set, each attacker counted: its name, why (on us / joins: its sight covers the fight)
    /// and its dps (? not measured yet) - a log line's text only.</param>
    public static (double Ttd, int Unknown) TimeToDie(AgentContext ctx, int targetSlot, System.Text.StringBuilder? attackers = null)
    {
        Span<int> sl = stackalloc int[MaxPack]; Span<double> dp = stackalloc double[MaxPack], va = stackalloc double[MaxPack], de = stackalloc double[MaxPack];
        return TimeToDie(ctx, targetSlot, attackers, sl, dp, va, de, out _, out _, out _, out _, double.NaN, double.NaN);
    }

    /// <summary>Seconds left of the longest heal over time running on us (client data: a heal skill's state), 0 none.</summary>
    internal static double HotLeftS(AgentContext ctx)
    {
        if (ctx.Data is not ClientData cd) return 0;
        var self = ctx.World.Self; long best = 0;
        for (var i = 0; i < self.AbstateCount; i++)
        {
            var (id, until) = self.AbstateAt(i);
            if (until > ctx.Now && until != long.MaxValue && cd.IsHotState(id)) best = Math.Max(best, until - ctx.Now);
        }
        return best / 1000.0;
    }

    /// <summary>The farthest the effective time to die is searched (bot behaviour: no fight plan runs longer).</summary>
    public const double EffectiveTtdMaxS = 600;
    /// <summary>The grid the pack's time to die is scanned on before its crossing is bisected (s; bot behaviour).</summary>
    public const double TtdGridS = 0.5;
    /// <summary>The time-to-die scan's step grows to this share of the time scanned (bot behaviour: precision where it
    /// decides, the first seconds).</summary>
    public const double TtdGridGrowth = 0.1;
    /// <summary>Attackers one decision follows each (more join the rest, which never dies in the plan).</summary>
    public const int MaxPack = 24;
    /// <summary>Stones whose capped heal one decision keeps (past it - 768 s of 3 s stones - each counts at its full heal).</summary>
    public const int StoneMemo = 256;
    [ThreadStatic] private static double[]? t_stoneVal;

    /// <summary><see cref="TimeToDie(AgentContext, int, System.Text.StringBuilder?)"/>, with every attacker counted kept:
    /// its slot, dps and per-second variance (the first <see cref="MaxPack"/>; the rest summed in rest*), and the HP we
    /// stand on (ours, a ready stone, less the spells already in the air).</summary>
    internal static (double Ttd, int Unknown) TimeToDie(AgentContext ctx, int targetSlot, System.Text.StringBuilder? attackers,
        Span<int> pSlot, Span<double> pDps, Span<double> pVar, Span<double> pDelay, out int pn, out double restDps, out double restVar, out double hpEff,
        double fightX, double fightY)
    {
        var w = ctx.World; var f = w.Fight;
        pn = 0; restDps = 0; restVar = 0;
        // the fight's own length as we kill (our measured seconds per HP point times the target's HP): a mob that walks into
        // sight of the spot within it joins too, when its walk gets it there. Only the mobs whose sight covered the spot at
        // the pull were joiners: NextA pulled a lv-47 GoblinCaptain at 'COMMIT ttk 14.0 s, dps from [GoblinCaptain on us 79]'
        // and within 6 s two WereBears and two GoblinMages had walked in - dead 30 s later (EldGbl01 18:19:39-18:20:11). A
        // pull decision only (a fight spot given); the time to die below counts them from their arrival, not from now.
        var horizon = 0.0;
        if (!double.IsPositiveInfinity(fightX) && !double.IsNaN(fightX) && targetSlot >= 0)
        {
            var sphH = Sph(ctx);
            var thp = (double)(w.Entities.Hp(targetSlot) > 0 ? w.Entities.Hp(targetSlot) : ctx.Data.Mob(w.Entities.MobId(targetSlot))?.MaxHp ?? 0);
            // ... and every other mob already on us: the fight lasts until they are all down, not the target alone. Priced on
            // the target's 1.9 s, L1Archer got off for a SparkDog and an ElfKnightSoul (4,299 HP), fought 12 s, and the two
            // ElfKnightSouls that walked in meanwhile killed it (EldPriDn01 22:42:59-22:43:19)
            if (thp > 0)
            {
                var sa = ctx.Scratch(1024); var (ax, ay) = w.Self.Pos;
                var na = w.Grid.Query(ax, ay, 2500, EntityKind.Mob | EntityKind.Alive | EntityKind.Aggro, w, ctx.Now, sa);
                for (var k = 0; k < na; k++)
                {
                    var sk = sa[k];
                    if (sk == targetSlot || (w.KindOf(sk, ctx.Now) & EntityKind.Aggro) == 0) continue;
                    thp += w.Entities.Hp(sk) > 0 ? w.Entities.Hp(sk) : ctx.Data.Mob(w.Entities.MobId(sk))?.MaxHp ?? 0;
                }
            }
            if (sphH > 0 && thp > 0) horizon = sphH * thp;
        }
        Span<bool> pUnknown = stackalloc bool[MaxPack]; Span<double> pPrior = stackalloc double[MaxPack], pPriorVar = stackalloc double[MaxPack];
        double restPrior = 0, restPriorVar = 0; var restUnknown = 0;
        double dps = 0, dvar = 0, strongest = 0, strongestVar = 0, inFlight = 0, inFlightVar = 0, priorDps = 0, priorVar = 0; var unknown = 0;
        // the mobs' hit rates at the pace they really hit us (CombatStats.IncomingPace; 1 until measured)
        var inPace = w.Fight.IncomingPaceFactor;
        var s = ctx.Scratch(1024); var (x, y) = w.Self.Pos;
        var n = w.Grid.Query(x, y, 2500, EntityKind.Mob | EntityKind.Alive, w, ctx.Now, s);
        for (var i = 0; i <= n; i++)
        {
            var sl = i < n ? s[i] : targetSlot;
            if (i < n && sl == targetSlot) continue;
            if (sl < 0) continue;
            // a gather object (herb, flower, mushroom, wood: the client's gather MobInfo types) never attacks: counted as an
            // unmeasured joiner it took the strongest attacker's dps, and nearly every fight in a field read 'it kills us
            // first' - 'dps from [HERB6 joins ?, FLOWER1 joins ?, ...]' - and the mounted flee fired (NextA 11:10-11:12)
            if (i < n && ctx.Data.Mob(w.Entities.MobId(sl)) is { } gm && GameRules.GatherTypes.Contains(gm.Type)) continue;
            // on us: the target, anything that has us as its target, or hit us within its last few intervals
            var iv = ctx.Fact(w.Entities.MobId(sl), MobFact.AttackInterval);
            var recent = iv.Samples > 0 ? 3 * iv.Value : 0;
            var joins = false; var walkDelay = 0.0;
            // (its targeting us lapses as the world's aggro does: a JokeKebing that ran at L1Archer once read 'on us' for 7 min
            // without a hit, RouCos03 22:18-22:25)
            var onUs = sl == targetSlot || (w.KindOf(sl, ctx.Now) & EntityKind.Aggro) != 0
                || (w.Entities.LastHitUsAt(sl) >= 0 && ctx.Now - w.Entities.LastHitUsAt(sl) <= recent);
            // ... or will be: a mob that would notice us and whose sight covers the spot we fight on (the target's) joins
            // the fight - a lone-looking HobB (lv 39) was a COMMIT at ttd 29 s, its partner 150 u away joined and the two
            // killed NextA in 4 s at EldGbl02's cemetery gate (00:22)
            // (fightX +inf: the fight on us only, no joiner predicted - the flee's question)
            // (fightX +inf: the flee's question - the fight we are in, where we stand: a joiner counts there only at a measured
            // join rate, JoinWatch; no walk-in or roamer is predicted for it)
            var fleeQ = double.IsPositiveInfinity(fightX);
            if (!onUs && i < n && (w.Entities.TargetOf(sl) < 0 || w.Entities.TargetOf(sl) == w.Self.Handle) && MobSight.Notices(ctx, sl) && targetSlot >= 0)
            {
                var (cx, cy, r) = MobSight.Circle(ctx, sl);
                // the spot we fight from, except for the target's own kind: a packmate comes to help a hit one wherever we
                // stand (four GoldrySlimes on L1Archer, who shot from range, RouVal02 23:30-23:32; it died) - judged where
                // the target stands, as before the fight spot was used (a learned assist radius would replace this)
                var sameKind = w.Entities.MobId(sl) == w.Entities.MobId(targetSlot);
                var (tx, ty) = fleeQ ? w.Self.Pos : double.IsNaN(fightX) || sameKind ? w.Entities.Pos(targetSlot, ctx.Now) : (fightX, fightY);
                var jd = MoveController.Dist(cx, cy, tx, ty);
                // ... and a packmate along the target's run to the spot we fight on: the chase passes it and it comes too.
                // L1Joker got off for a KaraTempler judged with its partner 2137 ~730 u from it; the chase ran past 2137 to
                // where L1Joker stopped, 2137 joined with a 769 skill (55 % of its HP) and a Q_A_KaraTempler finished it
                // (EldPri01 14:04:10-16)
                if (sameKind && !double.IsNaN(fightX) && !fleeQ)
                    jd = Math.Min(jd, NavModule.PassDistance(tx, ty, fightX, fightY, cx, cy));
                onUs = joins = jd < r;
                if (!fleeQ && !onUs && horizon > 0 && WalksIntoSight(ctx, sl, cx, cy, r, tx, ty, horizon) is var at and >= 0)
                { onUs = joins = true; walkDelay = Math.Max(1e-3, at); }
                if (!fleeQ && !onUs && horizon > 0 && RoamsIntoSight(ctx, sl, tx, ty, horizon) is var rt and >= 0)
                { onUs = joins = true; walkDelay = Math.Max(1e-3, rt); }
            }
            if (!onUs) continue;
            // a predicted joiner counts at its type's measured join rate (JoinWatch: did the predicted ones join?), in full
            // until measured - and for the flee's question not at all until measured (a predicted joiner once made L1Archer flee
            // at 100 % HP, RouCos03 22:36:40)
            var joinW = 1.0;
            if (joins)
            {
                w.Entities.PredictJoin(sl, ctx.Now);
                var jr = ctx.Fact(w.Entities.MobId(sl), MobFact.JoinRate);
                joinW = jr.Samples >= JoinMinSamples ? Math.Clamp(jr.Value, 0, 1) : fleeQ ? 0 : 1;
                if (joinW <= 0) continue;
            }
            var hit = ctx.Hits.Of(ctx, w.Entities.MobId(sl));
            attackers?.Append(attackers.Length > 0 ? ", " : "").Append(ctx.Data.Mob(w.Entities.MobId(sl))?.Name ?? "?").Append(walkDelay > 0 ? " walks in" : joins ? " joins" : " on us");
            if (joinW < 1) attackers?.Append(" x").Append(joinW.ToString("0.00"));
            if (hit.Samples == 0 || iv.Samples == 0)
            {
                unknown++;
                var lv = w.Entities.Level(sl);
                var um = ctx.Data.Mob(w.Entities.MobId(sl));
                if (lv <= 0) lv = um?.Level ?? -1;   // the type's level when the wire has not said (0 = not sent)
                var (pd, pv) = LevelPrior(ctx, lv, um?.GradeType ?? -1, w.Entities.MobId(sl));
                pd *= inPace * joinW; pv *= inPace * joinW;
                if (walkDelay > 0)
                {
                    if (pn < MaxPack) { pSlot[pn] = sl; pUnknown[pn] = true; pPrior[pn] = pd; pPriorVar[pn] = pv; pDps[pn] = 0; pVar[pn] = 0; pDelay[pn] = walkDelay; pn++; }
                    unknown--;
                    continue;
                }
                priorDps += pd; priorVar += pv;
                attackers?.Append(" ?").Append(pd > 0 ? "~" + pd.ToString("0") : "");
                if (pn < MaxPack) { pSlot[pn] = sl; pUnknown[pn] = true; pPrior[pn] = pd; pPriorVar[pn] = pv; pDps[pn] = 0; pVar[pn] = 0; pDelay[pn] = 0; pn++; }
                else { restUnknown++; restPrior += pd; restPriorVar += pv; }
                continue;
            }
            // its mean hit and that hit's spread; the margin is taken on the SUM of the hits, as a fight is lost to the total:
            // every hit at its worst (the highest ever seen, a crit: MasicStaff 700 against a mean of 300) made every pull a
            // BACK OFF - NextA at 966 HP had 'ttd 1.7 s' against one MasicStaff that then needed 12 s to kill it as it fled
            // on foot (13:19:29-41), NextM 'ttd 2.2 s' at full HP against one PigBat (09:58). Before the spread is kept, the
            // gap to the highest seen stands in for it.
            var sd = hit.Sd >= 0 ? hit.Sd : hit.Samples > 1 ? Math.Max(0, hit.High - hit.Value) : 0;
            var rate = inPace * joinW / Math.Max(1e-3, iv.Value / 1000.0);
            if (walkDelay > 0)
            {
                attackers?.Append(' ').Append((hit.Value * rate).ToString("0")).Append(" from ").Append(walkDelay.ToString("0")).Append(" s");
                if (pn < MaxPack) { pSlot[pn] = sl; pUnknown[pn] = false; pDps[pn] = hit.Value * rate; pVar[pn] = sd * sd * rate; pDelay[pn] = walkDelay; pn++; }
                continue;
            }
            dps += hit.Value * rate;
            attackers?.Append(' ').Append((hit.Value * rate).ToString("0"));
            dvar += sd * sd * rate;
            if (pn < MaxPack) { pSlot[pn] = sl; pUnknown[pn] = false; pDps[pn] = hit.Value * rate; pVar[pn] = sd * sd * rate; pDelay[pn] = 0; pn++; }
            else { restDps += hit.Value * rate; restVar += sd * sd * rate; }
            if (hit.Value * rate > strongest) { strongest = hit.Value * rate; strongestVar = sd * sd * rate; }
            // a spell it began at us that has not landed yet is a hit already on its way, not a rate: it lands within the
            // cast (~0.85 s for MasicStaff). NextA read 'ttd 1.4 s' at 799 HP with one MasicStaff's spell in the air; it
            // landed 50 ms later for 397 and the next for 402 - dead 1.05 s after the decision (EldCem01 17:23:23-24).
            // A cast older than one attack interval that never landed was broken off.
            var cast = w.Entities.SkillAtUsStartedAt(sl);
            if (cast >= 0 && cast > w.Entities.LastHitUsAt(sl) && (w.Self.SpawnedAt < 0 || cast >= w.Self.SpawnedAt) && ctx.Now - cast < iv.Value)
            {
                inFlight += hit.Value; inFlightVar += sd * sd;
            }
        }
        // an attacker not measured yet hits like the strongest measured one in this fight, not for nothing (NextM COMMITs
        // on a Marlone pack with '4 attacker(s) not measured yet' and died, 01:23); still counted as unknown
        // ... and never less than the strongest MEASURED mob type of its level band: with nothing measured in the fight the
        // rule above gave 0, so every never-met mob 'never killed us' - NextA dismounted into seven unmeasured level-31-35
        // Graveyard mobs ('ttd inf, 7 attacker(s) not measured yet', COMMIT) and died (CemDn01 11:48:54-11:49:10); L1Archer
        // took a 40 s fight with a level-15 elite the same way
        var byPrior = priorDps > unknown * strongest;
        if (byPrior) { dps += priorDps; dvar += priorVar; }
        else { dps += unknown * strongest; dvar += unknown * strongestVar; }
        // each unknown attacker by the same rule (its prior, else the strongest measured)
        for (var i = 0; i < pn; i++)
            if (pUnknown[i]) { pDps[i] = byPrior ? pPrior[i] : strongest; pVar[i] = byPrior ? pPriorVar[i] : strongestVar; }
        if (restUnknown > 0) { restDps += byPrior ? restPrior : restUnknown * strongest; restVar += byPrior ? restPriorVar : restUnknown * strongestVar; }
        // ... and the damage over time ticking on us (no attacker: a DoT a mob left, still running, SelfState.DotDps) - a dead
        // Wd_Prock's ~30 dps ticked through L1Mage's next fight uncounted (WindyCave 02:49:13-29)
        var dot = w.Self.DotDps(ctx.Now);
        if (dot > 0) { dps += dot; restDps += dot; }
        double hp = w.Self.Hp;
        var stoneReady = w.Self.HpStones > 0 && f.StoneHeal.N > 0 && (f.LastStoneAt < 0 || f.StoneGap < 0 || ctx.Now - f.LastStoneAt >= f.StoneGap);
        if (stoneReady) hp += Math.Max(0, f.StoneHeal.Mean - ConfidenceSd * f.StoneHeal.Sd);
        hp -= inFlight + ConfidenceSd * Math.Sqrt(inFlightVar);
        hpEff = hp;
        // our heal over time heals against it while it runs (Fight.HotRate, measured; 0 for a class without one)
        if (HotLeftS(ctx) > 0) dps = Math.Max(0, dps - f.HotRate);   // (a heal over time running on us now)
        return (DamageReaches(hp, dps, ConfidenceSd * Math.Sqrt(dvar)), unknown);
    }

    /// <summary>Levels either side of an unmeasured mob whose measured types give its prior (bot behaviour).</summary>
    public const int PriorLevelBand = 3;

    /// <summary>The prior for a mob type never measured: what the measured types within <see cref="PriorLevelBand"/>
    /// levels of it deal on average - their mean dps, and as its spread their mean per-second variance plus how far the
    /// types' dps lie apart (which of them the unmeasured one resembles is the unknown). Types of the same grade (the
    /// client's MobInfo GradeType: normal, elite, boss...) when any of that grade was measured, else every grade of the band.
    /// (0, 0) when nothing of that band was measured yet.
    /// The strongest type of the band stood in before: one caster (MasicStaff, 124 dps against a band median of 39) made
    /// every unmeasured lv-30-36 mob a MasicStaff - 'DesertArchon ?~124, SecretMag ?~124 x3' read ttd 1.9 s, NextA rode
    /// past the very mobs its quest needed and 49 of its 136 BACK OFFs in an hour were that prior (EldGbl02 17:23-18:28);
    /// the first DesertArchon it did fight measured 48 dps. The burst's own margin (ConfidenceSd) covers the spread.</summary>
    /// <remarks>... and of the same kind of place when any of it was measured (MapInfo InSide: the dungeons): dungeon mobs hit
    /// like field mobs well above them - D_Harkan (lv 52) 124 dps against ~62-74 for the band's field mobs - and six
    /// unmeasured D_ mobs priced at the field rate put NextA (lv 62) among seven of them in PriDn01, dead in 3 s from full HP
    /// (01:03:03).</remarks>
    public static (double Dps, double Var) LevelPrior(AgentContext ctx, int level, int grade = -1, int mobId = -1)
    {
        if (level < 0) return (0, 0);
        if (mobId >= 0)
        {
            var indoor = Indoor(ctx, mobId);
            var place = Band(ctx, level, grade, indoor);
            if (place.N > 0) return place.Prior;
            if (grade >= 0) { var anyGrade = Band(ctx, level, -1, indoor); if (anyGrade.N > 0) return anyGrade.Prior; }
        }
        var same = Band(ctx, level, grade);
        return same.N > 0 || grade < 0 ? same.Prior : Band(ctx, level, -1).Prior;
    }

    // a mob type's home is indoors (MapInfo InSide - caves, dungeons) when one of its spawn areas is: per host, the data does
    // not change while it runs
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, System.Collections.Concurrent.ConcurrentDictionary<int, bool>> _indoor = new();
    /// <summary>Does this mob type spawn indoors (on a map whose MapInfo InSide is set)?</summary>
    public static bool Indoor(AgentContext ctx, int mobId)
    {
        var cache = _indoor.GetValue(ctx.Atlas, _ => new());
        return cache.GetOrAdd(mobId, id =>
        {
            foreach (var a in ctx.Atlas.SpawnAreas(id)) if (ctx.Data.Map(a.MapId) is { Inside: true }) return true;
            return false;
        });
    }

    /// <summary>The mean attack interval (ms) of the measured types within <see cref="PriorLevelBand"/> levels, of the same
    /// grade when any of it was measured, else of every grade; -1 none measured.</summary>
    public static double IntervalPrior(AgentContext ctx, int level, int grade)
    {
        double Of(int g)
        {
            int n = 0; double sum = 0;
            foreach (var id in ctx.Knowledge.MobsWith(MobFact.AttackInterval))
            {
                if (ctx.Data.Mob(id) is not { } mi || Math.Abs(mi.Level - level) > PriorLevelBand) continue;
                if (g >= 0 && mi.GradeType != g) continue;
                var iv = ctx.Fact(id, MobFact.AttackInterval);
                if (iv.Samples == 0 || iv.Value <= 0) continue;
                n++; sum += iv.Value;
            }
            return n > 0 ? sum / n : -1;
        }
        var same = Of(grade);
        return same > 0 || grade < 0 ? same : Of(-1);
    }

    private static (int N, (double, double) Prior) Band(AgentContext ctx, int level, int grade, bool? indoor = null)
    {
        int n = 0; double sum = 0, sumSq = 0, varSum = 0;
        foreach (var id in ctx.Knowledge.MobsWith(MobFact.HitAvg))
        {
            if (ctx.Data.Mob(id) is not { } mi || Math.Abs(mi.Level - level) > PriorLevelBand) continue;
            if (grade >= 0 && mi.GradeType != grade) continue;
            if (indoor is { } wantIndoor && Indoor(ctx, id) != wantIndoor) continue;
            var hit = ctx.Hits.Of(ctx, id); var iv = ctx.Fact(id, MobFact.AttackInterval);
            if (hit.Samples == 0 || iv.Samples == 0) continue;
            var rate = 1 / Math.Max(1e-3, iv.Value / 1000.0);
            var d = hit.Value * rate; var sd = hit.Sd >= 0 ? hit.Sd : 0;
            n++; sum += d; sumSq += d * d; varSum += sd * sd * rate;
        }
        if (n == 0) return (0, (0, 0));
        var mean = sum / n;
        return (n, (mean, varSum / n + Math.Max(0, sumSq / n - mean * mean)));
    }

    /// <summary>The time t at which damage of mean a per second, with b the spread of one second's damage, reaches hp:
    /// a t + b sqrt(t) = hp (infinity when nothing hits).</summary>
    public static double DamageReaches(double hp, double a, double b)
    {
        if (hp <= 0) return 0;
        if (a <= 0) return b > 0 ? (hp / b) * (hp / b) : double.PositiveInfinity;
        var r = (-b + Math.Sqrt(b * b + 4 * a * hp)) / (2 * a);
        return r * r;
    }
}
