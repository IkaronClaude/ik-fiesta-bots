using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Fiesta.Bot.Agent;
using Fiesta.Bot.Services;

namespace Fiesta.Bot.Fleet;

/// <summary>Appends money ledger lines (JSONL, one per change) to botdata/ledger/&lt;bot&gt;.jsonl on one background thread:
/// the tick thread only formats a line per change and hands it over.</summary>
public static class LedgerWriter
{
    private static readonly BlockingCollection<(string Path, string Line)> Queue = new(new ConcurrentQueue<(string, string)>());
    private static readonly Thread Worker = StartWorker();

    private static Thread StartWorker()
    {
        var t = new Thread(() =>
        {
            foreach (var (path, line) in Queue.GetConsumingEnumerable())
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    File.AppendAllText(path, line + "\n");
                }
                catch (IOException) { }   // a locked file loses one line; the next one retries
                catch (UnauthorizedAccessException) { }
            }
        }) { IsBackground = true, Name = "ledger-writer" };
        t.Start();
        return t;
    }

    /// <summary>The ledger file of a bot.</summary>
    public static string PathOf(string dataDir, string botId) => System.IO.Path.Combine(dataDir, "ledger", botId + ".jsonl");

    /// <summary>One entry as a JSON line (names from the client data, so the file reads on its own).</summary>
    public static string Line(in MoneyEntry e, IClientData data)
    {
        var inv = CultureInfo.InvariantCulture;
        string? name = e.Cause switch
        {
            MoneyCause.Buy or MoneyCause.Sell or MoneyCause.Loot when e.Id >= 0 => data.Item(e.Id)?.Name,
            MoneyCause.Quest => data.Quest(e.Id)?.Name,
            _ => null,
        };
        var sb = new StringBuilder(160);
        sb.Append("{\"t\":\"").Append(DateTimeOffset.FromUnixTimeMilliseconds(e.UnixMs).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", inv))
          .Append("\",\"d\":").Append(e.Delta.ToString(inv))
          .Append(",\"bal\":").Append(e.Balance.ToString(inv))
          .Append(",\"lv\":").Append(e.Level.ToString(inv))
          .Append(",\"map\":\"").Append(Esc(data.Map(e.MapId)?.MapName ?? e.MapId.ToString(inv)))
          .Append("\",\"cause\":\"").Append(e.Cause.ToString().ToLowerInvariant())
          .Append("\",\"id\":").Append(e.Id.ToString(inv))
          .Append(",\"n\":").Append(e.Count.ToString(inv));
        if (name is not null) sb.Append(",\"name\":\"").Append(Esc(name)).Append('"');
        return sb.Append('}').ToString();
    }

    /// <summary>Queue a line for the bot's file.</summary>
    public static void Append(string path, string line) => Queue.Add((path, line));

    private static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
