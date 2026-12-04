using Fiesta.Bot.Agent;

namespace Fiesta.Bot.Api;

/// <summary>Lua module `econ`: the bot's economy over the last hour (exp, money, stone spend, deaths), as rates per hour
/// over the last N minutes. What the brain judges a death spiral or a draining purse by.</summary>
[LuaModule("econ")]
public sealed partial class EconModule(AgentContext ctx) : ApiModule(ctx)
{
    /// <summary>Per-hour rates over the last <paramref name="minutes"/> minutes (1..60): exp, money (earned minus spent),
    /// deaths, money spent on soul stones.</summary>
    [LuaFn]
    public (double ExpH, double MoneyH, double DeathsH, double StonesH) Rates(int minutes) => Ctx.World.Economy.Rates(minutes, Ctx.Now);

    /// <summary>Charge a mob type's spawn areas with seconds lost to it outside a trip's own clock - the wait before going back
    /// to a map we fled through its gate with it after us (caution.lua). The route search prices walks through its areas by
    /// it (TravelProcedure.TripFightCost): L1Joker rode into EldPri01 through the same gate, met a Q_A_KaraTempler at the
    /// arrival, fled back, waited 120 s and rode in again, quest after quest, on a route priced '0.01' (17:02-17:13).</summary>
    [LuaFn] public void TripLost(int mobId, double secs) { if (mobId >= 0 && secs > 0) Ctx.World.Economy.TripLostToWait(mobId, (long)(secs * 1000)); }

    /// <summary>What we measured against a mob type, learned as we play: kills, mean kill time (ms), stones used per
    /// kill, exp per kill, deaths by it (kills 0 = never fought: the caller falls back to its own estimate).</summary>
    [LuaFn]
    public (int Kills, double KillMs, double StonesPerKill, double ExpPerKill, int Deaths) Mob(int mobId)
    {
        var c = Ctx.World.Economy.Mob(mobId);
        // (a kill's time from the recent kills: MobCost.KillMs)
        return c.Kills == 0 ? (0, -1, -1, -1, c.Deaths) : (c.Kills, c.KillMs, (double)c.Stones / c.Kills, c.ExpPerKillAt(Ctx.World.Self.Level), c.Deaths);
    }

    /// <summary>Our fights with a mob type at the latest level we fought it: kills, deaths and that level (the record from
    /// MobCost.ExpLevel on; the all-level counts are in <see cref="Mob"/>).</summary>
    [LuaFn]
    public (int Kills, int Deaths, int Level) MobAtLevel(int mobId)
    {
        var c = Ctx.World.Economy.Mob(mobId);
        return (c.LvKills, c.LvDeaths, c.ExpLevel);
    }

    /// <summary>A mob type's deaths as the work prices them (MobCost.DeathShare): over all levels and at
    /// <see cref="MobAtLevel"/>'s level - each death split over the mobs that hit us, those on the way taken back.</summary>
    [LuaFn]
    public (double Deaths, double LvDeaths) DeathShares(int mobId)
    {
        var c = Ctx.World.Economy.Mob(mobId);
        return (c.DeathShare, c.LvDeathShare);
    }

    /// <summary>The death just suffered was on the way to the work, not at it: it counts to the route (its danger mark), and
    /// the shares it booked come off the types' work price (Economy.DeathNotAtWork). False when already taken back.</summary>
    [LuaFn] public bool DeathOnTheWay() => Ctx.World.Economy.DeathNotAtWork();

    /// <summary>Count the death just suffered against a mob type that did not hit us - the target we died hunting - so its
    /// measured death risk prices what keeps killing us there (a boss whose adds kill us: their hits name the adds only).
    /// Once per death; false when it was counted already.</summary>
    [LuaFn] public bool DiedHunting(int mobId) => Ctx.World.Economy.CreditDeath(mobId, Ctx.World.Self.Level, Ctx.Now);

    /// <summary>The weight a type's deaths keep now: halves every <paramref name="halfLifeS"/> since the last death counted
    /// against it (1 when it has none or the time is unknown). Its kills stay whole - a fight learned is learned, a death
    /// fades: a level-appropriate field is not given up for the rest of the level after a bad hour.</summary>
    [LuaFn]
    public double DeathFade(int mobId, double halfLifeS)
    {
        return Ctx.World.Economy.DeathFade(mobId, Fiesta.Bot.Services.SystemClock.UnixMs(Ctx.Now), halfLifeS * 1000);
    }

    /// <summary>Exp a kill of a type not killed at our level yet, from the types we killed at it (nearest mob level, same
    /// grade first; Economy.ExpPrior); -1 when nothing is known.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)]
    public double ExpPrior(int mobId)
    {
        if (Ctx.Data.Mob(mobId) is not { } m) return -1;
        var d = Ctx.Data;
        return Ctx.World.Economy.ExpPrior(Ctx.World.Self.Level, m.Level, m.GradeType, id => d.Mob(id) is { } r ? (r.Level, r.GradeType) : (0, 0));
    }

    /// <summary>The share of our fights with a mob type that we spent unable to act under the states it put on us (a fear,
    /// a stun), 0 none measured: a type above 0 disables us.</summary>
    [LuaFn] public double DisabledShare(int mobId) => Ctx.World.Economy.Mob(mobId).DisabledShare;
    /// <summary>Ms we spent feared (walked about at random) while this mob type was on us, 0 none: a type above 0 fears us.</summary>
    [LuaFn] public double FearMs(int mobId) => Ctx.World.Economy.Mob(mobId).FearMs;

    /// <summary>Our teammates' fights with a mob type (their kills and deaths at their level, those within
    /// <see cref="TeamLevelSpan"/> of ours), our own record at our level posted for them first. L1Sentinel3 (lv 63) priced
    /// Linkfield02's mob 331 at -35 exp/s on one death in 23 fights while NextA and L1Archer had 306 kills of it at lv 62-63
    /// and no death; with every type of its band priced as a loss it ground 0-exp mobs for 40 min (05:30-06:12).</summary>
    [LuaFn]
    public (int Kills, double Deaths) Team(int mobId)
    {
        var me = Ctx.World.Self.Name;
        if (me.Length == 0) return (0, 0);
        var c = Ctx.World.Economy.Mob(mobId);
        if (c.ExpLevel > 0 && (c.LvKills > 0 || c.LvDeaths > 0)) Ctx.Team.Fought(me, mobId, c.ExpLevel, c.LvKills, c.LvDeaths, c.LastDeathAt, ExpRate(c));
        // (the teammates' deaths fade as ours do - the danger half-life since each one's last death to the type)
        return Ctx.Team.TeamFights(me, mobId, Ctx.World.Self.Level, TeamLevelSpan, Fiesta.Bot.Services.SystemClock.UnixMs(Ctx.Now),
            Fiesta.Bot.Services.WorldAtlas.DangerHalfLifeMs);
    }
    /// <summary>How far a teammate's level may lie from ours for its fights to count (bot behaviour).</summary>
    public const int TeamLevelSpan = 3;
    // our whole record on the team board, once a minute: posted only as each type was priced, the board (in memory) held
    // a handful of types after a host restart, and NextA's band never saw the Lips L1Archer had ground for hours (18:15)
    private long _postedAt = long.MinValue / 2;
    private void PostOwnFights()
    {
        if (Ctx.Now - _postedAt < 60_000) return;
        _postedAt = Ctx.Now;
        var me = Ctx.World.Self.Name;
        if (me.Length == 0) return;
        foreach (var (mob, c) in Ctx.World.Economy.LevelRecords())
            Ctx.Team.Fought(me, mob, c.ExpLevel, c.LvKills, c.LvDeaths, c.LastDeathAt, ExpRate(c));
        // ... and the types that have disabled us: the others' rides keep clear of them too (Team.IsDisabler)
        foreach (var mob in Ctx.World.Economy.Disablers()) Ctx.Team.Disables(me, mob);
    }
    // the exp a second of fighting the type paid us at its level: exp per kill there over our fight time per kill (0 unknown)
    private static double ExpRate(Fiesta.Bot.Agent.Economy.MobCost c) =>
        c.LvKills > 0 && c.Kills > 0 && c.FightMs > 0 ? c.LvExp / (double)c.LvKills / (c.FightMs / 1000.0 / c.Kills) : 0;
    /// <summary>The mob types our teammates have kills on at about our level (<see cref="TeamLevelSpan"/>), the most killed
    /// first: the plan prices the ones its band's own ranking left out (Team.TeamTypes).</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Ok, Alloc = Alloc.Iterator)]
    public LuaIter TeamTypes()
    {
        PostOwnFights();
        var me = Ctx.World.Self.Name; var s = Ctx.Scratch(256);
        var n = me.Length == 0 ? 0 : Ctx.Team.TeamTypes(me, Ctx.World.Self.Level, TeamLevelSpan, s);
        return ApiScope.Iter(s[..n]);
    }

    /// <summary>Our death rate per fight outcome over every mob type (deaths / (kills + deaths)), -1 none yet.</summary>
    [LuaFn(Cost = Fiesta.Bot.Api.Cost.Cached)] public double DeathRate() => Ctx.World.Economy.DeathRate();

    /// <summary>Cen given to us in trades over the bot's life: what a production bot may spend on recipes.</summary>
    [LuaFn] public long Donated() => Ctx.World.Economy.DonatedCen;

    /// <summary>The share of the last <paramref name="minutes"/> minutes spent walking on foot (0..1) and the minutes
    /// measured: what a mount would shorten.</summary>
    [LuaFn] public (double Share, double Minutes) WalkShare(int minutes) => Ctx.World.Economy.WalkShare(minutes, Ctx.Now);
    /// <summary>Money spent per hour over the last <paramref name="minutes"/> minutes: all of it, and the soul stones' part.</summary>
    [LuaFn] public (double SpendH, double StonesH, double OneOffH) Spend(int minutes) => Ctx.World.Economy.Spend(minutes, Ctx.Now);

    /// <summary>Exp that came with no kill (quest rewards) since the session began.</summary>
    [LuaFn] public long QuestExp() => Ctx.World.Economy.QuestExp;

    /// <summary>Exp the game took for deaths (BAT_EXPLOST): average per loss and the number of losses seen (-1, 0 none).</summary>
    /// <summary>The fraction of the level's span a death takes at a level, learned from deaths: 0 at or below the highest
    /// level a death cost nothing at, the measured fraction where losses were seen, -1 not known yet (use a prior).</summary>
    [LuaFn] public double DeathLossFraction(int level) => Ctx.World.Economy.LossFraction(level);
    /// <summary>The time a death costs us, measured: the median over the last deaths of death to the next exp earned (the
    /// revive, a death again at the revive point, the way back and the refill); -1 none measured yet.</summary>
    [LuaFn] public double DeathCostS() => Ctx.World.Economy.DeathCostS();
    [LuaFn] public (double Avg, int Count) ExpLost() { var (s, n) = Ctx.World.Economy.ExpLost; return n > 0 ? ((double)s / n, n) : (-1, 0); }
}
