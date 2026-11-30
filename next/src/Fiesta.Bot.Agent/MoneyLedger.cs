using System.Collections.Concurrent;

namespace Fiesta.Bot.Agent;

/// <summary>Why the money changed.</summary>
public enum MoneyCause : byte
{
    /// <summary>Not matched to any event within the window.</summary>
    Other,
    /// <summary>HP soul stones bought (count in Amount2).</summary>
    StoneHp,
    /// <summary>SP soul stones bought.</summary>
    StoneSp,
    /// <summary>An item bought from a shop (item id, lot).</summary>
    Buy,
    /// <summary>An item sold to a shop (item id, lot).</summary>
    Sell,
    /// <summary>A quest's reward (quest id).</summary>
    Quest,
    /// <summary>Cen picked up from the ground.</summary>
    Loot,
    /// <summary>Money given or received in a trade.</summary>
    Trade,
}

/// <summary>One money change: when, how much, the balance after, our level and map, and its cause.</summary>
public readonly record struct MoneyEntry(long UnixMs, long Delta, long Balance, int Level, int MapId, MoneyCause Cause, int Id, int Count);

/// <summary>Every money change with its cause, from level 1 (operator: "exact cen mapping of what was spent on what when, a
/// full buy history"). The game sends the new balance alone; the cause is the event that lands within
/// <see cref="WindowMs"/> of it on either side (a stone reserve change, a bag cell gaining or losing an item, a quest done,
/// a trade, a pick-up). A change waits up to the window for a later cause before it is written as Other. Finished entries
/// go to <see cref="Out"/>, which the supervisor drains to disk off the tick thread.</summary>
public sealed class MoneyLedger
{
    /// <summary>How far apart a money change and its cause event may land (bot behaviour: both arrive in the same answer
    /// burst, a few ms apart on the wire; the window only has to beat the next unrelated change).</summary>
    public const int WindowMs = 1500;

    private readonly struct Hint
    {
        public Hint(long at, MoneyCause cause, int id, int count, int sign) { At = at; Cause = cause; Id = id; Count = count; Sign = sign; }
        public long At { get; }
        public MoneyCause Cause { get; }
        public int Id { get; }
        public int Count { get; }
        public int Sign { get; }
    }
    private struct Pending { public long At, UnixMs, Delta, Balance; public int Level, MapId; }

    private readonly Hint[] _hints = new Hint[16]; private int _hintN;
    private readonly Pending[] _pending = new Pending[16]; private int _pendN;

    /// <summary>Finished entries, oldest first (drained by the supervisor).</summary>
    public ConcurrentQueue<MoneyEntry> Out { get; } = new();
    /// <summary>Raised on the tick thread for each finished entry (the economy counts donated cen from it).</summary>
    public Action<MoneyEntry>? Emitted { get; set; }

    /// <summary>A cause event. Sign: -1 a spend (stones, a buy), +1 an income (a sale, a reward, loot), 0 either (a trade).</summary>
    public void Cause(long now, MoneyCause cause, int id, int count, int sign)
    {
        // a change already waiting for its cause takes this one
        for (var i = 0; i < _pendN; i++)
        {
            ref var p = ref _pending[i];
            if (now - p.At <= WindowMs && SignFits(sign, p.Delta))
            {
                Emit(p, cause, id, count);
                _pending[i] = _pending[--_pendN];
                return;
            }
        }
        if (_hintN == _hints.Length) { Array.Copy(_hints, 1, _hints, 0, _hints.Length - 1); _hintN--; }
        _hints[_hintN++] = new Hint(now, cause, id, count, sign);
    }

    /// <summary>The balance changed by <paramref name="delta"/>.</summary>
    public void Changed(long now, long unixMs, long delta, long balance, int level, int mapId)
    {
        if (delta == 0) return;
        // the newest unused cause that fits, within the window; a quest's reward or a trade first - a hand-in also takes
        // the quest's items from the bag (sell-shaped), a trade moves items too
        var pick = -1;
        for (var i = _hintN - 1; i >= 0; i--)
        {
            var h = _hints[i];
            if (now - h.At > WindowMs || !SignFits(h.Sign, delta)) continue;
            if (h.Cause is MoneyCause.Quest or MoneyCause.Trade) { pick = i; break; }
            if (pick < 0) pick = i;
        }
        if (pick >= 0)
        {
            var h = _hints[pick];
            Emit(new Pending { At = now, UnixMs = unixMs, Delta = delta, Balance = balance, Level = level, MapId = mapId }, h.Cause, h.Id, h.Count);
            Array.Copy(_hints, pick + 1, _hints, pick, _hintN - pick - 1); _hintN--;
            return;
        }
        if (_pendN == _pending.Length) { Emit(_pending[0], MoneyCause.Other, -1, 0); Array.Copy(_pending, 1, _pending, 0, _pending.Length - 1); _pendN--; }
        _pending[_pendN++] = new Pending { At = now, UnixMs = unixMs, Delta = delta, Balance = balance, Level = level, MapId = mapId };
    }

    /// <summary>Per tick: changes whose window ran out without a cause are written as Other; stale causes dropped.</summary>
    public void Advance(long now)
    {
        for (var i = _pendN - 1; i >= 0; i--)
            if (now - _pending[i].At > WindowMs) { Emit(_pending[i], MoneyCause.Other, -1, 0); _pending[i] = _pending[--_pendN]; }
        var k = 0;
        for (var i = 0; i < _hintN; i++) if (now - _hints[i].At <= WindowMs) _hints[k++] = _hints[i];
        _hintN = k;
    }

    private static bool SignFits(int sign, long delta) => sign == 0 || (sign < 0 ? delta < 0 : delta > 0);

    private void Emit(in Pending p, MoneyCause cause, int id, int count)
    {
        var e = new MoneyEntry(p.UnixMs, p.Delta, p.Balance, p.Level, p.MapId, cause, id, count);
        Out.Enqueue(e);
        Emitted?.Invoke(e);
    }
}
