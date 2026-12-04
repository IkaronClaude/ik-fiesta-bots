using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Fiesta.Bot.Services.Logging;

namespace Fiesta.Bot.Agent;

/// <summary>Action identifier (a monotonically increasing number; the table keeps the last 1,024).</summary>
public readonly record struct ActionId(int Value)
{
    /// <summary>"Rejected before queueing".</summary>
    public static readonly ActionId None = new(-1);
}

/// <summary>Lifecycle of an action (API_SPEC 4.1).</summary>
public enum ActionState : byte { Queued, Sent, Acked, Refused, TimedOut, Cancelled, Failed }

/// <summary>Action kinds (API_SPEC 4.2).</summary>
public enum ActionKind : byte
{
    Cast, CastGround, Bash, StopBash, Target, Untarget, Move, MoveDirect, Follow, Stop, Mount, Dismount,
    UseItem, StoneHp, StoneSp, Loot, Buy, Sell, OpenShop, Talk, Storage, Gate, Travel, Revive, Say, Whisper,
    TradePropose, TradeOfferItem, TradeOfferMoney, TradeLock, TradeConfirm, TradeCancel, PartyInvite, PartyAccept, PartyLeave, Raw,
    MenuReply, BuyStones, StatPoint, Empower, Equip, StorageMove, TradeAnswer, TradeTakeBack, Produce, ProductField, Split, Tent, BagSort, Upgrade, UpgradeAtNpc,
    Gather,
}

/// <summary>Resources a layer can claim (REDESIGN 5.1).</summary>
[Flags]
public enum Resource : byte { None = 0, Movement = 1, Combat = 2, Cast = 4, Inventory = 8, Npc = 16, Chat = 32, All = 63 }

/// <summary>Local refusal codes (`act.L_*`).</summary>
public enum LocalRefusal : ushort
{
    None = 0, LinkDown = 0xF001, Preempted, UnknownSkill, NotReady, OutOfRange, Moving, Mounted, Busy, QueueFull, InvalidTarget,
    NoPath, MoveFailed, Desync, NotInWorld, Dead,
}

/// <summary>Stored state of one action.</summary>
public struct ActionRecord
{
    /// <summary>Id (validates the slot).</summary>
    public int Id;
    /// <summary>Kind.</summary>
    public ActionKind Kind;
    /// <summary>State.</summary>
    public ActionState State;
    /// <summary>Server refusal code or a <see cref="LocalRefusal"/>; 0 = ok.</summary>
    public ushort Code;
    /// <summary>Layer that issued it.</summary>
    public byte Layer;
    /// <summary>Timestamps (ms).</summary>
    public long QueuedAt, SentAt, ResolvedAt, Deadline;
    /// <summary>Arguments for matching (skill, target, item...).</summary>
    public long Arg0, Arg1;
    /// <summary>Is the action still pending?</summary>
    public readonly bool Pending => State is ActionState.Queued or ActionState.Sent;
}

/// <summary>Decides whether an inbound event resolves a pending action.</summary>
public interface IResultMatcher
{
    /// <summary>The new state and code if <paramref name="evt"/> resolves <paramref name="action"/>, else null.</summary>
    (ActionState State, ushort Code)? Match(in ActionRecord action, in InboundEvent evt, WorldState world);
}

/// <summary>Static description of an action kind: matcher, timeout, resource.</summary>
public sealed record ActionSpec(ActionKind Kind, Resource Resource, IResultMatcher Matcher, TimeSpan BaseTimeout);

/// <summary>Matcher implementations.</summary>
internal sealed class FnMatcher(Func<ActionRecord, InboundEvent, WorldState, (ActionState, ushort)?> f) : IResultMatcher
{
    public (ActionState State, ushort Code)? Match(in ActionRecord a, in InboundEvent e, WorldState w) => f(a, e, w);
}

/// <summary>The table of every action kind with its result matcher; an action kind without a matcher has no entry
/// and <see cref="ActionSystem.Issue"/> refuses it, so "wire an action = wire its result" is enforced at one place.</summary>
public static class ActionCatalog
{
    private static readonly ActionSpec?[] Specs = new ActionSpec?[64];
    /// <summary>Resolved by the controller / procedure that runs the action (moves, procedures).</summary>
    public static readonly IResultMatcher Controller = new FnMatcher((_, _, _) => null);
    /// <summary>Fire-and-forget: resolved as acked when the intent is queued (the game sends no result).</summary>
    public static readonly IResultMatcher OnSend = new FnMatcher((_, _, _) => null);

    static ActionCatalog()
    {
        void S(ActionKind k, Resource r, IResultMatcher m, int ms) => Specs[(int)k] = new ActionSpec(k, r, m, TimeSpan.FromMilliseconds(ms));
        var cast = new FnMatcher((a, e, w) => e.Kind switch
        {
            InboundKind.SkillCastStart when e.A == a.Arg0 => (ActionState.Acked, (ushort)0),
            InboundKind.CastFail => (ActionState.Refused, (ushort)e.A),
            _ => null,
        });
        S(ActionKind.Cast, Resource.Cast, cast, 1500);
        S(ActionKind.CastGround, Resource.Cast, cast, 1500);
        S(ActionKind.Bash, Resource.Combat, new FnMatcher((a, e, w) =>
            (e.Kind is InboundKind.Damage or InboundKind.SwingStart) && e.Handle == w.Self.Handle && e.Handle2 == a.Arg0 ? (ActionState.Acked, (ushort)0) : null), 2500);
        S(ActionKind.StopBash, Resource.Combat, OnSend, 0);
        S(ActionKind.Target, Resource.Combat, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.EntityHp && e.Opcode == 0x2402 && e.Handle == a.Arg0 ? (ActionState.Acked, (ushort)0) : null), 1500);
        S(ActionKind.Untarget, Resource.Combat, OnSend, 0);
        S(ActionKind.Move, Resource.Movement, Controller, 60000);
        S(ActionKind.MoveDirect, Resource.Movement, Controller, 30000);
        S(ActionKind.Follow, Resource.Movement, Controller, 600000);
        S(ActionKind.Stop, Resource.Movement, OnSend, 0);
        S(ActionKind.UseItem, Resource.Inventory, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.ItemUseResult ? (e.A == 0x0700 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.A)) : null), 2000);
        S(ActionKind.Mount, Resource.Movement, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.Mount && e.A == 1 ? (ActionState.Acked, (ushort)0)
            : e.Kind == InboundKind.ItemUseResult && e.A != 0x0700 ? (ActionState.Refused, (ushort)e.A) : null), 6000);
        S(ActionKind.Dismount, Resource.Movement, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.Mount && e.A == 0 ? (ActionState.Acked, (ushort)0)
            : e.Kind == InboundKind.ItemUseResult && e.A != 0x0700 ? (ActionState.Refused, (ushort)e.A) : null), 6000);
        var stone = new FnMatcher((a, e, w) => e.Kind == InboundKind.StoneUse
            ? (e.A == a.Arg0 ? (ActionState.Acked, (ushort)0) : e.A >= 2 ? (ActionState.Refused, (ushort)e.B) : null) : null);
        S(ActionKind.StoneHp, Resource.Inventory, stone, 2000);
        S(ActionKind.StoneSp, Resource.Inventory, stone, 2000);
        // a gather (herb / ore / wood node): refused at its start when the answer is not 0x0B01; done when the game ends it
        // (GATHERCOMPLETE_ACK 0x0B01, ~4 s on the real client's own clock when its gather bar is not pressed - capture
        // AggroAndHerbs: start ack 172.01 s, complete 176.02 s); the node then drops its items (DROPEDITEM, its handle)
        S(ActionKind.Gather, Resource.Movement, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.GatherStartAck && e.Handle == a.Arg0 && e.A != 0x0B01 ? (ActionState.Refused, (ushort)e.A)
            : e.Kind == InboundKind.GatherCompleteAck && e.Handle == a.Arg0 ? (e.A == 0x0B01 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.A))
            : null), 12000);
        S(ActionKind.Loot, Resource.Inventory, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.PickAck ? (e.C == 0x0341 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.C)) : null), 2000);
        S(ActionKind.Buy, Resource.Npc, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.BuySellAck && e.B == 0 ? (e.A == 0x0201 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.A)) : null), 2000);
        S(ActionKind.Sell, Resource.Npc, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.BuySellAck && e.B == 1 ? (e.A == 0x0381 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.A)) : null), 2000);
        S(ActionKind.OpenShop, Resource.Npc, Controller, 6000);
        S(ActionKind.UpgradeAtNpc, Resource.Npc, Controller, 15000);
        // soul stones: HP_BUY_ACK / SP_BUY_ACK carry the new total; BUYFAIL the reason
        S(ActionKind.BuyStones, Resource.Npc, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.StoneReserve && e.A == a.Arg0 ? (ActionState.Acked, (ushort)0)
            : e.Kind == InboundKind.StoneUse && e.A == 3 ? (ActionState.Refused, (ushort)e.B) : null), 3000);
        // equipping: EQUIPCHANGE puts the item into its equipment slot; EQUIP_ACK other than 0x0281 is the refusal (without
        // it every refusal timed out and was asked again: L1Archer 11 equips seated in the tent, and a Steel Crossbow every
        // 3 s for minutes, 00:10-00:13)
        S(ActionKind.Equip, Resource.Inventory, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.ItemCell && e.Opcode == 0x3002 && e.A == 8 && e.C == a.Arg1 ? (ActionState.Acked, (ushort)0)
            : e.Kind == InboundKind.EquipAck && e.A != 0x0281 ? (ActionState.Refused, (ushort)e.A) : null), 3000);
        // EMPOWALLOC: answered by its ack for that skill; GameRules.EmpowAllocOk is done (seen live: NextA's 8 asks were all
        // answered 0x0881 and the skill list sent next showed the 8 points placed, 21 -> 13 free, 14:48-14:49); the
        // allocation is added on the bot's side when done
        S(ActionKind.Empower, Resource.None, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.EmpowerAck && e.A == a.Arg0 ? (e.B == GameRules.EmpowAllocOk ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.B)) : null), 3000);
        S(ActionKind.StatPoint, Resource.None, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.StatPointSpent && e.A == a.Arg0 ? (ActionState.Acked, (ushort)0)
            : e.Kind == InboundKind.StatPointRefused ? (ActionState.Refused, (ushort)e.A) : null), 3000);
        // a move between the bag and storage (ITEM_RELOC_REQ): done when the source cell changes; RELOC_ACK other than
        // 0x0241 is the refusal (0x0241 without the source cell changing is not done: it times out)
        S(ActionKind.StorageMove, Resource.Npc, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.ItemCell && e.B >= 0 && e.A == a.Arg0 >> 10 && e.B == (a.Arg0 & 0x3FF) ? (ActionState.Acked, (ushort)0)
            : e.Kind == InboundKind.RelocAck && e.A != 0x0241 ? (ActionState.Refused, (ushort)e.A) : null), 3000);
        // trade steps: each resolves on its own ack / fail (TradeDecoder commands); a trade that ends while a step is
        // pending refuses the step with the ending command (11 / 12 cancelled, 35 failed, 4 / 7 / 8 the proposal died)
        static FnMatcher T(int ok, int fail, Func<ActionRecord, InboundEvent, bool>? match = null) => new((a, e, w) =>
            e.Kind != InboundKind.TradeEvent ? null
            : e.A == ok && (match is null || match(a, e)) ? (ActionState.Acked, (ushort)0)
            : e.A == fail ? (ActionState.Refused, (ushort)e.B)
            : e.A is 4 or 7 or 8 or 11 or 12 or 35 ? (ActionState.Refused, (ushort)(0x4C00 | e.A)) : null);
        S(ActionKind.TradePropose, Resource.Npc, T(9, 4), 30000);
        S(ActionKind.TradeAnswer, Resource.Npc, T(9, -1), 10000);
        S(ActionKind.TradeOfferItem, Resource.Npc, T(15, 14, (a, e) => e.B == a.Arg0), 5000);
        S(ActionKind.TradeTakeBack, Resource.Npc, T(19, 18, (a, e) => e.B == a.Arg0), 5000);
        S(ActionKind.TradeOfferMoney, Resource.Npc, T(23, 22), 5000);
        S(ActionKind.TradeLock, Resource.Npc, T(27, 26), 5000);
        // the trade may complete before our own DECIDE_ACK arrives (seen live: the partner decided first, COMPLETE came
        // in place of the ack)
        var decide = T(33, 32);
        S(ActionKind.TradeConfirm, Resource.Npc, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.TradeEvent && e.A == 36 ? (ActionState.Acked, (ushort)0) : decide.Match(a, e, w)), 5000);
        S(ActionKind.TradeCancel, Resource.None, new FnMatcher((a, e, w) => e.Kind == InboundKind.TradeEvent && e.A is 7 or 8 or 11 or 12 ? (ActionState.Acked, (ushort)0) : null), 5000);
        // production: one cast makes one lot (PRODUCE_MAKE 0x0B01), refused by its code; choosing a field answers 0x0B01
        S(ActionKind.Produce, Resource.Cast, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.ProduceMade ? (e.B == 0x0B01 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.B))
            : e.Kind == InboundKind.ProduceFail ? (ActionState.Refused, (ushort)e.A) : null), 10000);
        S(ActionKind.ProductField, Resource.None, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.ProduceField && e.A == a.Arg0 ? (e.B == 0x0B01 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.B)) : null), 3000);
        S(ActionKind.Split, Resource.Inventory, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.SplitAck ? (e.A == 0x0441 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.A)) : null), 3000);
        // pitch (Arg0 1) / fold (Arg0 0) the rest tent: its ack carries 0x0A81 or why not
        S(ActionKind.Tent, Resource.Movement, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.Tent && e.A == a.Arg0 ? (e.B == 0x0A81 ? (ActionState.Acked, (ushort)0) : (ActionState.Refused, (ushort)e.B)) : null), 4000);
        // the client's bag auto-arrange (stacks loose items together, compacts): resolved by its answer, whatever the code
        // (0x30A8 is what the real client's sort receives)
        // the upgrade answer is a code for every outcome (success, failed, -1, destroyed, refused): the matcher acks on any
        // of them and the code says which; the outcome is the caller's to read
        S(ActionKind.Upgrade, Resource.Inventory, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.UpgradeAck ? (e.A == 0x08C3 || e.A == 0x08C5 || e.A == 0x08C6 || e.A == 0x08C7 ? ActionState.Acked : ActionState.Failed, (ushort)Math.Max(0, e.A)) : null), 8000);
        S(ActionKind.BagSort, Resource.Inventory, new FnMatcher((a, e, w) =>
            e.Kind == InboundKind.SortAck ? (ActionState.Acked, (ushort)Math.Max(0, e.A)) : null), 4000);
        S(ActionKind.Talk, Resource.Npc, Controller, 20000);
        S(ActionKind.Storage, Resource.Npc, Controller, 6000);
        S(ActionKind.Gate, Resource.Movement, Controller, 20000);
        S(ActionKind.Travel, Resource.Movement, Controller, 600000);
        S(ActionKind.Revive, Resource.None, Controller, 30000);
        S(ActionKind.Say, Resource.Chat, OnSend, 0);
        S(ActionKind.Whisper, Resource.Chat, OnSend, 0);
        S(ActionKind.MenuReply, Resource.Npc, OnSend, 0);
        S(ActionKind.Raw, Resource.None, OnSend, 0);
        S(ActionKind.PartyAccept, Resource.None, OnSend, 0);   // the member list that follows is the visible result
    }

    /// <summary>Spec of a kind, null when the kind has no result wiring yet.</summary>
    public static ActionSpec? Get(ActionKind kind) => Specs[(int)kind];
    /// <summary>All specs.</summary>
    public static IReadOnlyList<ActionSpec> All => Specs.Where(s => s is not null).ToList()!;
}

/// <summary>Creates actions, tracks them, resolves them from inbound events, times them out. Tick thread only.</summary>
public sealed class ActionSystem
{
    private readonly ActionRecord[] _t;
    private readonly int[] _pending = new int[256];
    private int _pendingN;
    private int _next = 1;
    private readonly OutboundRing _out;
    private readonly Resource[] _claims = new Resource[16];
    private long _now;
    /// <summary>Events (set by the agent).</summary>
    public BrainEventBus? Events { get; set; }
    /// <summary>World (for matchers).</summary>
    public WorldState? World { get; set; }
    /// <summary>Logger (set by the agent).</summary>
    public BotLogger? Log { get; set; }
    /// <summary>Issued / resolved counters.</summary>
    public long Issued, Resolved;

    /// <summary>Create for one bot.</summary>
    public ActionSystem(OutboundRing outbound, int capacity = 1024) { _out = outbound; _t = new ActionRecord[capacity]; }

    /// <summary>The tick's clock (set at tick start).</summary>
    public long Now { get => _now; set => _now = value; }

    /// <summary>Queue an action with its intents; returns <see cref="ActionId.None"/> with <see cref="LastRejection"/>
    /// when it cannot be queued.</summary>
    public ActionId Issue(ActionKind kind, byte layer, long arg0, long arg1, ReadOnlySpan<Intent> intents, int timeoutMs = -1)
    {
        var spec = ActionCatalog.Get(kind);
        if (spec is null) return Reject(LocalRefusal.UnknownSkill);
        if (!_out.LinkUp) return Reject(LocalRefusal.LinkDown);
        if (Preempted(layer, spec.Resource)) return Reject(LocalRefusal.Preempted);
        if (_out.Free < intents.Length) return Reject(LocalRefusal.QueueFull);
        var id = New(kind, layer, arg0, arg1, timeoutMs >= 0 ? timeoutMs : (int)spec.BaseTimeout.TotalMilliseconds);
        for (var i = 0; i < intents.Length; i++)
        {
            var it = intents[i]; it.ActionId = id.Value;
            if (_out.TryEnqueue(it)) Told(it);
        }
        ref var r = ref Slot(id.Value);
        r.State = ActionState.Sent; r.SentAt = _now;
        if (ReferenceEquals(spec.Matcher, ActionCatalog.OnSend)) Resolve(id, ActionState.Acked, 0);
        return id;
    }

    /// <summary>Start an action that a controller or procedure resolves (no intents now).</summary>
    public ActionId Begin(ActionKind kind, byte layer, long arg0, long arg1, int timeoutMs = -1)
    {
        var spec = ActionCatalog.Get(kind);
        if (spec is null) return Reject(LocalRefusal.UnknownSkill);
        if (!_out.LinkUp) return Reject(LocalRefusal.LinkDown);
        if (Preempted(layer, spec.Resource)) return Reject(LocalRefusal.Preempted);
        var id = New(kind, layer, arg0, arg1, timeoutMs >= 0 ? timeoutMs : (int)spec.BaseTimeout.TotalMilliseconds);
        ref var r = ref Slot(id.Value);
        r.State = ActionState.Sent; r.SentAt = _now;
        return id;
    }

    /// <summary>Enqueue an intent outside any action (controllers' housekeeping: STOP after a leg, re-arm a bash).</summary>
    public bool Send(in Intent intent)
    {
        if (!_out.LinkUp || !_out.TryEnqueue(intent)) return false;
        Told(intent);
        return true;
    }

    /// <summary>The last position of ours a packet told the game: a move's from, a STOP's spot (MOVEFAIL is measured
    /// against it).</summary>
    public (uint X, uint Y) LastToldPos { get; private set; }
    /// <summary>Was that packet a STOP? A MOVEFAIL then answers the stop, not a leg.</summary>
    public bool LastToldStop { get; private set; }
    private void Told(in Intent it)
    {
        if (it.Opcode is not (IntentEncoder.OpStop or IntentEncoder.OpMoveRun or IntentEncoder.OpMoveWalk)) return;
        var p = it.Payload;
        if (p.Length < 8) return;
        LastToldPos = (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p), System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(p[4..]));
        LastToldStop = it.Opcode == IntentEncoder.OpStop;
    }

    private ActionId New(ActionKind kind, byte layer, long a0, long a1, int timeout)
    {
        var id = _next++;
        ref var r = ref Slot(id);
        r = new ActionRecord { Id = id, Kind = kind, State = ActionState.Queued, Layer = layer, QueuedAt = _now, Arg0 = a0, Arg1 = a1, Deadline = timeout > 0 ? _now + timeout : long.MaxValue };
        if (_pendingN < _pending.Length) _pending[_pendingN++] = id;
        Issued++;
        return new ActionId(id);
    }

    private ref ActionRecord Slot(int id) => ref _t[id % _t.Length];

    private ActionId Reject(LocalRefusal why) { LastRejection = why; return ActionId.None; }

    /// <summary>Queue a locally refused action so the brain sees a handle with the reason.</summary>
    public ActionId Refuse(ActionKind kind, byte layer, LocalRefusal reason)
    {
        var id = New(kind, layer, 0, 0, 0);
        Resolve(id, ActionState.Refused, (ushort)reason);
        return id;
    }

    /// <summary>Record of an action (a default record with Id 0 when unknown / evicted).</summary>
    public ActionRecord Get(ActionId id)
    {
        if (id.Value <= 0) return default;
        var r = Slot(id.Value);
        return r.Id == id.Value ? r : default;
    }

    /// <summary>Move a pending action's deadline later (never earlier): a walk learns its real length once its path is planned.</summary>
    public void ExtendDeadline(ActionId id, long deadline)
    {
        if (id.Value <= 0) return;
        ref var r = ref Slot(id.Value);
        if (r.Id == id.Value && r.Deadline < deadline) r.Deadline = deadline;
    }

    /// <summary>Resolve (controllers, procedures, matchers).</summary>
    public void Resolve(ActionId id, ActionState state, ushort code)
    {
        if (id.Value <= 0) return;
        ref var r = ref Slot(id.Value);
        if (r.Id != id.Value || !r.Pending) return;
        r.State = state; r.Code = code; r.ResolvedAt = _now;
        for (var i = 0; i < _pendingN; i++) if (_pending[i] == id.Value) { _pending[i] = _pending[--_pendingN]; break; }
        Resolved++;
        Events?.Raise(EventKind.ActionResolved, id.Value, (long)state);
        if (r.Kind is ActionKind.Cast or ActionKind.CastGround) Events?.Raise(EventKind.CastResult, r.Arg0, code);
        if (state is ActionState.Refused or ActionState.TimedOut or ActionState.Failed && Log is { } log && log.IsEnabled(LogCategory.Core, LogLevel.Info))
            log.Log(LogCategory.Core, LogLevel.Info, $"action {id.Value} {r.Kind}({r.Arg0},{r.Arg1}) {state} 0x{code:X4} {ErrorCodes.Describe(code)}");
        // the same request answered the same refusal again and again is a loop, whatever asked for it (NextA offered one
        // item 4-6 times a minute for 30 minutes, every one refused 0x038F): said loudly at the third in a row
        var key = (r.Kind, r.Arg0, r.Arg1, state, code);
        if (state is ActionState.Refused or ActionState.Failed && key == _lastRefusal) RefusalStreak++;
        else { _lastRefusal = state is ActionState.Refused or ActionState.Failed ? key : default; RefusalStreak = _lastRefusal == default ? 0 : 1; }
        if (RefusalStreak == SameRefusalLoop && Log is { } l2)
            l2.Log(LogCategory.Core, LogLevel.Crit, $"REPEATED REFUSAL: {r.Kind}({r.Arg0},{r.Arg1}) {state} 0x{code:X4} {ErrorCodes.Describe(code)} {SameRefusalLoop} times in a row - the caller is looping on an answer it does not act on");
    }
    private (ActionKind, long, long, ActionState, ushort) _lastRefusal;
    /// <summary>Identical refusals in a row so far.</summary>
    public int RefusalStreak { get; private set; }
    /// <summary>The streak called a loop (bot behaviour: twice can be a retry after a fix, a third identical answer means
    /// nothing changed between the tries).</summary>
    public const int SameRefusalLoop = 3;

    /// <summary>Match an inbound event against pending actions.</summary>
    public void Apply(in InboundEvent evt)
    {
        if (_pendingN == 0 || World is null) return;
        for (var i = _pendingN - 1; i >= 0; i--)
        {
            if (i >= _pendingN) continue;
            var id = _pending[i];
            ref var r = ref Slot(id);
            var spec = ActionCatalog.Get(r.Kind);
            if (spec is null || ReferenceEquals(spec.Matcher, ActionCatalog.Controller)) continue;
            if (spec.Matcher.Match(r, evt, World) is { } m)
            {
                Resolve(new ActionId(id), m.State, m.Code);
                if (evt.Kind == InboundKind.CastFail) break;   // one refusal resolves one cast
            }
        }
    }

    /// <summary>Time out stale actions (tick step 3); a link going down fails everything pending.</summary>
    public void Advance(long nowMs)
    {
        _now = nowMs;
        for (var i = _pendingN - 1; i >= 0; i--)
        {
            if (i >= _pendingN) continue;
            var id = _pending[i];
            ref var r = ref Slot(id);
            // trips span map changes, and a change to another zone server takes the link down for the reconnect: their
            // procedures judge the outcome themselves
            if (!_out.LinkUp && Slot(id).Kind is not (ActionKind.Travel or ActionKind.Gate)) Resolve(new ActionId(id), ActionState.Failed, (ushort)LocalRefusal.LinkDown);
            else if (nowMs > r.Deadline) Resolve(new ActionId(id), ActionState.TimedOut, 0);
        }
    }

    /// <summary>Cancel if pending.</summary>
    public bool Cancel(ActionId id)
    {
        var r = Get(id);
        if (r.Id == 0 || !r.Pending) return false;
        Resolve(id, ActionState.Cancelled, 0);
        return true;
    }

    /// <summary>Cancel every pending action a brain layer issued (layer 0, the operator, is kept); returns the count.</summary>
    public int CancelBrainActions()
    {
        var n = 0;
        for (var i = _pendingN - 1; i >= 0; i--)
        {
            if (i >= _pendingN) continue;
            var id = _pending[i];
            if (Slot(id).Layer != 0) { Resolve(new ActionId(id), ActionState.Cancelled, 0); n++; }
        }
        return n;
    }

    /// <summary>Newest unresolved action of a kind.</summary>
    public ActionId Pending(ActionKind kind)
    {
        var best = -1;
        for (var i = 0; i < _pendingN; i++) { var id = _pending[i]; if (Slot(id).Kind == kind && id > best) best = id; }
        return new ActionId(best);
    }

    /// <summary>Pending actions (debugger).</summary>
    public int PendingCount => _pendingN;
    /// <summary>The last N records, newest first (debugger; allocates, off the tick).</summary>
    public IReadOnlyList<ActionRecord> Recent(int n)
    {
        var o = new List<ActionRecord>(n);
        for (var id = _next - 1; id > 0 && id > _next - 1 - _t.Length && o.Count < n; id--)
        {
            var r = Slot(id);
            if (r.Id == id) o.Add(r);
        }
        return o;
    }

    /// <summary>Reason of the last Issue that returned None.</summary>
    public LocalRefusal LastRejection { get; private set; }
    /// <summary>Resource claims per layer index (0 = highest priority), set by the brain after transitions.</summary>
    public void SetClaims(byte layer, Resource claims) { if (layer < _claims.Length) _claims[layer] = claims; }
    /// <summary>Claims of a layer.</summary>
    public Resource Claims(byte layer) => layer < _claims.Length ? _claims[layer] : Resource.None;
    /// <summary>Is a resource claimed by a layer above <paramref name="layer"/>?</summary>
    public bool Preempted(byte layer, Resource resource)
    {
        if (resource == Resource.None) return false;
        for (var i = 0; i < layer && i < _claims.Length; i++) if ((_claims[i] & resource) != 0) return true;
        return false;
    }
}

/// <summary>Text for result codes: local refusals and the game's common refusal codes (as observed on the wire).</summary>
public static class ErrorCodes
{
    /// <summary>Describe a code.</summary>
    public static string Describe(ushort code) => code switch
    {
        0 => "ok",
        (ushort)LocalRefusal.LinkDown => "link down",
        (ushort)LocalRefusal.Preempted => "resource claimed by a higher layer",
        (ushort)LocalRefusal.UnknownSkill => "unknown skill / action",
        (ushort)LocalRefusal.NotReady => "not ready",
        (ushort)LocalRefusal.OutOfRange => "out of range",
        (ushort)LocalRefusal.Moving => "moving",
        (ushort)LocalRefusal.Mounted => "mounted",
        (ushort)LocalRefusal.Busy => "busy (procedure running)",
        (ushort)LocalRefusal.QueueFull => "outbound queue full",
        (ushort)LocalRefusal.InvalidTarget => "invalid target",
        (ushort)LocalRefusal.NoPath => "no path",
        (ushort)LocalRefusal.MoveFailed => "move refused",
        (ushort)LocalRefusal.Desync => "position desync",
        (ushort)LocalRefusal.NotInWorld => "not in the world",
        (ushort)LocalRefusal.Dead => "dead",
        0x0FC0 => "cast refused: not in battle mode / state",
        0x0FC4 => "cast refused: casting another skill now",
        0x0FC6 => "cast refused: incorrect skill",
        0x0FCA => "cast refused: out of range",
        0x0FD1 => "cast refused: an attack block on the line to the target",
        0x0282 => "equip refused: the item cannot be equipped (now)",
        // QUEST_SELECT_START_ACK: the quest is unknown to the game or its state with this NPC does not let us start it now
        // (an event quest outside its event: L1Mage travelled back to 65481 every 30 min, 00:19 / 00:49)
        0x0B47 => "quest not offered by the NPC now",
        0x0293 => "equip refused: remove the weapon skin first",
        0x0FC8 => "cast refused: cannot use the skill yet (cooldown)",
        0x0FC1 => "cast refused: right after our map entry",
        0x0FC9 => "cast refused: not enough SP",
        0x0FCB => "cast refused: cannot find the target",
        0x0FCD => "cast refused: the game will not start it now - a target that spawned moments ago, or a stun still on (\"Skill has not been finished normally.\")",
        0x0FD5 => "cast refused: not enough SP",
        0x0FDC => "cast refused: not enough HP",
        0x0700 => "item used",
        0x0381 => "sold",
        0x0201 => "bought",
        0x020F => "buy refused: lack of coins (a coin-priced item)",
        0x0341 => "picked up",
        0x0346 => "bag full",
        0x0241 => "moved",
        0x0441 => "split",
        0x30A8 => "bag arranged",
        0x30AA => "bag arrange refused: only the inventory window should be open",
        0x30AB => "bag arrange refused: a non-movable item is in the bag (the summoned mount's)",
        0x08C3 => "upgrade succeeded (+1)",
        0x08C5 => "upgrade failed, nothing lost",
        0x08C6 => "upgrade failed, the item lost a level",
        0x08C7 => "upgrade failed, the item was destroyed",
        0x08C9 => "upgrade refused, nothing consumed",
        0x08D9 => "upgrade answered 0x08D9 (seen once with a Blessed Xir; meaning not known)",
        0x0A81 => "tent ok",
        0x0A82 => "tent: not in this mode (moving, mounted, busy)",
        0x0A83 => "tent: too near an NPC or another tent",
        0x0A84 => "tent: not on this map",
        0x0A85 => "tent: no mini-house skin",
        0x0A86 => "tent: not while feared",
        0x0701 => "not usable now: an abnormal state is on us (\"Cannot use the item due to an Abnormal State.\" - seen: a mount summon 10 s into a goblin fight)",
        0x070B => "the skill is learned already (seen: a second book of a skill just learned)",
        0x0717 => "the recipe's production field is not chosen (seen: read after choosing the field)",
        0x0B01 => "made / chosen",
        0x024A => "the item cannot go there",
        // the mount refusals: the client's texts where it has one; 0x10C3 has none (refused silently)
        0x10C2 => "mount: not yet (\"Cannot use the item yet.\")",
        0x10C3 => "mount: not now - still in a fight (battle mode, our last swing not over) or not standing free; seen 0.4 s after a kill, taken 3 s later",
        0x10C4 => "mount: not in this place or while casting (\"Only available within Estate.\")",
        0x10C8 => "mount: not on this map (\"You cannot summon in this area.\")",
        0x10C9 => "mount: its hunger is at the limit (\"Mover's Hunger Point has reached its limit.\")",
        0x10CA => "mount: no riding skill (\"You must obtain Riding Skill in order to summon Mover(s).\")",
        _ => "",
    };
}

/// <summary>Procedure kinds (multi-packet interactions).</summary>
public enum ProcedureKind : byte { OpenShop, QuestDialogue, GateHop, Dismount, Revive, Trade, Tent, Storage, Travel, Upgrade, TownPortal }

/// <summary>Procedure outcome.</summary>
public enum ProcedureStatus : byte { Running, Succeeded, Failed, Cancelled }

/// <summary>A resumable C# state machine stepped once per tick; it never waits.</summary>
public interface IProcedure
{
    /// <summary>Kind.</summary>
    ProcedureKind Kind { get; }
    /// <summary>Current step name (for the debugger).</summary>
    string Step { get; }
    /// <summary>Status.</summary>
    ProcedureStatus Status { get; }
    /// <summary>Failure reason when failed.</summary>
    string? FailReason { get; }
    /// <summary>The game's code that failed it (0 none): resolves the procedure's action, so the brain reads why.</summary>
    ushort FailCode { get; }
    /// <summary>When the current step began (ms).</summary>
    long StepSince { get; }
    /// <summary>Advance: look at new events/state, issue intents, update status.</summary>
    void Advance(AgentContext ctx);
    /// <summary>Feed one inbound event.</summary>
    void Apply(in InboundEvent evt, AgentContext ctx);
    /// <summary>Abort.</summary>
    void Cancel();
    /// <summary>Fail for an exception a step threw (the runner catches it).</summary>
    void Fault(Exception e);
    /// <summary>The action this procedure resolves.</summary>
    ActionId Action { get; set; }
}

/// <summary>Base for procedures: steps with deadlines, status plumbing.</summary>
public abstract class ProcedureBase : IProcedure
{
    /// <inheritdoc/>
    public abstract ProcedureKind Kind { get; }
    /// <inheritdoc/>
    public string Step { get; private set; } = "start";
    /// <inheritdoc/>
    public ProcedureStatus Status { get; protected set; }
    /// <inheritdoc/>
    public string? FailReason { get; protected set; }
    /// <inheritdoc/>
    public ushort FailCode { get; protected set; }
    /// <summary>The procedure ended because another layer took what it needed (its walk was cancelled: a fight, the mount,
    /// a rest), not because the game refused it - a caller counting failures does not count this one.</summary>
    public bool Interrupted { get; protected set; }
    /// <inheritdoc/>
    public long StepSince { get; private set; }
    /// <inheritdoc/>
    public ActionId Action { get; set; }
    /// <summary>Deadline of the current step.</summary>
    protected long Deadline;
    /// <inheritdoc/>
    public abstract void Advance(AgentContext ctx);
    /// <inheritdoc/>
    public abstract void Apply(in InboundEvent evt, AgentContext ctx);
    /// <inheritdoc/>
    public void Cancel() { if (Status == ProcedureStatus.Running) { Status = ProcedureStatus.Cancelled; FailReason = "cancelled"; } }
    /// <summary>Go to a step with a timeout.</summary>
    protected void Go(string step, AgentContext ctx, int timeoutMs) { Step = step; StepSince = ctx.Now; Deadline = ctx.Now + timeoutMs; }
    /// <summary>Did the step time out?</summary>
    protected bool Expired(AgentContext ctx) => ctx.Now > Deadline;
    /// <summary>The layer that started this procedure: its moves are that layer's, not the host's (layer 0). Issued as
    /// layer 0 every travel leg outranked the ride layer and cancelled each mount summon - NextA walked every trip on
    /// foot through the mobs, the summon stopping it every 20 s (21:23 - 08:35).</summary>
    protected byte OwnerLayer(AgentContext ctx) => Action.Value > 0 ? ctx.Actions.Get(Action).Layer : (byte)0;
    /// <summary>Fail the procedure with a reason.</summary>
    protected void Fail(string reason) { if (Status == ProcedureStatus.Running) { Status = ProcedureStatus.Failed; FailReason = reason; } }
    /// <summary>Fail the procedure for an exception its step threw (the runner catches it: see ProcedureRunner.Run).</summary>
    public void Fault(Exception e) => Fail($"{e.GetType().Name} in step {Step}: {e.Message}");
    /// <summary>Fail with the game's code (the action resolves with it).</summary>
    protected void Fail(string reason, int code) { if (Status == ProcedureStatus.Running) { FailCode = (ushort)code; Fail(reason); } }
    /// <summary>At an NPC or gate about to be clicked: get off the mount first (the mount item used again; a mounted
    /// rider's click is ignored) and wait in step "dismount", which returns to "click". True while getting off. Only at
    /// the click: getting off before the walk sent every mounted flee through a gate on foot at a third of the speed it
    /// was priced at (NextA 19:19:57 and 19:20:17, EldCem01: 1,051 u at 120 u/s with "3.1 s at 335 u/s", died).</summary>
    protected bool GetOffToClick(AgentContext ctx)
    {
        if (!ctx.World.Self.Mounted) return false;
        var m = Mounts.FindMount(ctx);
        if (m < 0) { Fail("mounted, and no mount item in the bag to get off with"); return true; }
        ctx.Actions.Send(IntentEncoder.UseItem((byte)m, 9, Action.Value));
        Go("dismount", ctx, 8000);
        return true;
    }
    /// <summary>Succeed.</summary>
    protected void Done() { if (Status == ProcedureStatus.Running) Status = ProcedureStatus.Succeeded; }
}

/// <summary>Enhance an item at a smith the way the game client does: END_OF_TRADE -> NPCCLICK -> the smith's NPC menu
/// (NPCMENUOPEN_REQ) is left OPEN, unanswered -> ITEM_UPGRADE_REQ -> ITEM_UPGRADE_ACK {code} -> END_OF_TRADE. (Answering
/// the menu opens the shop list instead, and an upgrade sent from the shop state was answered 0x08D7: NextA, 05:42.)
/// Succeeds on an outcome code (+1, failed, -1, destroyed) and fails on a refusal; the code is Bag.LastUpgradeCode.</summary>
public class UpgradeAtNpcProcedure(int npcHandle, byte itemSlot, byte stoneSlot, byte left, byte right, byte middle) : ProcedureBase
{
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.Upgrade;
    private bool _started;
    private ActionId _walk = ActionId.None;

    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        if (!_started)
        {
            if (Camp.FoldFirst(ctx, Action.Value)) return;
            if (Camp.NotClickable(ctx, npcHandle) is { } why) { Fail(why); return; }
            if (!Camp.Approach(ctx, npcHandle, ref _walk, out var wf, OwnerLayer(ctx))) { if (wf is not null) Fail(wf); return; }
            _started = true;
            ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value));
            ctx.World.Bag.StorageOpenAt = -1;
            Camp.Click(ctx, npcHandle, Action.Value);
            Go("awaitMenu", ctx, Camp.AnswerTimeoutMs(ctx, 5000));
            return;
        }
        if (Expired(ctx)) Fail($"upgrade at npc {npcHandle}: nothing in step {Step}");
    }

    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx)
    {
        switch (e.Kind)
        {
            // the smith's window: its NPC menu, or a quest page when it has a quest for us (Blacksmith James, 05:51:43)
            case InboundKind.NpcMenu when Step == "awaitMenu":
            case InboundKind.QuestDialog when Step == "awaitMenu" && e.B == 2:
                ctx.Actions.Send(IntentEncoder.Upgrade(itemSlot, stoneSlot, left, right, middle, Action.Value));
                ctx.Log.Log(LogCategory.Item, LogLevel.Note, $"upgrade: smith window open ({(e.Kind == InboundKind.NpcMenu ? "menu" : "quest page")} {e.A}), sending ITEM_UPGRADE_REQ item slot {itemSlot}, stone slot {stoneSlot}, safety {left}/{right}/{middle}");
                Go("awaitAnswer", ctx, 8000);
                break;
            case InboundKind.UpgradeAck when Step == "awaitAnswer":
                ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value));
                if (e.A is 0x08C3 or 0x08C5 or 0x08C6 or 0x08C7) Done();
                else Fail($"upgrade refused 0x{e.A:X4} {ErrorCodes.Describe((ushort)e.A)}");
                break;
        }
    }
}

/// <summary>Open an NPC's shop: END_OF_TRADE -> NPCCLICK -> answer the NPC menu (or a server menu) -> the shop list.</summary>
public class OpenShopProcedure(int npcHandle, int menuReply = 1) : ProcedureBase
{
    /// <summary>The NPC role a shop window shows (the SHOPOPEN* opcode): weapon = smith, skill = skill master,
    /// soul stone = healer, item = merchant (npc role bits as in the Lua `npc.*` constants).</summary>
    public static int RoleOfShop(int opcode) => opcode switch
    {
        0x3C03 or 0x3C09 => 8,    // SHOPOPENWEAPON / TABLE_WEAPON
        0x3C04 or 0x3C0A => 4,    // SHOPOPENSKILL / TABLE_SKILL
        0x3C05 => 2,              // SHOPOPENSOULSTONE
        0x3C08 => 16,             // MENU_OPENSTORAGE (the storage keeper)
        _ => 1,                   // SHOPOPENITEM / TABLE_ITEM
    };

    /// <summary>NPC handle.</summary>
    public int NpcHandle { get; } = npcHandle;
    /// <summary>Unanswered clicks from within reach (host-wide) after which an NPC is known to sell nothing (bot behaviour:
    /// one silence can be a lost packet, two from separate tries are the NPC).</summary>
    public const int SilentClicks = 2;
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.OpenShop;
    private bool _started;
    private ActionId _walk = ActionId.None;

    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        if (!_started)
        {
            if (Camp.FoldFirst(ctx, Action.Value)) return;
            if (Camp.NotClickable(ctx, NpcHandle) is { } why) { Fail(why); return; }
            if (!Camp.Approach(ctx, NpcHandle, ref _walk, out var wf, OwnerLayer(ctx))) { if (wf is not null) Fail(wf); return; }
            _started = true;
            ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value));
            ctx.World.Bag.StorageOpenAt = -1;
            Camp.Click(ctx, NpcHandle, Action.Value);
            Go("awaitMenuOrShop", ctx, Camp.AnswerTimeoutMs(ctx, 5000));
            return;
        }
        if (Expired(ctx))
        {
            // the NPC answered (its menu, which we answered) and no shop came: it sells nothing - known to every bot of the
            // host from now on (role 0, kept in the NPC knowledge). Each bot probed every town NPC for itself: three L1 bots
            // clicked the same ~40 Eld NPCs for 10 min each, no fight between them (19:40-19:50). A click nothing answered
            // (a silent refusal) proves nothing and is not kept.
            if (Step == "awaitShop" && ctx.World.Entities.SlotOf(NpcHandle) >= 0) Learn(ctx, 0);
            // ... but an NPC that stays silent to clicks from within reach, twice over (any bots: each bot asks a town NPC
            // once), has nothing behind it either: guards, gates and flavour NPCs. Kept per bot only, every bot clicked them
            // all for itself - L1Joker's two book tours, 'no shop list ... in step awaitMenuOrShop' (04:34, 05:58-06:02)
            else if (Step == "awaitMenuOrShop" && ctx.World.Entities.SlotOf(NpcHandle) is var ss and >= 0
                     && ctx.Knowledge.NpcSilent(ctx.World.Entities.MobId(ss)) >= SilentClicks)
            {
                Learn(ctx, 0);
                ctx.Log.Log(LogCategory.Item, LogLevel.Info, $"shop: npc {ctx.World.Entities.MobId(ss)} answered no click from within reach {SilentClicks} times: known to sell nothing");
            }
            Fail($"no shop list from npc {NpcHandle} in step {Step}");
        }
    }

    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx)
    {
        switch (e.Kind)
        {
            case InboundKind.NpcMenu:
                ctx.Actions.Send(IntentEncoder.Reply(IntentEncoder.OpNpcMenuAck, (byte)menuReply, Action.Value));
                ctx.Log.Log(LogCategory.Item, LogLevel.Info, $"shop: npc menu (mob {e.A}) answered {menuReply}");
                Go("awaitShop", ctx, 5000);
                break;
            // an NPC with a quest for us answers the click with a quest page instead of its menu; the game client then
            // opens the shop with the menu answer all the same (captured: click -> QUEST_SCRIPT SAY -> NPCMENUOPEN_ACK 1
            // -> SHOPOPENSOULSTONE)
            case InboundKind.QuestDialog when Step == "awaitMenuOrShop" && e.B == 2:
                ctx.Actions.Send(IntentEncoder.Reply(IntentEncoder.OpNpcMenuAck, (byte)menuReply, Action.Value));
                ctx.Log.Log(LogCategory.Item, LogLevel.Info, $"shop: quest page {e.A} instead of a menu: answered the menu {menuReply}");
                Go("awaitShop", ctx, 5000);
                break;
            case InboundKind.ServerMenu when e.Handle == NpcHandle && e.Options is { Length: > 0 } opts:
                var pick = opts[Math.Clamp(menuReply - 1, 0, opts.Length - 1)];
                ctx.Actions.Send(IntentEncoder.Reply(IntentEncoder.OpServerMenuAck, pick.Reply, Action.Value));
                ctx.Log.Log(LogCategory.Item, LogLevel.Info, $"shop: server menu '{e.Text}' answered {pick.Reply}={pick.Text}");
                Go("awaitShop", ctx, 5000);
                break;
            case InboundKind.ShopList when e.Handle == NpcHandle || e.Handle < 0:
                Learn(ctx, RoleOfShop((int)e.A));
                Opened(ctx, false);
                break;
            case InboundKind.StorageList:
                Learn(ctx, RoleOfShop(0x3C08));
                ctx.Log.Log(LogCategory.Item, LogLevel.Note, $"storage open at npc {NpcHandle}: page {e.C}/{e.B}, {e.X} items, {e.A} cen");
                Opened(ctx, true);
                break;
            case InboundKind.StorageFail:
                Fail($"the storage window was refused 0x{e.A:X4}");
                break;
        }
    }

    private void Learn(AgentContext ctx, int role) =>
        ctx.Knowledge.LearnNpcRole(ctx.World.Entities.SlotOf(NpcHandle) is var s and >= 0 ? ctx.World.Entities.MobId(s) : -1,
            role, ctx.World.Map.MapId, (uint)ctx.World.Self.Pos.X, (uint)ctx.World.Self.Pos.Y);

    /// <summary>The window arrived: a shop list or (<paramref name="storage"/>) the storage window.</summary>
    protected virtual void Opened(AgentContext ctx, bool storage) => Done();
}

/// <summary>Quest dialogue page by page: click the NPC, select the quest when the NPC lists several, answer every
/// SAY page with the answer the quest script needs to reach ACCEPT / DONE (derived from QuestData), stop at the
/// terminal command.</summary>
public sealed class QuestDialogueProcedure(int npcHandle, int questId, int rewardIndex) : ProcedureBase
{
    /// <summary>NPC handle (-1 = remote: pages already triggered).</summary>
    public int NpcHandle { get; } = npcHandle;
    /// <summary>Quest id (-1 = whatever the NPC offers).</summary>
    public int QuestId { get; } = questId;
    /// <summary>Reward choice (-1 none).</summary>
    public int RewardIndex { get; } = rewardIndex;
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.QuestDialogue;
    private bool _started, _selected;
    private ActionId _walk = ActionId.None;
    private int _selectCode = -1;
    private Dictionary<int, uint>? _answers;
    /// <summary>Pages answered.</summary>
    public int Pages { get; private set; }
    /// <summary>The terminal command seen (6 accept, 10 done, 1 end), -1 none.</summary>
    public int Terminal { get; private set; } = -1;
    /// <summary>The quest the NPC went on with in the same talk after ours was done (its chain's next), -1 none.</summary>
    public int Chained { get; private set; } = -1;
    private bool _awaitChain;
    /// <summary>After our quest's DONE, how long the talk stays for the pages of a quest the NPC goes on with (bot
    /// behaviour: the next quest's first page came in the same batch as the DONE).</summary>
    public const int ChainWaitMs = 1500;

    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        if (!_started)
        {
            if (NpcHandle >= 0 && Camp.FoldFirst(ctx, Action.Value)) return;
            if (NpcHandle >= 0 && Camp.NotClickable(ctx, NpcHandle) is { } why) { Fail(why); return; }
            if (NpcHandle >= 0 && !Camp.Approach(ctx, NpcHandle, ref _walk, out var wf, OwnerLayer(ctx))) { if (wf is not null) Fail(wf); return; }
            _started = true;
            if (QuestId >= 0 && ctx.Data.Quest(QuestId) is { } q) _answers = QuestScripts.MenuAnswers(q.Script);
            if (NpcHandle >= 0)
            {
                ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value)); ctx.World.Bag.StorageOpenAt = -1;
                Camp.Click(ctx, NpcHandle, Action.Value);
            }
            Go("awaitPage", ctx, Camp.AnswerTimeoutMs(ctx, 4000));
            return;
        }
        if (Expired(ctx))
        {
            if (Terminal >= 0 || (Pages > 0 && _selectCode < 0)) Done();
            // the NPC listed its quests but would not start ours: the server's answer to the selection says why
            else if (_selectCode >= 0) Fail($"quest {QuestId} not offered by the NPC: QUEST_SELECT_START_ACK 0x{_selectCode:X4}", _selectCode);
            else Fail($"no dialogue page in step {Step}");
        }
    }

    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx)
    {
        // QUEST_SELECT_START_ACK {npc, quest, code}: the answer to our pick from the NPC's quest list
        if (e.Kind == InboundKind.QuestAck && e.A == 0x4410 && _selected)
        {
            _selectCode = (int)e.B;
            ctx.Log.Log(LogCategory.Quest, LogLevel.Info, $"talk: quest {QuestId} selected at the NPC, answer 0x{e.B:X4}");
            return;
        }
        if (e.Kind == InboundKind.NpcMenu && QuestId >= 0 && !_selected)
        {
            _selected = true;
            ctx.Actions.Send(IntentEncoder.QuestSelectStart((ushort)e.A, (ushort)QuestId, Action.Value));
            ctx.Log.Log(LogCategory.Quest, LogLevel.Info, $"talk: npc menu (mob {e.A}) -> select quest {QuestId}");
            Go("awaitPage", ctx, 4000);
            return;
        }
        if (e.Kind == InboundKind.NpcMenu)
        {
            ctx.Actions.Send(IntentEncoder.Reply(IntentEncoder.OpNpcMenuAck, 1, Action.Value));
            Go("awaitPage", ctx, 4000);
            return;
        }
        if (e.Kind != InboundKind.QuestDialog) return;
        var quest = (int)e.A; var cmd = (int)e.B;
        if (cmd is 6 or 10 or 1)
        {
            if (QuestId < 0 || quest == QuestId || (Chained >= 0 && quest == Chained))
            {
                if (quest == QuestId || QuestId < 0) Terminal = cmd;
                ctx.Log.Log(LogCategory.Quest, LogLevel.Note, $"talk: quest {Q(ctx, quest)} {(cmd == 6 ? "ACCEPTED" : cmd == 10 ? "DONE" : "ended")}");
                // ours done: the NPC can go straight on with the next quest of its chain in the same talk - its first page
                // came in the same batch as the DONE ('Over Time and Space 2' -> 3), and the real client shows that page
                // for the player to click through. Ending here left it unanswered and the next quest never started
                // (NextA, Rou 22:24:06)
                if (cmd == 10 && quest == QuestId && Chained < 0)
                {
                    _awaitChain = true;
                    Go("awaitChain", ctx, Camp.AnswerTimeoutMs(ctx, ChainWaitMs));
                    return;
                }
                Done();
            }
            return;
        }
        if (cmd == 2)
        {
            var dialog = (int)e.C;
            if (_awaitChain && Chained < 0 && quest != QuestId)
            {
                Chained = quest;
                ctx.Log.Log(LogCategory.Quest, LogLevel.Note, $"talk: the NPC goes on with quest {Q(ctx, quest)} in the same talk - answering its pages");
            }
            uint answer = _answers is not null && _answers.TryGetValue(dialog, out var a) ? a : 1u;
            if (QuestId >= 0 && quest != QuestId && !_selected && ctx.Data.Dialog(dialog)?.Contains("[MENU]", StringComparison.OrdinalIgnoreCase) == true)
            {
                _selected = true;
                ctx.Actions.Send(IntentEncoder.QuestSelectStart((ushort)e.Handle2, (ushort)QuestId, Action.Value));
                Go("awaitPage", ctx, 4000);
                return;
            }
            // a hand-in with a choice of reward items: the client names its pick before acknowledging the page
            // (captured: QUEST_REWARD_SELECT_ITEM_INDEX {quest, index u32} then the ack; without it the server answers
            // REWARD_NEED_SELECT_ITEM and the quest stays open)
            if (ctx.World.Quests.IsActive(quest) && RewardChoice(ctx, quest) is var pick and >= 0)
            {
                Span<byte> rb = stackalloc byte[6];
                rb[0] = (byte)quest; rb[1] = (byte)(quest >> 8); rb[2] = (byte)pick; rb[3] = (byte)(pick >> 8); rb[4] = rb[5] = 0;
                ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpQuestRewardSelect, rb, Action.Value));
                ctx.Log.Log(LogCategory.Quest, LogLevel.Info, $"talk: quest {Q(ctx, quest)} reward choice: row {pick}");
            }
            // the talk ran the quest's in-progress script: what it asks for is not done (a hand-in planned on the last talk
            // objective). Quest 385 sends the player to register a weapon title with a license first; NextA rode to its
            // NPC four times for the same instructions page (Rou, 21:31 the fourth)
            if (quest == QuestId && ctx.World.Quests.IsActive(quest) && ctx.Data.Quest(quest) is { } qd && QuestScripts.InDoing(qd.Script, dialog))
            {
                ctx.World.Quests.TalkedUndone(quest, QuestLog.QuestItemsMet(qd, ctx.World.Bag));
                ctx.Log.Log(LogCategory.Quest, LogLevel.Note, $"talk: quest {Q(ctx, quest)} answered with its in-progress page {dialog}: what the talk asks for is not done - not ready until the quest changes");
            }
            ctx.Actions.Send(IntentEncoder.QuestScriptAck((ushort)quest, (byte)cmd, answer, Action.Value));
            ctx.World.Quests.LastScriptAnswerAt = ctx.Now;
            Pages++;
            if (ctx.Log.IsEnabled(LogCategory.Quest, LogLevel.Info))
                ctx.Log.Log(LogCategory.Quest, LogLevel.Info, $"talk: quest {Q(ctx, quest)} page {dialog} answered {answer}");
            Go("awaitPage", ctx, 3000);
        }
        else
        {
            ctx.Actions.Send(IntentEncoder.QuestScriptAck((ushort)quest, (byte)cmd, 1, Action.Value));
            ctx.World.Quests.LastScriptAnswerAt = ctx.Now;
            Go("awaitPage", ctx, 3000);
        }
    }

    private static string Q(AgentContext ctx, int q) => $"'{ctx.Data.Quest(q)?.Name ?? "?"}' ({q})";

    /// <summary>The reward to pick, as the quest's reward-row index (0-based within its QuestReward rows): the caller's
    /// RewardIndex when given, else the first choosable item our class can use (else the first choosable row); -1 when
    /// the quest has no choice. The index meaning is read from one capture (quest 8: rows 1-5 choosable, the client sent
    /// 5); which item a player would take is judgement (UseClass first).</summary>
    public int RewardChoice(AgentContext ctx, int quest)
    {
        if (ctx.Data.Quest(quest) is not { } q) return -1;
        int first = -1, usable = -1;
        for (var i = 0; i < q.Rewards.Count; i++)
        {
            if (q.Rewards[i].Selectable != 2) continue;
            if (first < 0) first = i;
            if (usable < 0 && q.Rewards[i].Type == 2 && ctx.Data.Item(q.Rewards[i].Value) is { } it
                && (ctx.Data as Fiesta.Bot.Services.ClientData)?.ClassAllowed(it.UseClass, ctx.World.Self.ClassId) != false) usable = i;
        }
        if (first < 0) return -1;
        return RewardIndex >= 0 ? RewardIndex : usable >= 0 ? usable : first;
    }
}

/// <summary>Quest script reading (client QuestData script text).</summary>
public static class QuestScripts
{
    /// <summary>Free bag slots the hand-in needs: its [SCRIPT_END] reads GET_PLAYER_EMPTY_INVENTORY into a variable and
    /// refuses (page 106, 'All your Inventory Bags are full') when it is below N (IF VARx &lt; N). 0 when the script asks
    /// nothing. L1Archer handed in quests 63, 53, 261 and 239 with its bag full, was told so each time, and gave them up for
    /// 10-810 min (08:12-08:19).</summary>
    public static int HandinFreeSlots(string? script)
    {
        if (string.IsNullOrWhiteSpace(script)) return 0;
        var section = ""; string? v = null; var need = 0;
        foreach (var raw in script.Split('\n'))
        {
            var l = raw.Trim();
            if (l.StartsWith('[')) { section = l.ToUpperInvariant(); continue; }
            if (section != "[SCRIPT_END]") continue;
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 2 && p[0].Equals("GET_PLAYER_EMPTY_INVENTORY", StringComparison.OrdinalIgnoreCase)) { v = p[1]; continue; }
            // IF VAR1 < 2 GOTO ...: the hand-in goes on with at least 2 free
            if (v is not null && p.Length >= 4 && p[0].Equals("IF", StringComparison.OrdinalIgnoreCase) && p[1].Equals(v, StringComparison.OrdinalIgnoreCase)
                && p[2] == "<" && int.TryParse(p[3], out var n)) need = Math.Max(need, n);
        }
        return need;
    }

    /// <summary>Does the SAY page <paramref name="dialog"/> belong to the script's [SCRIPT_DOING] section (the talk while
    /// the quest is still under way)?</summary>
    public static bool InDoing(string? script, int dialog)
    {
        if (string.IsNullOrWhiteSpace(script)) return false;
        var section = "";
        foreach (var raw in script.Split('\n'))
        {
            var l = raw.Trim();
            if (l.StartsWith('[')) { section = l.ToUpperInvariant(); continue; }
            if (section == "[SCRIPT_DOING]" && l.StartsWith("SAY ", StringComparison.OrdinalIgnoreCase))
            {
                var parts = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 1 && int.TryParse(parts[1], out var d) && d == dialog) return true;
            }
        }
        return false;
    }

    /// <summary>For each SAY page followed by an IF RESULT branch, the answer whose branch reaches ACCEPT or DONE.</summary>
    public static Dictionary<int, uint> MenuAnswers(string? script)
    {
        var map = new Dictionary<int, uint>();
        if (string.IsNullOrWhiteSpace(script)) return map;
        var lines = script.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var label = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Count; i++) if (lines[i].StartsWith(':')) label[lines[i][1..].Trim()] = i;
        static (bool If, uint Val, string Lbl) ParseIf(string l)
        {
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return p.Length >= 6 && p[0].Equals("IF", StringComparison.OrdinalIgnoreCase) && p[1].Equals("RESULT", StringComparison.OrdinalIgnoreCase)
                   && p[2] == "==" && uint.TryParse(p[3], out var v) && p[4].Equals("GOTO", StringComparison.OrdinalIgnoreCase)
                ? (true, v, p[5]) : (false, 0, "");
        }
        bool Reaches(string lbl, HashSet<string> seen)
        {
            if (!seen.Add(lbl) || !label.TryGetValue(lbl, out var start)) return false;
            for (var i = start + 1; i < lines.Count; i++)
            {
                var ln = lines[i];
                if (ln.StartsWith(':') || ln.Equals("END", StringComparison.OrdinalIgnoreCase)) return false;
                if (ln.Equals("ACCEPT", StringComparison.OrdinalIgnoreCase) || ln.Equals("DONE", StringComparison.OrdinalIgnoreCase)) return true;
                var f = ParseIf(ln);
                if (f.If && Reaches(f.Lbl, seen)) return true;
                if (ln.StartsWith("GOTO ", StringComparison.OrdinalIgnoreCase)) return Reaches(ln[5..].Trim(), seen);
            }
            return false;
        }
        // a branch that only comes back to the menu being answered does not reach anything: the menu's own label counts as
        // seen. Quest 430's hand-in menu (page 20206) loops its answers 1, 2, 4 and 5 back to it and finishes on 3; answer 1
        // 'reached' DONE through the menu itself, and NextA answered 1 to pages 20206 / 20207 dozens of times a second
        // for 30 s, four times over (Eld 19:50:44; quest 430 given up for 270 min)
        var lastSay = -1; string? curLabel = null, sayLabel = null;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith(':')) { curLabel = lines[i][1..].Trim(); continue; }
            if (lines[i].StartsWith('[')) { curLabel = null; continue; }   // a new script section
            var p = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 2 && p[0].Equals("SAY", StringComparison.OrdinalIgnoreCase) && int.TryParse(p[1], out var say)) { lastSay = say; sayLabel = curLabel; continue; }
            var f = ParseIf(lines[i]);
            if (!f.If || lastSay < 0) continue;
            for (var j = i; j < lines.Count; j++)
            {
                var g = ParseIf(lines[j]);
                if (!g.If) break;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (sayLabel is not null) seen.Add(sayLabel);
                if (Reaches(g.Lbl, seen)) { map[lastSay] = g.Val; break; }
            }
            lastSay = -1;
        }
        return map;
    }
}

/// <summary>Town portal hop, as the client does it: walk to the portal standing at a portal spot, click it, and when its
/// menu opens ask for the destination's portal index (MAP_TOWNPORTAL_REQ, then END_OF_TRADE); the answer (TOWNPORTAL_ACK)
/// and the map link follow. The portal is whatever NPC stands at the spot (none is named in the data).</summary>
public sealed class PortalHopProcedure(int portalIndex, double spotX, double spotY, string destMap) : ProcedureBase
{
    /// <summary>The destination's portal index.</summary>
    public int PortalIndex { get; } = portalIndex;
    /// <summary>Destination map.</summary>
    public string DestMap { get; } = destMap;
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.TownPortal;
    private ActionId _move = ActionId.None;
    private int _npc = -1, _mapAtStart = -1;
    /// <summary>The hop found no portal standing at the spot (the client data puts one there, the world does not).</summary>
    public bool Missing { get; private set; }

    // the portal NPC (the atlas's portal type) standing at the spot - never any other NPC: the game would take the
    // request from anywhere, a real client only asks a portal
    private int FindPortal(AgentContext ctx)
    {
        var e = ctx.World.Entities; var best = -1; var bd = WorldAtlas.PortalNear;
        var portalNpc = ctx.Atlas.PortalNpc;
        if (portalNpc < 0) return -1;
        for (var i = 0; i < e.Count; i++)
        {
            var s = e.LiveSlot(i);
            if (e.MobId(s) != portalNpc) continue;
            var (x, y) = e.Pos(s, ctx.Now);
            var d = MoveController.Dist(x, y, spotX, spotY);
            if (d < bd) { bd = d; best = e.HandleOf(s); }
        }
        return best;
    }

    private static string Describe(long code) => code switch
    {
        0x19C1 => "going",
        0x19C2 => "not in a state to travel",
        0x19C3 => "no such portal",
        0x19C4 => "below the destination's level",
        _ => $"0x{code:X4}",
    };

    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        switch (Step)
        {
            case "start":
            {
                _mapAtStart = ctx.World.Map.MapId;
                if (ctx.Atlas.PortalNpc < 0) { Fail("no NPC type is known to be the town portal"); return; }
                _npc = FindPortal(ctx);
                var (px, py) = ctx.World.Self.Pos;
                if (_npc < 0)
                {
                    // not in view yet: walk to the spot (paths only - every walk is a pathfinder walk)
                    _move = ctx.Move.Order(new MoveOrder(spotX, spotY, true, Camp.NpcWalkShort, ActionId.None), ctx, OwnerLayer(ctx));
                    Go("walkSpot", ctx, 120000);
                    return;
                }
                var s = ctx.World.Entities.SlotOf(_npc);
                var (nx, ny) = ctx.World.Entities.Pos(s, ctx.Now);
                var d = MoveController.Dist(px, py, nx, ny);
                if (d >= Camp.NpcReach)
                {
                    var k = Camp.NpcWalkShort / d;
                    _move = ctx.Move.Order(new MoveOrder(nx + (px - nx) * k, ny + (py - ny) * k, true, 10, ActionId.None), ctx, OwnerLayer(ctx));
                    Go("walk", ctx, 120000);
                }
                else Go("click", ctx, 0);
                return;
            }
            case "dismount":
                if (!ctx.World.Self.Mounted) { Go("click", ctx, 0); Advance(ctx); }
                else if (Expired(ctx)) Fail("could not get off the mount");
                return;
            case "walkSpot":
            case "walk":
            {
                var r = ctx.Actions.Get(_move);
                if (Step == "walkSpot" && FindPortal(ctx) >= 0 && r.Pending) { ctx.Move.Stop(ctx, resolveCancelled: true); Go("start", ctx, 0); return; }
                if (r.Id != 0 && !r.Pending)
                {
                    if (r.State != ActionState.Acked) { Interrupted = r.State == ActionState.Cancelled; Fail($"could not reach the portal: {r.State} {ErrorCodes.Describe(r.Code)}"); return; }
                    if (Step == "walkSpot" && FindPortal(ctx) < 0) { Missing = true; Fail($"no portal stands at ({spotX:0},{spotY:0}) on {ctx.World.Map.MapName}"); return; }
                    Go(Step == "walk" ? "click" : "start", ctx, 0);
                }
                else if (Expired(ctx)) Fail("walk to the portal timed out");
                return;
            }
            case "click":
            {
                if (Camp.FoldFirst(ctx, Action.Value)) return;
                if (ctx.World.Self.Dead) { if (Expired(ctx)) Fail("dead at the portal"); return; }
                if (ctx.World.Entities.SlotOf(_npc) < 0) { Go("start", ctx, 0); return; }
                if (GetOffToClick(ctx)) return;
                ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value)); ctx.World.Bag.StorageOpenAt = -1;
                Camp.Click(ctx, _npc, Action.Value);
                Go("awaitMenu", ctx, Camp.AnswerTimeoutMs(ctx, 6000));
                return;
            }
        }
        if (Expired(ctx))
        {
            if (Step == "awaitMenu")
                ctx.Log.Log(LogCategory.Nav, LogLevel.Crit, $"PORTAL CLICK UNANSWERED (our bug): npc {_npc} for portal {PortalIndex} ({DestMap}); us ({ctx.World.Self.Pos.X:0},{ctx.World.Self.Pos.Y:0}), game-held ({ctx.World.Self.ServerPos.X},{ctx.World.Self.ServerPos.Y})");
            Fail($"portal: nothing in step {Step}");
        }
    }

    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx)
    {
        switch (e.Kind)
        {
            case InboundKind.NpcMenu when Step == "awaitMenu":
                Span<byte> b = [(byte)PortalIndex];
                ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpTownPortal, b, Action.Value));
                ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value));
                ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"portal: menu of npc {e.A} open: asking for portal {PortalIndex} ({DestMap})");
                Go("awaitAck", ctx, 10000);
                break;
            case InboundKind.TownPortalAck:
                if (e.A == 0x19C1) { ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"portal: {DestMap} - going"); Go("awaitLink", ctx, 15000); }
                else Fail($"portal {PortalIndex} ({DestMap}) refused: {Describe(e.A)}");
                break;
            case InboundKind.MapLink when e.A != _mapAtStart:
                Done();
                break;
        }
    }
}

/// <summary>Gate hop: walk into gate range -> dismount -> click -> answer the menu -> the map link.</summary>
public sealed class GateHopProcedure(int gateHandle, string? destMap) : ProcedureBase
{
    /// <summary>Gate handle.</summary>
    public int GateHandle { get; } = gateHandle;
    /// <summary>Expected destination map.</summary>
    public string? DestMap { get; } = destMap;
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.GateHop;
    private ActionId _move = ActionId.None;
    private bool _clicked;
    private int _mapAtStart = -1;
    private int _walkIns;
    /// <summary>Walk-ins that may end out of the click range before the hop fails.</summary>
    public const int MaxWalkIns = 3;
    /// <summary>Distance at which the gate answers a click.</summary>
    public const double ClickRange = 150;
    /// <summary>At the gate: past the walk in (getting off the mount, clicking, answering its menu) - the map change is
    /// moments away.</summary>
    public bool AtGate => Status == ProcedureStatus.Running && Step is not ("start" or "walk");
    /// <summary>The action budget: the walk to the gate at run speed plus the click and link (callers pass it to Start).</summary>
    public static int TimeoutFor(AgentContext ctx, int gate)
    {
        var s = ctx.World.Entities.SlotOf(gate);
        if (s < 0) return 20000;
        var (x, y) = ctx.World.Entities.Pos(s, ctx.Now);
        return 20000 + (int)(MoveController.Dist(x, y, ctx.World.Self.Pos.X, ctx.World.Self.Pos.Y) / Math.Max(30, ctx.World.Self.RunSpeed) * 2000);
    }

    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        if (Step == "start")
        {
            _mapAtStart = ctx.World.Map.MapId;
            var s = ctx.World.Entities.SlotOf(GateHandle);
            if (s < 0) { Fail($"gate {GateHandle} not in view"); return; }
            var (gx, gy) = ctx.World.Entities.Pos(s, ctx.Now);
            var d = Dist(ctx.World.Self.Pos, (gx, gy));
            if (d >= Camp.NpcReach)
            {
                // the client's click walk: to NpcWalkShort short of the gate (or round it when a wall is in the way),
                // clicked when the walk ends
                var (wx, wy) = Camp.WalkInSpot(ctx, gx, gy);
                _move = ctx.Move.Order(new MoveOrder(wx, wy, true, 10, ActionId.None), ctx, OwnerLayer(ctx));
                Go("walk", ctx, 60000);
            }
            else Go("click", ctx, 0);
            return;
        }
        if (Step == "dismount")
        {
            if (!ctx.World.Self.Mounted) { Go("click", ctx, 0); Advance(ctx); }
            else if (Expired(ctx)) Fail("could not get off the mount");
            return;
        }
        if (Step == "walk")
        {
            var r = ctx.Actions.Get(_move);
            if (r.Id != 0 && !r.Pending)
            {
                if (r.State == ActionState.Acked) Go("click", ctx, 0);
                else { Interrupted = r.State == ActionState.Cancelled; Fail($"could not reach the gate: {r.State} {ErrorCodes.Describe(r.Code)}"); }
            }
            else if (Expired(ctx)) Fail("walk to gate timed out");
            return;
        }
        if (Step == "click" && !_clicked)
        {
            // preconditions a real player meets every time (a gate always answers them): not camped (fold and wait for
            // the ack), alive, and within reach from the position the GAME holds for us (its last move ack / sync)
            if (Camp.FoldFirst(ctx, Action.Value)) return;
            if (ctx.World.Self.Dead) { if (Expired(ctx)) Fail("dead at the gate"); return; }
            var gs = ctx.World.Entities.SlotOf(GateHandle);
            if (gs < 0) { Fail($"gate {GateHandle} not in view"); return; }
            var (gx, gy) = ctx.World.Entities.Pos(gs, ctx.Now);
            var sp = ctx.World.Self.ServerPos;
            if (Dist(((double)sp.X, (double)sp.Y), (gx, gy)) > ClickRange)
            {
                ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"gate: the game holds us at ({sp.X},{sp.Y}), {Dist(((double)sp.X, (double)sp.Y), (gx, gy)):0} from the gate: re-syncing to it and walking in again");
                // a walk-in that keeps ending out of reach is a failure to report, never a loop (it ran 10 min at 1.6 Hz)
                if (++_walkIns > MaxWalkIns) { Fail($"gate out of reach: {MaxWalkIns} walk-ins ended {Dist(((double)sp.X, (double)sp.Y), (gx, gy)):0} from it"); return; }
                ctx.World.Self.Pos = (sp.X, sp.Y);   // our belief was wrong: walk from where the game has us
                Go("start", ctx, 0);
                return;
            }
            if (GetOffToClick(ctx)) return;
            _clicked = true;
            // no other window open: end any trade / NPC talk first
            ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpEndOfTrade, default, Action.Value)); ctx.World.Bag.StorageOpenAt = -1;
            Camp.Click(ctx, GateHandle, Action.Value);
            _clickAt = ctx.Now;
            Go("awaitMenu", ctx, Camp.AnswerTimeoutMs(ctx, 6000));
            return;
        }
        if (Expired(ctx))
        {
            if (Step == "awaitMenu")
            {
                // an unanswered gate click is always OUR bug (a gate answers a real player every time): say everything
                // that decides it, loudly, so it is fixed - never avoided
                var self = ctx.World.Self; var gs = ctx.World.Entities.SlotOf(GateHandle);
                var (gx, gy) = gs >= 0 ? ctx.World.Entities.Pos(gs, ctx.Now) : (-1, -1);
                ctx.Log.Log(LogCategory.Nav, LogLevel.Crit,
                    $"GATE CLICK UNANSWERED (our bug): gate {GateHandle} at ({gx:0},{gy:0}); us believed ({self.Pos.X:0},{self.Pos.Y:0}), game-held ({self.ServerPos.X},{self.ServerPos.Y}); dead {self.Dead}, tent {self.TentPitched}, mounted {self.Mounted}, battle mode {self.BattleMode}; moving {ctx.Move.Moving}; storage open {ctx.World.Bag.StorageOpenAt >= 0}; clicked {(ctx.Now - _clickAt) / 1000.0:0.0} s ago - see the packet log around this time");
            }
            Fail($"gate: nothing in step {Step}");
        }
    }
    private long _clickAt;

    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind == InboundKind.ServerMenu && Step == "awaitMenu" && e.Options is { Length: > 0 } opts)
        {
            // the gate's menu: the first option is the move (yes); log the choice
            var pick = opts[0];
            ctx.Actions.Send(IntentEncoder.Reply(IntentEncoder.OpServerMenuAck, pick.Reply, Action.Value));
            ctx.Log.Log(LogCategory.Nav, LogLevel.Note, $"gate: '{e.Text}' answered {pick.Reply}={pick.Text}");
            Go("awaitLink", ctx, 15000);
        }
        else if (e.Kind == InboundKind.MapLink && e.A != _mapAtStart) Done();
    }

    private static double Dist((double X, double Y) a, (double X, double Y) b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}

/// <summary>Use the mount item and wait for the ride-off event.</summary>
public sealed class DismountProcedure : ProcedureBase
{
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.Dismount;
    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        if (!ctx.World.Self.Mounted) { Done(); return; }
        if (Step == "start")
        {
            var slot = Mounts.FindMount(ctx);
            if (slot < 0) { Fail("mounted but no mount item in the bag"); return; }
            ctx.Actions.Send(IntentEncoder.UseItem((byte)slot, 9, Action.Value));
            Go("awaitRideOff", ctx, 8000);
            return;
        }
        if (Expired(ctx)) Fail("no ride-off after using the mount");
    }
    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx) { if (e.Kind == InboundKind.Mount && e.A == 0) Done(); }
}

/// <summary>Mount helpers.</summary>
public static class Mounts
{
    /// <summary>The bag slot of a mount item (ItemInfo class of mounts, learned as the class that RIDE_ON follows; the
    /// first item whose ItemInfo class is the mount class), -1 none.</summary>
    public static int FindMount(AgentContext ctx)
    {
        for (var i = 0; i < ctx.World.Bag.Size; i++)
        {
            var (item, _) = ctx.World.Bag.At(i);
            if (item >= 0 && (ctx.Data as ClientData)?.IsMountItem(item) == true) return i;   // named by the client's mount tables
        }
        return -1;
    }
}

/// <summary>Revive: answer the death menu (revive at the respawn point) and wait for the revive packet.</summary>
public sealed class ReviveProcedure : ProcedureBase
{
    private bool _waitLogged;
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.Revive;
    /// <inheritdoc/>
    public override void Advance(AgentContext ctx)
    {
        if (Step == "start")
        {
            if (!ctx.World.Self.Dead) { Done(); return; }
            // a swing started on us before the death lands after an instant revive, wherever it put us: NextA revived 61
            // ms after dying, 6.9k u away under the revive's immortal state, and the second D_GoblinMage's swing (started
            // 0.7 s before the death, attack speed 1500) landed 43 ms later for all its HP - a second death and a second
            // exp loss (GblDn01 14:59:50.805-51.688). Wait for every started swing to have landed first.
            if (ctx.Now < ctx.World.Self.SwingDueAt)
            {
                if (!_waitLogged)
                {
                    _waitLogged = true;
                    ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"revive: waiting {ctx.World.Self.SwingDueAt - ctx.Now} ms for the swings started on us to land");
                }
                return;
            }
            ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpRevive, default, Action.Value));
            Go("awaitRevive", ctx, 25000);
            return;
        }
        if (Expired(ctx))
        {
            // no answer, and HP above 0: the game holds us alive already (the death menu's HP rule waits for a respawn
            // that this revive never sends)
            if (ctx.World.AliveAfterAll(ctx.Events, ctx.Now))
            {
                ctx.Log.Log(LogCategory.Combat, LogLevel.Note, $"revive: no answer to the request and HP {ctx.World.Self.Hp:0} - the game holds us alive: up again where we stand");
                Done();
                return;
            }
            Fail("no revive packet");
        }
    }
    /// <inheritdoc/>
    public override void Apply(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind is InboundKind.Revive or InboundKind.MapLink) Done();
    }
}

/// <summary>Tent: not wired yet (fails with a reason).</summary>
public sealed class TentProcedure : ProcedureBase
{
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.Tent;
    /// <inheritdoc/>
    public override void Advance(AgentContext ctx) => Fail("tent is not wired in this runtime yet");
    /// <inheritdoc/>
    public override void Apply(in InboundEvent evt, AgentContext ctx) { }
}

/// <summary>Open the storage keeper: click, answer the menu (the keeper's menu answer opens the storage, as the shop
/// answer opens a merchant's shop), wait for the storage window. A shop list instead fails: that NPC keeps no storage.</summary>
public sealed class StorageProcedure(int keeperHandle, int menuReply = 1) : OpenShopProcedure(keeperHandle, menuReply)
{
    /// <inheritdoc/>
    public override ProcedureKind Kind => ProcedureKind.Storage;
    /// <inheritdoc/>
    protected override void Opened(AgentContext ctx, bool storage)
    {
        if (storage) Done(); else Fail($"npc {NpcHandle} opened a shop, not a storage");
    }
}

/// <summary>Runs the bot's active procedures (at most one per resource).</summary>
public sealed class ProcedureRunner
{
    private readonly List<IProcedure> _active = new();
    private readonly List<(IProcedure P, long At)> _recent = new();

    /// <summary>Start a procedure bound to an action.</summary>
    public ActionId Start(IProcedure procedure, ActionKind kind, byte layer, AgentContext ctx, int timeoutMs = -1)
    {
        var res = ActionCatalog.Get(kind)?.Resource ?? Resource.None;
        // one procedure per resource: a lower layer's (a larger index) gives way to a higher one, as its plain actions do -
        // a flee's gate hop was refused 'busy' behind the quest layer's trip and NextA died running instead (CemDn01 04:04)
        foreach (var p in _active)
        {
            if (p.Status != ProcedureStatus.Running || res == Resource.None) continue;
            var held = ctx.Actions.Get(p.Action);
            if ((ActionCatalog.Get(held.Kind)?.Resource ?? Resource.None) != res) continue;
            if (held.Layer <= layer) return ctx.Actions.Refuse(kind, layer, LocalRefusal.Busy);
            ctx.Log.Text(LogCategory.Core, LogLevel.Info, $"procedure {p.Kind} (layer {held.Layer}) gives way to {kind} (layer {layer})");
            p.Cancel();
        }
        Settle(ctx);
        var id = ctx.Actions.Begin(kind, layer, 0, 0, timeoutMs);
        if (id.Value < 0) return id;
        procedure.Action = id;
        _active.Add(procedure);
        Run(procedure, ctx, null);
        Settle(ctx);
        return id;
    }

    /// <summary>One step of a procedure (an event fed to it when <paramref name="evt"/> is set); an exception it throws fails
    /// that procedure, logged with where it was thrown. Uncaught, it was thrown again on every tick before the brain ran -
    /// nothing could cancel the procedure and the bot stood frozen: a trip started with no map threw in its plan step on
    /// each of L1Archer's ticks for 10 min (Eld 06:01:08). Started from a brain call, it would end the host.</summary>
    private static void Run(IProcedure p, AgentContext ctx, InboundEvent? evt)
    {
        try
        {
            if (evt is { } e) p.Apply(e, ctx); else p.Advance(ctx);
        }
        catch (Exception x)
        {
            ctx.Log.Text(LogCategory.Core, LogLevel.Crit, $"procedure {p.Kind} failed: {Errors.Brief(x)}");
            p.Fault(x);
        }
    }

    /// <summary>Advance all active procedures.</summary>
    public void Advance(AgentContext ctx)
    {
        for (var i = 0; i < _active.Count; i++)
        {
            var p = _active[i];
            if (p.Status == ProcedureStatus.Running) Run(p, ctx, null);
        }
        Settle(ctx);
    }

    /// <summary>Feed an inbound event to active procedures.</summary>
    public void Apply(in InboundEvent evt, AgentContext ctx)
    {
        var changed = false;
        for (var i = 0; i < _active.Count; i++)
            if (_active[i].Status == ProcedureStatus.Running)
            {
                Run(_active[i], ctx, evt);
                changed |= _active[i].Status != ProcedureStatus.Running;
            }
        // settle at once: the event that finishes a procedure (a map link) may be followed in the same tick by the
        // link going down for the handoff, which must not fail an action that already succeeded
        if (changed) Settle(ctx);
    }

    private void Settle(AgentContext ctx)
    {
        for (var i = _active.Count - 1; i >= 0; i--)
        {
            var p = _active[i];
            if (p.Status == ProcedureStatus.Running)
            {
                // the action was cancelled or timed out from outside
                var r = ctx.Actions.Get(p.Action);
                if (r.Id != 0 && !r.Pending) p.Cancel(); else continue;
            }
            var ok = p.Status == ProcedureStatus.Succeeded;
            ctx.Actions.Resolve(p.Action, ok ? ActionState.Acked : p.Status == ProcedureStatus.Cancelled ? ActionState.Cancelled : ActionState.Failed, ok ? (ushort)0 : p.FailCode);
            ctx.Events.Raise(EventKind.ProcedureDone, (long)p.Kind, ok ? 1 : 0);
            if (!ok) ctx.Log.Text(LogCategory.Core, LogLevel.Note, $"procedure {p.Kind} {p.Status}: {p.FailReason}");
            _active.RemoveAt(i);
            _recent.Add((p, ctx.Now));
            if (_recent.Count > 20) _recent.RemoveAt(0);
        }
    }

    /// <summary>Active procedures (for the debugger).</summary>
    public IReadOnlyList<IProcedure> Active => _active;
    /// <summary>Recently finished.</summary>
    public IReadOnlyList<(IProcedure P, long At)> Recent => _recent;
}

/// <summary>A click on an NPC or a gate from inside a pitched tent is ignored by the server without any answer (NextM
/// camped at 02:24:35 and clicked three gates over five minutes: no menu, no error, no log). Every click folds the tent
/// first and waits for the fold ack.</summary>
public static class Camp
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentContext, System.Runtime.CompilerServices.StrongBox<long>> _sentAt = new();

    // ---- click statistics, host-wide (ctx.Knowledge.Clicks: the server's behaviour, not one character's): every answered
    // click is a sample of the round trip (click -> menu / page / shop) and of the distance the game answers from
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentContext, System.Runtime.CompilerServices.StrongBox<(long At, double Dist)>> _pending = new();
    private static ClickStats? Stats(AgentContext ctx) => (ctx.Knowledge as KnowledgeStore)?.Clicks;

    // ---- the game client's click rule (GameFrameWork::UpdateMainCharOnRevActPickChar for a clicked NPC): clicked from
    // within NpcReach (the 3D distance) it sends NPCCLICK then STOP where we stand at once; from farther it walks to the
    // point NpcWalkShort short of the NPC (MainCharMoveToChar) and talks there. Measured in the 2026 client (bridge
    // packet log, Angelique on TevaL): a click from 400 walked past 150 to 99 and stopped; a click from 99.7 sent
    // NPCCLICK + STOP at once and the menu opened.
    /// <summary>The client's NPC click reach: a click is sent once nearer than this.</summary>
    public const double NpcReach = 150;
    /// <summary>The client's walk toward a clicked NPC ends this far short of it (on our side).</summary>
    public const double NpcWalkShort = 99;
    /// <summary>Path searches one walk-in spot may spend.</summary>
    public const int WalkInSearches = 8;

    /// <summary>Where to walk before clicking an NPC / gate at (nx,ny): the client's point (NpcWalkShort short of it on
    /// our side) when we can walk there; otherwise the free spot round it (NpcWalkShort, then 60) in our part of the
    /// nav mesh with the shortest complete path. The client's point alone failed when a wall stands between: it was
    /// inside the wall, the path snapped it to a tile on our side 159-171 u from the gate, and NextA walked 50 u to and
    /// fro below the RouTemDn01 -> RouTemDn02 gate for 10 min (19:41) - the reachable side was round the wall.</summary>
    public static (double X, double Y) WalkInSpot(AgentContext ctx, double nx, double ny)
    {
        var (px, py) = ctx.World.Self.Pos;
        var d = Math.Max(1, MoveController.Dist(px, py, nx, ny));
        double cx = nx + (px - nx) * NpcWalkShort / d, cy = ny + (py - ny) * NpcWalkShort / d;
        var mesh = ctx.Nav.Mesh(ctx.World.Map.MapName);
        if (mesh is null) return (cx, cy);
        var (ptx, pty) = BlockLayer.ToTile(px, py);
        var ours = mesh.RegionAt(ptx, pty);
        if (ours < 0) return (cx, cy);
        var comp = mesh.Component[ours];
        bool Ours(double x, double y) { var (tx, ty) = BlockLayer.ToTile(x, y); var r = mesh.RegionAt(tx, ty); return r >= 0 && mesh.Component[r] == comp; }
        if (Ours(cx, cy)) return (cx, cy);
        double bx = cx, by = cy, best = double.MaxValue; var searches = 0;
        foreach (var rad in new[] { NpcWalkShort, 60.0 })
            for (var k = 0; k < 16 && searches < WalkInSearches; k++)
            {
                var a = k * Math.PI / 8;
                double x = nx + Math.Cos(a) * rad, y = ny + Math.Sin(a) * rad;
                if (!Ours(x, y)) continue;
                searches++;
                var path = PathSearch.Find(mesh, px, py, x, y);
                if (path.Status == PathStatus.Ready && !path.Partial && path.Length < best) { best = path.Length; bx = x; by = y; }
            }
        return (bx, by);
    }

    /// <summary>Before a click, as the client: within <see cref="NpcReach"/> (and no walk started) true at once; farther,
    /// walk to <see cref="NpcWalkShort"/> short of the NPC and true when the walk ends (the move kept in
    /// <paramref name="move"/>); <paramref name="fail"/> set when the walk failed. A walk that ends short of the reach
    /// (no nearer walkable point) clicks from there - the game decides.</summary>
    public static bool Approach(AgentContext ctx, int npcHandle, ref ActionId move, out string? fail, byte layer = 0)
    {
        fail = null;
        var s = ctx.World.Entities.SlotOf(npcHandle);
        if (s < 0) { fail = $"npc {npcHandle} not in view"; return false; }
        var (nx, ny) = ctx.World.Entities.Pos(s, ctx.Now);
        var (px, py) = ctx.World.Self.Pos;
        var d = MoveController.Dist(px, py, nx, ny);
        if (move.Value > 0)
        {
            var r = ctx.Actions.Get(move);
            if (r.Id != 0 && r.Pending) return false;
            if (r.Id != 0 && r.State != ActionState.Acked) { fail = $"could not walk to npc {npcHandle}: {r.State} {ErrorCodes.Describe(r.Code)}"; return false; }
            return !ctx.Move.Moving;   // the walk ended (99 short, or as near as it goes): click
        }
        if (d < NpcReach)
        {
            if (ctx.Move.Moving) ctx.Move.Stop(ctx);
            return true;
        }
        var (wx, wy) = WalkInSpot(ctx, nx, ny);
        move = ctx.Move.Order(new MoveOrder(wx, wy, true, 10, ActionId.None), ctx, layer);
        if (move.Value <= 0) { fail = $"walk to npc {npcHandle} refused"; return false; }
        if (ctx.Log.IsEnabled(LogCategory.Nav, LogLevel.Info))
            ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"npc {npcHandle}: {d:0} away (over the client reach {NpcReach:0}), walking to {NpcWalkShort:0} short of it before the click");
        return false;
    }

    /// <summary>Send an NPC / gate click as the client does (NPCCLICK, then STOP where we stand) and remember it (when,
    /// from how far) for the statistics; the distance is logged against the client's reach.</summary>
    public static void Click(AgentContext ctx, int npcHandle, int actionId)
    {
        var (px, py) = ctx.World.Self.Pos;
        ctx.Actions.Send(IntentEncoder.NpcClick((ushort)npcHandle, actionId));
        ctx.Actions.Send(IntentEncoder.Stop((uint)px, (uint)py, actionId));
        var s = ctx.World.Entities.SlotOf(npcHandle);
        double d = -1, believed = -1;
        if (s >= 0)
        {
            var (nx, ny) = ctx.World.Entities.Pos(s, ctx.Now);
            d = MoveController.Dist(ctx.World.Self.ServerPos.X, ctx.World.Self.ServerPos.Y, nx, ny);
            believed = MoveController.Dist(px, py, nx, ny);
        }
        _pending.GetOrCreateValue(ctx).Value = (ctx.Now, d);
        ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"npc click {npcHandle}: {believed:0} away ({d:0} from the game-held position), client reach {NpcReach:0}");
    }

    /// <summary>Feed an inbound event: the NPC's answer to our last click closes its sample.</summary>
    public static void Observe(in InboundEvent e, AgentContext ctx)
    {
        if (e.Kind is not (InboundKind.NpcMenu or InboundKind.ServerMenu or InboundKind.QuestDialog or InboundKind.ShopList or InboundKind.StorageList)) return;
        if (!_pending.TryGetValue(ctx, out var p) || p.Value.At <= 0) return;
        var (at, d) = p.Value; p.Value = (0, -1);
        Stats(ctx)?.Answered(ctx.Now - at, d);
        ctx.Log.Log(LogCategory.Nav, LogLevel.Info, $"npc answered in {ctx.Now - at} ms, clicked from {d:0} (game-held)");
    }

    /// <summary>The samples a statistic needs before it replaces its prior (bot behaviour: below this a percentile is noise).</summary>
    public const int MinSamples = 8;

    /// <summary>How long to wait for an NPC's answer: the 95th percentile of our measured click round trips, x4 (the answer
    /// shares the server's tick with everything else; four times a high percentile waits out a busy tick without waiting
    /// long on a click that was lost). Before <see cref="MinSamples"/> answers: the caller's prior (its step budget).</summary>
    public static int AnswerTimeoutMs(AgentContext ctx, int prior)
    {
        if (Stats(ctx) is not { } st) return prior;
        var a = st.Snapshot().Rtt; var n = a.Length;
        if (n < MinSamples) return prior;
        return (int)Math.Max(a[(int)(0.95 * (n - 1))] * 4, a[n - 1] * 2);   // never under twice the slowest answer seen
    }

    /// <summary>The farthest the game has answered one of our clicks from (game-held position to the NPC), -1 none yet: a
    /// lower bound of the game's reach, for the record (never a reason to refuse a click).</summary>
    public static double AnsweredReach(AgentContext ctx)
    {
        return Stats(ctx)?.Snapshot().Reach ?? -1;
    }

    /// <summary>Why an NPC click cannot be sent now (dead, the NPC not in view), null when it can. The distance is not a
    /// reason: the farthest answered click is only a lower bound of the game's reach (every earlier click was made close
    /// up), and refusing clicks beyond it stopped NextA at 154-209 from its shops for 25 minutes (11:22-11:47). A player
    /// clicks and walks closer only when nothing happens - the unanswered-click path does that.</summary>
    public static string? NotClickable(AgentContext ctx, int npcHandle)
    {
        if (ctx.World.Self.Dead) return "dead: no click";
        if (ctx.World.Entities.SlotOf(npcHandle) < 0) return $"npc {npcHandle} not in view";
        return null;
    }

    /// <summary>True while the tent is still pitched (a fold was sent, at most once every 2 s): the caller waits.</summary>
    public static bool FoldFirst(AgentContext ctx, int actionId)
    {
        if (!ctx.World.Self.TentPitched) return false;
        var at = _sentAt.GetOrCreateValue(ctx);
        if (ctx.Now - at.Value >= 2000)
        {
            at.Value = ctx.Now;
            ctx.Actions.Send(IntentEncoder.Raw(IntentEncoder.OpFoldTent, default, actionId));
            ctx.Log.Log(LogCategory.Core, LogLevel.Info, $"tent: folding before an npc click (a camped click gets no answer)");
        }
        return true;
    }
}
