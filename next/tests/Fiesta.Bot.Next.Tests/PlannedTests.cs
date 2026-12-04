using System.Buffers.Binary;
using System.Diagnostics;
using Fiesta.Bot.Agent;
using Fiesta.Bot.Api;
using Fiesta.Bot.Brain;
using Fiesta.Bot.Fleet;
using Fiesta.Bot.Net;
using Fiesta.Bot.Protocol;
using Fiesta.Bot.Services;
using Fiesta.Bot.Services.Logging;
using Xunit;

namespace Fiesta.Bot.Next.Tests;

/// <summary>A small in-memory world for agent / brain tests.</summary>
public sealed class TestBot : IDisposable
{
    public readonly ManualClock Clock = new() { NowMs = 10_000 };
    public readonly InboundRing In = new();
    public readonly OutboundRing Out = new() { LinkUp = true };
    public readonly BotAgent Agent;
    public readonly AgentContext Ctx;
    public readonly JobScheduler Jobs = new(1);
    public readonly List<ushort> Sent = new();
    public BrainInstance? Brain;

    public TestBot(IClientData? data = null, WorldAtlas? atlas = null)
    {
        data ??= new TestData();
        var log = new BotLogger("t", new LogRing(1024), null, Clock);
        Ctx = new AgentContext
        {
            BotId = "t", Data = data, Nav = OpenNav(Jobs), Jobs = Jobs, Atlas = atlas ?? WorldAtlas.CreateEmpty(), Knowledge = new KnowledgeStore(), Log = log,
            Inbound = In, Actions = new ActionSystem(Out), World = new WorldState { Data = data },
        };
        Agent = new BotAgent(Ctx, In, Out, new ControlQueue(), null, Clock);
        Ev(InboundKind.LinkChanged, a: (long)LinkState.Ready);
        Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: TestData.MapRow.MapName);   // on the test map (its walkability is open)
        Ev(InboundKind.SelfHp, a: 100);
        Ev(InboundKind.SelfSp, a: 50);
        Ev(InboundKind.MapLoginAck, h: 1000, x: 5000, y: 5000, a: 100, b: 50);
        Ev(InboundKind.SkillLearned, a: 0);
    }

    // every walk is a pathfinder walk: the test maps get a real, fully open walkability layer (20000 x 20000 units)
    private static readonly BlockLayer OpenLayer = BlockLayer.FromBits("open", 3200, 3200, (_, _) => false);
    private static readonly NavMesh OpenMesh = NavMesh.Build(OpenLayer);
    private static NavService OpenNav(JobScheduler jobs)
    {
        var nav = new NavService(Path.GetTempPath(), jobs);
        nav.Use(TestData.MapRow.MapName, OpenLayer, OpenMesh);
        nav.Use(TestData.DnRow.MapName, OpenLayer, OpenMesh);
        return nav;
    }

    public void Ev(InboundKind k, int h = -1, int h2 = -1, long a = 0, long b = 0, long c = 0, uint x = 0, uint y = 0, string? text = null)
    {
        var e = InboundEvent.Of(k, 0, Clock.NowMs); e.Handle = h; e.Handle2 = h2; e.A = a; e.B = b; e.C = c; e.X = x; e.Y = y; e.Text = text;
        In.TryWrite(e);
    }

    public void Tick(int n = 1, int ms = 50)
    {
        for (var i = 0; i < n; i++)
        {
            Clock.NowMs += ms;
            Agent.Tick();
            while (Out.TryDequeue(out var op, out _)) Sent.Add(op);
        }
    }

    /// <summary>Tick until the condition holds (at most <paramref name="max"/> ticks): a walk's path comes from the job pool,
    /// which runs in real time while the test clock is manual.</summary>
    public void TickUntil(Func<bool> condition, int max = 500)
    {
        for (var i = 0; i < max && !condition(); i++) { Thread.Sleep(1); Tick(); }
    }

    public BrainInstance Load(string yaml, Dictionary<string, string>? modules = null)
    {
        var c = BrainCompiler.Compile(BrainLoader.Parse(yaml), modules ?? new());
        Assert.True(c.Ok, string.Join("; ", c.Lint.Where(l => l.Severity == LintSeverity.Error).Select(l => $"{l.Code} {l.Message} {l.Layer}/{l.State}")));
        Brain = new BrainInstance(c, Ctx);
        Assert.Empty(Brain.LoadErrors);
        Agent.Brain = Brain;
        return Brain;
    }

    public void Dispose() { Brain?.Dispose(); Jobs.Dispose(); }
}

/// <summary>Client data stand-in: one mob (body 50), one damage skill (range 100, 1 s cooldown, 5 SP).</summary>
public sealed class QuestDoneAtTests
{
    /// <summary>A completion is timed, so a repeatable done and taken again in one talk still reads as done by that talk
    /// (L1Joker's Bone Imp Bags 3 was given up as a failed hand-in, Eld 07:13).</summary>
    [Fact]
    public void A_repeatable_done_and_taken_again_reads_as_just_done()
    {
        using var t = new TestBot();
        t.Tick(2);
        var quests = new Fiesta.Bot.Api.QuestsModule(t.Ctx);
        Assert.Equal(-1, quests.DoneMs(347));
        t.Ev(InboundKind.QuestDialog, a: 347, b: 6);    // ACCEPT
        t.Tick();
        t.Clock.NowMs += 1000;
        t.Ev(InboundKind.QuestDialog, a: 347, b: 10);   // DONE
        t.Ev(InboundKind.QuestDialog, a: 347, b: 6);    // ... and ACCEPTED again in the same talk
        t.Tick();
        t.Clock.NowMs += 500;
        t.Tick();
        Assert.True(quests.IsActive(347));
        var ms = quests.DoneMs(347);
        Assert.True(ms >= 0 && ms <= 600, $"done {ms} ms ago");
    }
}

public sealed class TeamFightsTests
{
    /// <summary>The team's fights with a mob type count where the teammate's level lies near ours, never our own twice:
    /// one death in 23 fights priced a type L1Sentinel3's teammates had killed 306 times without a death as a loss.</summary>
    [Fact]
    public void Teammates_fights_near_our_level_are_pooled()
    {
        var b = new Fiesta.Bot.Services.TeamBoard();
        b.Fought("NextA", 331, 63, 273, 0);
        b.Fought("L1Archer", 331, 62, 33, 0);
        b.Fought("L1Mage", 331, 41, 5, 2);          // far below our level: not counted
        b.Fought("L1Sentinel3", 331, 62, 2, 1);     // our own: not counted
        Assert.Equal((306, 0.0), b.TeamFights("L1Sentinel3", 331, 63, 3));
        Assert.Equal((0, 0.0), b.TeamFights("L1Sentinel3", 52, 63, 3));
        b.Fought("NextA", 331, 63, 274, 1);         // a refresh replaces the record
        Assert.Equal((307, 1.0), b.TeamFights("L1Sentinel3", 331, 63, 3));
        // ... and a teammate's deaths fade with the time since its last death to the type (two half-lives: a quarter)
        b.Fought("NextA", 331, 63, 274, 4, 1_000);
        Assert.Equal(307 + 0, b.TeamFights("L1Sentinel3", 331, 63, 3, 1_000 + 2 * 7_200_000L, 7_200_000).Kills);
        Assert.Equal(1.0, b.TeamFights("L1Sentinel3", 331, 63, 3, 1_000 + 2 * 7_200_000L, 7_200_000).Deaths, 6);
        // ... and the types the team has kills on at about our level, the most killed first (ours and far-off levels left out)
        Span<int> types = stackalloc int[8];
        var n = b.TeamTypes("L1Sentinel3", 63, 3, types);
        Assert.Equal(new[] { 331 }, types[..n].ToArray());
        b.Fought("L1Archer", 77, 65, 400, 0);
        n = b.TeamTypes("L1Sentinel3", 63, 3, types);
        Assert.Equal(new[] { 77, 331 }, types[..n].ToArray());
        // ... the best paying first, before the most killed (Lips at ~150 exp/s of fighting over a 40 exp/s type farmed far longer)
        b.Fought("L1Archer", 77, 65, 50, 0, 0, 150);
        b.Fought("NextA", 331, 63, 2000, 0, 0, 40);
        n = b.TeamTypes("L1Sentinel3", 63, 3, types);
        Assert.Equal(new[] { 77, 331 }, types[..n].ToArray());
    }
}

public sealed class TestData : IClientData
{
    public static readonly MobInfoRow M = new(1, "TestMob", "Test Mob", 10, 500, 30, 100, false, 1000, 1, 0, 1, false);
    public static readonly ActiveSkillRow S = new(0, "TestHit01", "Test Hit", 1, 100, 0, 1, 0, 1000, 0, 0, 5, 0, false, 0, 2, 0, 0, 0, 10, 20, 0, 0, "TestHit", "-", "-", "-", "-");
    public MobInfoRow? Mob(int id) => id == 1 ? M : null;
    public ActiveSkillRow? Skill(int id) => id == 0 ? S : null;
    public ActiveSkillRow? SkillByInx(string inxName) => inxName == S.InxName ? S : null;
    public Dictionary<string, double> StatBonus { get; } = new();
    public double ItemStatBonus(string inxName) => StatBonus.GetValueOrDefault(inxName);
    public Dictionary<int, (int, int)> Coins { get; } = new();
    public (int Coin, int Lot) CoinPrice(int itemId) => Coins.TryGetValue(itemId, out var c) ? c : (-1, 0);
    public readonly Dictionary<int, ItemInfoRow> Items = new();
    public ItemInfoRow? Item(int id) => Items.GetValueOrDefault(id);
    public readonly List<(string Inx, int Effect, int Value)> Charged = new();
    public IEnumerable<(string Inx, int Effect, int Value)> ChargedEffects() => Charged;
    public static readonly MapInfoRow MapRow = new(7, "TestMap", "Test Map", false, 5000, 5000);
    public static readonly MapInfoRow DnRow = new(8, "TestDn", "Test Dungeon", true, 1000, 1000);
    public MapInfoRow? Map(int id) => id == 7 ? MapRow : id == 8 ? DnRow : null;
    public MapInfoRow? Map(string mapName) => mapName == "TestMap" ? MapRow : mapName == "TestDn" ? DnRow : null;
    public static readonly QuestDef Q8 = new(8, "Master Zach", 2, 10, false, 88,
        [new QuestObjectiveDef(QuestObjectiveKind.Talk, 88, -1, 1), new QuestObjectiveDef(QuestObjectiveKind.Kill, 1, -1, 5)], 30, 0, 0, 0, "")
    { Rewards = [(1, 2, 2505), (2, 2, 12943), (2, 2, 12947), (1, 0, 30)] };
    public QuestDef? Quest(int id) => id == 8 ? Q8 : null;
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}

/// <summary>Transport: framing and the stream cipher.</summary>
public class TransportTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(300)]
    public void Frame_round_trips(int len)
    {
        var payload = Enumerable.Range(0, len).Select(i => (byte)i).ToArray();
        var buf = new byte[FrameCodec.Size(len)];
        var n = FrameCodec.Write(buf, 0x2019, payload);
        Assert.Equal(buf.Length, n);
        Assert.Equal(n, FrameCodec.TryRead(buf, out var op, out var p));
        Assert.Equal(0x2019, op);
        Assert.True(p.SequenceEqual(payload));
        Assert.Equal(0, FrameCodec.TryRead(buf.AsSpan(0, n - 1), out _, out _));
    }

    [Fact]
    public void Cipher_is_its_own_inverse_from_the_same_seed()
    {
        var table = Enumerable.Range(0, 499).Select(i => (byte)(i * 7)).ToArray();
        var data = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        var copy = (byte[])data.Clone();
        new XorStreamCipher(table, 300).Apply(copy);
        Assert.False(copy.SequenceEqual(data));
        new XorStreamCipher(table, 300).Apply(copy);
        Assert.True(copy.SequenceEqual(data));
    }
}

/// <summary>Wire profiles: what differs between the 2016 and 2026 packet sets.</summary>
public class WireTests
{
    private sealed class Sink : IEventSink { public readonly List<InboundEvent> E = new(); public bool TryWrite(in InboundEvent evt) { E.Add(evt); return true; } }

    [Fact]
    public void Checksum_lists_have_the_client_counts()
    {
        Assert.Equal(49, Wire2016Profile.Files.Length);
        Assert.Equal(53, Wire2026Profile.Files.Length);
        Assert.DoesNotContain("MapLinkPoint", Wire2026Profile.Files);
        var sums = WireProfile.For(WireKind.Wire2016).ComputeChecksums(Path.GetTempPath());   // no tables there: '0' slots
        Assert.All(sums, s => Assert.Equal(new string('0', 32), s));
        var body = WireProfile.For(WireKind.Wire2026).BuildMapLogin(1500, "Bot", WireProfile.For(WireKind.Wire2026).ComputeChecksums(Path.GetTempPath()));
        Assert.Equal(22 + 53 * 32, body.Length);
    }

    [Fact]
    public void Swing_damage_is_read_on_both_wires()
    {
        foreach (var kind in new[] { WireKind.Wire2016, WireKind.Wire2026 })
        {
            var w = WireProfile.For(kind);
            var (len, dmgBytes) = w.SwingDamage;
            var p = new byte[len];
            BinaryPrimitives.WriteUInt16LittleEndian(p, 7); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), 9);
            if (dmgBytes == 4) BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(6), 70000); else BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(6), 700);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(6 + dmgBytes), 1234);
            var sink = new Sink();
            DecoderTable.CreateDefault(w).Dispatch(0x2448, p, 0, sink);
            var e = Assert.Single(sink.E);
            Assert.Equal(InboundKind.Damage, e.Kind);
            Assert.Equal(7, e.Handle); Assert.Equal(9, e.Handle2);
            Assert.Equal(dmgBytes == 4 ? 70000 : 700, e.A);
            Assert.Equal(1234, e.B);
        }
    }

    [Fact]
    public void Soul_stone_window_carries_prices_and_shop_kinds_name_roles()
    {
        // NextA's SHOPOPENSOULSTONE (15:50:06): hp {339, max 58, price 28}, sp {179, max 20, price 12}; 6 HP stones then
        // cost 168 and 2 SP stones 24 (CENCHANGE): the unit price is the third field
        var p = Convert.FromHexString("530100003A0000001C000000B3000000140000000C000000");
        var sink = new Sink();
        DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016)).Dispatch(0x3C05, p, 0, sink);
        var m = Assert.Single(sink.E, e => e.Kind == InboundKind.StoneShop);
        Assert.Equal(28, m.A); Assert.Equal(58, m.B); Assert.Equal(12, m.C); Assert.Equal(20u, m.X);
        Assert.Contains(sink.E, e => e.Kind == InboundKind.ShopList);
        Assert.Equal(2, OpenShopProcedure.RoleOfShop(0x3C05));
        Assert.Equal(4, OpenShopProcedure.RoleOfShop(0x3C0A));
        Assert.Equal(8, OpenShopProcedure.RoleOfShop(0x3C03));
        Assert.Equal(1, OpenShopProcedure.RoleOfShop(0x3C0B));
    }

    [Fact]
    public void Someone_swing_carries_rest_hp_not_damage()
    {
        // PDB layout: attacker u16, defender u16, flag u8, resthp u32 @5, order u16, index u8, sequence u8 (13 B);
        // the 2026 frame is 20 B (7 trailing bytes)
        foreach (var len in new[] { 13, 20 })
        {
            var p = new byte[len];
            BinaryPrimitives.WriteUInt16LittleEndian(p, 7); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(2), 1000);
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(5), 33);
            var sink = new Sink();
            DecoderTable.CreateDefault(WireProfile.For(len == 13 ? WireKind.Wire2016 : WireKind.Wire2026)).Dispatch(0x2449, p, 0, sink);
            var e = Assert.Single(sink.E);
            Assert.Equal(33, e.B); Assert.Equal(-1, e.A);
        }
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.Damage, h: 7, h2: 1000, a: -1, b: 60);
        t.Tick();
        Assert.Equal(60, t.Ctx.World.Self.Hp);
        Assert.Equal(40, t.Ctx.Events.Last(EventKind.Damaged)!.Value.Arg2);
    }

    [Fact]
    public void Wide_2026_char_base_is_canonicalised()
    {
        var p = new byte[362];
        p[25] = 33;                                                   // level
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(26), 5555);  // exp
        BinaryPrimitives.WriteUInt64LittleEndian(p.AsSpan(59), 777);   // cen (one byte after the 2016 offset 58)
        "Rou"u8.CopyTo(p.AsSpan(67));
        var sink = new Sink();
        DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2026)).Dispatch(0x1038, p, 0, sink);
        var b = sink.E.First(x => x.Kind == InboundKind.SelfBase);
        Assert.Equal(33, b.A); Assert.Equal(5555, b.B); Assert.Equal(777, b.C); Assert.Equal("Rou", b.Text);
    }

    [Fact]
    public void Wrong_width_is_reported_not_misread()
    {
        var w = new Wire2026Profile();
        byte[]? s = null;
        var p = new byte[100];
        var o = w.Normalize(0x1038, p, ref s);
        Assert.Equal(100, o.Length);
        Assert.Equal(1, w.Mismatches[0x1038]);
    }

    [Fact]
    public void Regen_mob_2026_row_keeps_the_head()
    {
        var p = new byte[188];
        BinaryPrimitives.WriteUInt16LittleEndian(p, 4242); BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(3), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(5), 100); BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(9), 200);
        var sink = new Sink();
        DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2026)).Dispatch(0x1C08, p, 0, sink);
        var e = Assert.Single(sink.E);
        Assert.Equal(4242, e.Handle); Assert.Equal(1, e.B); Assert.Equal(100u, e.X); Assert.Equal(200u, e.Y);
    }

    /// <summary>The 2016 path against a real 2016 capture (skipped when the capture or the decoder tool is absent):
    /// the zone's server-to-client frames of Z:/Full.pcapng decode into a map login, a character base and entities.</summary>
    [Fact]
    public void Decodes_a_2016_capture()
    {
        if (!File.Exists("Z:/Full.pcapng") || !File.Exists("C:/Projects/fiesta-proxy/tools/pcap_decode.py")) return;
        var frames = Pcap.ServerFrames("Z:/Full.pcapng", 9016);
        Assert.NotNull(frames);
        var sink = new Sink();
        var table = DecoderTable.CreateDefault(WireProfile.For(WireKind.Wire2016));
        foreach (var (op, p) in frames) table.Dispatch(op, p, 0, sink);
        Assert.Contains(sink.E, e => e.Kind == InboundKind.MapLoginAck && e.Handle > 0 && e.X > 0);
        var b = sink.E.First(e => e.Kind == InboundKind.SelfBase);
        Assert.InRange(b.A, 1, 150);
        Assert.Contains(sink.E, e => e.Kind == InboundKind.EntityAppeared);
        Assert.Contains(sink.E, e => e.Kind == InboundKind.ItemCell && e.A == 9);
        Assert.Contains(sink.E, e => e.Kind == InboundKind.SkillLearned);
    }
}

/// <summary>Server-to-client frames of a capture through fiesta-proxy's decoder (text output parsed).</summary>
public static class Pcap
{
    public static List<(ushort Op, byte[] P)>? ServerFrames(string pcap, int port)
    {
        const string tool = "C:/Projects/fiesta-proxy/tools/pcap_decode.py";
        if (!File.Exists(pcap) || !File.Exists(tool)) return null;
        var psi = new ProcessStartInfo("python", $"\"{tool}\" \"{pcap}\" --port {port} --no-struct --hex-limit 0 --hide-movement")
        { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(tool)! };
        psi.Environment["XOR_TABLE_PATH"] = "C:/Projects/ik-fiesta-bots/xor-table.hex";
        Process? pr;
        try { pr = Process.Start(psi); } catch (System.ComponentModel.Win32Exception) { return null; }
        if (pr is null) return null;
        var o = new List<(ushort, byte[])>();
        ushort op = 0; List<byte>? cur = null;
        string? line;
        while ((line = pr.StandardOutput.ReadLine()) is not null)
        {
            var t = line.TrimStart();
            if (t.StartsWith("S<- ") || t.StartsWith("C-> "))
            {
                if (cur is not null) o.Add((op, cur.ToArray()));
                cur = null;
                if (!t.StartsWith("S<- ")) continue;
                var i = t.IndexOf("[0x", StringComparison.Ordinal);
                op = Convert.ToUInt16(t.Substring(i + 3, 4), 16);
                cur = new List<byte>();
            }
            else if (cur is not null && t.Length > 6 && t[4] == ' ' && t.Length >= 6 && Uri.IsHexDigit(t[0]))
            {
                var bar = t.IndexOf('|');
                var hex = (bar > 0 ? t[6..bar] : t[6..]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var h in hex) if (h.Length == 2) cur.Add(Convert.ToByte(h, 16));
            }
        }
        if (cur is not null) o.Add((op, cur.ToArray()));
        pr.WaitForExit(60_000);
        return o.Count == 0 ? null : o;
    }
}

/// <summary>Navigation port (corridor A*, funnel, nudge, goal snap).</summary>
public class NavTests
{
    // 64 x 64 tiles, a wall at x = 30 from y = 0 to 50 (a gap at the bottom)
    private static BlockLayer Map() => BlockLayer.FromBits("t", 64, 64, (x, y) => x == 30 && y < 50);

    [Fact]
    public void Path_goes_around_the_wall_and_every_leg_is_walkable()
    {
        var layer = Map();
        var mesh = NavMesh.Build(layer);
        var r = PathSearch.Find(mesh, 10 * 6.25, 10 * 6.25, 50 * 6.25, 10 * 6.25);
        Assert.Equal(PathStatus.Ready, r.Status);
        var pts = new List<(double, double)> { (10 * 6.25, 10 * 6.25) };
        pts.AddRange(r.Waypoints.Select(p => ((double)p.X, (double)p.Y)));
        for (var i = 1; i < pts.Count; i++)
            Assert.True(GameRules.MoveSegmentAccepted(layer, pts[i - 1].Item1, pts[i - 1].Item2, pts[i].Item1, pts[i].Item2), $"leg {i} crosses the wall");
        Assert.Contains(r.Waypoints, p => p.Y / 6.25 >= 49);   // it used the gap
        Assert.True(r.Length < 2.2 * (40 + 2 * 40) * 6.25);
    }

    [Fact]
    public void Blocked_goal_is_snapped()
    {
        var mesh = NavMesh.Build(Map());
        var r = PathSearch.Find(mesh, 10 * 6.25, 10 * 6.25, 30 * 6.25 + 1, 20 * 6.25);
        Assert.Equal(PathStatus.Ready, r.Status);
        Assert.True(r.Partial);
    }

    [Fact]
    public void Reachability_follows_components()
    {
        var layer = BlockLayer.FromBits("t", 64, 64, (x, y) => x == 30);
        var mesh = NavMesh.Build(layer);
        Assert.False(PathSearch.Reachable(mesh, 10, 10, 50, 10));
        Assert.True(PathSearch.Reachable(mesh, 10, 10, 20, 40));
    }

    /// <summary>A tile on the blocked edge beside walkable ground counts as that ground's region (a mob at a cliff edge, we
    /// mid-step across a corner): read as the tile alone, a reachable pull flipped to 'on ground we cannot walk to' on the way
    /// in (NextA, Linkfield02 16:10:46). A blocked tile far from any walkable one stays unreachable.</summary>
    [Fact]
    public void Reachability_reads_a_blocked_edge_tile_as_the_ground_beside_it()
    {
        // a wall 2 tiles thick at x 30-31, and a solid block 20x20 at the top right
        var layer = BlockLayer.FromBits("t", 64, 64, (x, y) => x == 30 || x == 31 || (x >= 40 && y >= 40));
        var mesh = NavMesh.Build(layer);
        Assert.True(PathSearch.Reachable(mesh, 10, 10, 29, 10), "plain ground");
        Assert.True(PathSearch.Reachable(mesh, 10, 10, 30, 10), "the wall's edge beside our side");
        Assert.True(PathSearch.Reachable(mesh, 30, 12, 10, 10), "we stand on the edge");
        Assert.False(PathSearch.Reachable(mesh, 10, 10, 50, 50), "deep inside the solid block");
        Assert.False(PathSearch.Reachable(mesh, 10, 10, 33, 10), "the far side of the wall");
    }
}

/// <summary>GameRules (formulas as measured; REVIEW section 5).</summary>
public class GameRulesTests
{
    [Fact]
    public void Reach_formulas()
    {
        // the game client's rules: a mob's attackable distance is its body (+ 450 with a bow); a swing starts within that
        // + 50 - 10 and keeps within + 50; a skill on a mob reaches Range + body and is cast while that + 50 exceeds the
        // distance; on a character Range + 50; with no target Range
        Assert.Equal(50, GameRules.MobBody(TestData.M));
        Assert.Equal(50, GameRules.Attackable(50, WeaponClass.Melee));
        Assert.Equal(500, GameRules.Attackable(50, WeaponClass.Bow));
        Assert.Equal(50 + 40, GameRules.BashStartReach(50, WeaponClass.Melee));
        Assert.Equal(50 + 50, GameRules.BashReach(50, WeaponClass.Melee));
        Assert.Equal(100 + 50, GameRules.Skillable(TestData.S, 50, targetIsMob: true, hasTarget: true));
        Assert.Equal(100 + 50, GameRules.Skillable(TestData.S, 0, targetIsMob: false, hasTarget: true));
        Assert.Equal(100, GameRules.Skillable(TestData.S, 0, targetIsMob: false, hasTarget: false));
        Assert.Equal(50, GameRules.Skillable(null, 0, true, true));
        Assert.Equal(100 + 50 + 50, GameRules.SkillReach(TestData.S, 50));
    }

    [Fact]
    public void Move_fail_classification()
    {
        Assert.Equal(MoveFailKind.Desync, MoveController.Classify((1000, 1000), (1300, 1000)));
        Assert.Equal(MoveFailKind.Blocked, MoveController.Classify((1000, 1000), (1050, 1000)));
    }
}

/// <summary>Actions: result matching, refusals, timeouts, claims.</summary>
public class ActionTests
{
    [Fact]
    public void Cast_resolves_from_the_cast_start_and_from_a_refusal()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Tick();
        var a = t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        Assert.True(a.Value > 0, t.Ctx.Actions.LastRejection.ToString());
        Assert.Contains(IntentEncoder.OpCastObj, Drain(t));
        t.Ev(InboundKind.SkillCastStart, h2: 2000, a: 0, b: 1);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
        Assert.True(t.Ctx.World.Skills.ReadyInMs(0, 0, t.Clock.NowMs) > 0);   // cooldown from the server's start
        t.Tick(30);
        var b = t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Ev(InboundKind.CastFail, a: 0x0FCA);
        t.Tick();
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(b).State);
        Assert.Equal(0x0FCA, t.Ctx.Actions.Get(b).Code);
    }

    [Fact]
    public void Out_of_range_is_a_local_refusal_with_a_handle()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 9000, y: 5000);
        t.Tick();
        var a = t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(a).State);
        Assert.Equal((ushort)LocalRefusal.OutOfRange, t.Ctx.Actions.Get(a).Code);
    }

    [Fact]
    public void Unanswered_action_times_out_and_link_loss_fails_it()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Tick();
        var a = t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Tick(40);
        Assert.Equal(ActionState.TimedOut, t.Ctx.Actions.Get(a).State);
        var b = t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Ev(InboundKind.LinkChanged, a: (long)LinkState.Disconnected);
        t.Tick();
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(b).State);
    }

    [Fact]
    public void Higher_layer_claims_preempt_lower_layers()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ctx.Actions.SetClaims(1, Resource.Movement);
        var a = t.Ctx.Move.Order(new MoveOrder(6000, 5000, false, 10, ActionId.None), t.Ctx, 2);
        Assert.Equal(-1, a.Value);
        Assert.Equal(LocalRefusal.Preempted, t.Ctx.Actions.LastRejection);
    }

    /// <summary>An order's arrival is stamped, so the moment before a trip's next leg goes out still reads as moving
    /// (NavModule.OnTheMove): L1Joker's leg ended 60 ms after 'riding on past Harkan' and the fight got it off the mount
    /// (EldPri01 15:37:49).</summary>
    [Fact]
    public void An_arrival_is_stamped_for_the_gap_before_the_next_leg()
    {
        using var t = new TestBot();
        t.Tick(30);   // spawn settle
        var before = t.Ctx.Move.ArrivedAt;
        var a = t.Ctx.Move.Order(new MoveOrder(5600, 5000, false, 10, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => !t.Ctx.Actions.Get(a).Pending, 2000);
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
        Assert.False(t.Ctx.Move.Moving);
        Assert.True(t.Ctx.Move.ArrivedAt > before && t.Clock.NowMs - t.Ctx.Move.ArrivedAt <= Fiesta.Bot.Api.NavModule.TripLegGapMs,
            $"arrived at {t.Ctx.Move.ArrivedAt}, now {t.Clock.NowMs}");
    }

    [Fact]
    public void Reissuing_the_same_move_keeps_the_running_order()
    {
        using var t = new TestBot();
        t.Tick(30);   // spawn settle
        var a = t.Ctx.Move.Order(new MoveOrder(5600, 5000, false, 10, ActionId.None), t.Ctx, 1);
        t.Tick();
        var b = t.Ctx.Move.Order(new MoveOrder(5605, 5000, false, 10, ActionId.None), t.Ctx, 1);
        Assert.Equal(a, b);
        // (the path comes from the job pool in real time: a fixed Tick(200) of the manual clock raced it under load)
        t.TickUntil(() => !t.Ctx.Actions.Get(a).Pending, 2000);
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
        Assert.True(Math.Abs(t.Ctx.World.Self.Pos.X - 5600) < 2);
    }

    [Fact]
    public void Refused_swing_starts_are_not_rearmed_forever()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5160, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        for (var i = 0; i < 5; i++) { t.Ev(InboundKind.BashStop, h: 1000); t.Tick(); }
        Assert.False(t.Ctx.Combat.Bashing);
        Assert.Equal(2000, t.Ctx.Combat.RefusedTarget);
        Assert.True(t.Sent.Count(o => o == IntentEncoder.OpBashStart) <= 2);
        Assert.Equal(GameRules.BashStartReach(50, WeaponClass.Melee) + 10, GameRules.BashReach(50, WeaponClass.Melee));
    }

    [Fact]
    public void One_cease_fire_with_nothing_landed_is_retried_then_a_second_stops_the_bash()
    {
        // NextA, 02:48:22: one CEASE_FIRE right after the start, then 24 s "bashing" without a packet
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5060, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        var starts = t.Sent.Count(o => o == IntentEncoder.OpBashStart);
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.True(t.Sent.Count(o => o == IntentEncoder.OpBashStart) > starts);   // retried
        Assert.True(t.Ctx.Combat.Bashing);
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.False(t.Ctx.Combat.Bashing);                                         // the second refusal ends it
    }

    /// <summary>A cease fire as our own skill starts is the skill ending the swing stream, not a refused start: skills
    /// back to back drew one each with nothing landed between, read as refusals - a re-sync step away and back in most of
    /// NextA's fights (EldCem01 00:28:19-00:28:22).</summary>
    [Fact]
    public void Cease_fires_from_our_own_skills_are_no_refused_starts()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        var c = t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        Assert.True(c.Value > 0 && t.Ctx.Actions.Get(c).State != ActionState.Refused);
        // two cease fires with nothing landed, both while our skill is under way (two refused starts would re-sync)
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick();
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick();
        Assert.False(t.Ctx.Combat.Resyncing);
        Assert.True(t.Ctx.Combat.Bashing);
    }

    /// <summary>A swing stream our skill ended is re-armed after the skill's window, not inside it: re-armed at once, each
    /// start drew another cease fire inside the window and L1Archer sent STOP + swing start every tick, 51 times in 2.5 s
    /// (PriDn01 15:57:15-18).</summary>
    [Fact]
    public void A_swing_stream_our_skill_ended_is_rearmed_after_the_skill()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        var c = t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        Assert.True(c.Value > 0 && t.Ctx.Actions.Get(c).State != ActionState.Refused);
        t.Sent.Clear();
        for (var i = 0; i < 4; i++) { t.Ev(InboundKind.BashStop, h: 1000); t.Tick(); }
        Assert.Equal(0, t.Sent.Count(o => o == IntentEncoder.OpBashStart));   // inside the cast's window: none
        t.Clock.NowMs += 3000; t.Tick(3);
        Assert.Equal(1, t.Sent.Count(o => o == IntentEncoder.OpBashStart));   // re-armed once after it
        Assert.True(t.Ctx.Combat.Bashing);
    }

    [Fact]
    public void Swing_starts_refused_in_reach_by_our_position_take_a_resync_step()
    {
        // NextA tanked an ArchMageBook at 16 u by our position for 5 min, every swing start drawing a cease fire: the game
        // held it 186 u away (RouTemDn02 08:50-08:56). Two refused starts in reach mean a desync: a real step (ResyncStep)
        // makes the game answer with where it holds us
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        t.Sent.Clear();
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);                     // one refusal: retried only
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.True(t.Ctx.Combat.Resyncing);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);                           // the second: a step
        var dest = t.Ctx.Move.Destination;
        Assert.NotNull(dest);
        var d = Math.Sqrt(Math.Pow(dest!.Value.X - 5000, 2) + Math.Pow(dest.Value.Y - 5000, 2));
        Assert.InRange(d, CombatController.ResyncStep - 1, CombatController.ResyncStep + 1);
        // then: wait for the mob's word (here none comes: the wait runs out), run straight back at it, swing again
        t.TickUntil(() => !t.Ctx.Move.Moving);
        t.Sent.Clear();
        t.Clock.NowMs += CombatController.ResyncWaitMs + 100;
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);
        t.TickUntil(() => !t.Ctx.Combat.Resyncing);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpBashStart));
        Assert.Contains(IntentEncoder.OpBashStart, t.Sent);
    }

    [Fact]
    public void A_desync_the_fight_cannot_spare_a_step_for_takes_a_stop_where_we_stand()
    {
        // the re-sync step dropped under what is on us left the desync in place: L1Cleric had 10 of 12 casts refused out of
        // reach and died (Linkfield02 09:53:35-41). A STOP costs no time and the game answers it with where it holds us
        using var t = new TestBot();
        t.Tick();
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Tick();
        var ks = (KnowledgeStore)t.Ctx.Knowledge;
        for (var i = 0; i < 5; i++) { ks.SampleHitOn(1, t.Ctx.World.Self.Name, 3000); ks.Sample(1, MobFact.AttackInterval, 1000); }
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 3000, b: 500); t.Tick();   // on us, and we are low
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        t.Sent.Clear();
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.False(t.Ctx.Combat.Resyncing);                                       // no step
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        Assert.Contains(IntentEncoder.OpStop, t.Sent);                              // a STOP where we stand
    }

    [Fact]
    public void A_mob_on_the_players_side_running_at_us_is_not_on_us()
    {
        // a Town Guard runs at us to fight what chases us: read as our attacker, L1Archer 'committed' a 5,238 s fight on two
        // of them 34 times in 10 min, every attack refused, its hand-in trip held (Urg 13:41-13:45)
        using var t = new TestBot(new GuardData());
        t.Tick(2);
        var (px, py) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 3, x: (uint)(px + 300), y: (uint)py);   // the guard
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: (uint)(px - 300), y: (uint)py);   // a hostile one
        t.Tick();
        t.Ev(InboundKind.EntityMoved, h: 2000, h2: 1, a: (uint)(px + 300), b: (uint)py, x: (uint)(px + 4), y: (uint)py, c: 138);
        t.Ev(InboundKind.EntityMoved, h: 2001, h2: 1, a: (uint)(px - 300), b: (uint)py, x: (uint)(px - 4), y: (uint)py, c: 138);
        t.Tick();
        var w = t.Ctx.World;
        Assert.Equal(EntityKind.None, w.KindOf(w.Entities.SlotOf(2000), t.Ctx.Now) & EntityKind.Aggro);
        Assert.NotEqual(EntityKind.None, w.KindOf(w.Entities.SlotOf(2001), t.Ctx.Now) & EntityKind.Aggro);
    }

    [Fact]
    public void No_hp_stone_into_a_full_bar()
    {
        // the game refuses an HP stone at full HP (0x5006): L1Joker sent 107 into a full bar on 2026-12-04, none accepted
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.StoneReserve, a: 0, b: 50);
        t.Ev(InboundKind.SelfMaxHpSp, a: 1000, b: 100);
        t.Ev(InboundKind.SelfHp, a: 1000);
        t.Tick();
        var act = new Fiesta.Bot.Api.ActModule(t.Ctx);
        t.Sent.Clear();
        var full = act.StoneHp();
        t.Tick();
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(new ActionId(full)).State);
        Assert.DoesNotContain(IntentEncoder.OpStoneHp, t.Sent);
        t.Ev(InboundKind.SelfHp, a: 900);
        t.Tick();
        var hurt = act.StoneHp();
        t.Tick();
        Assert.NotEqual(ActionState.Refused, t.Ctx.Actions.Get(new ActionId(hurt)).State);
        Assert.Contains(IntentEncoder.OpStoneHp, t.Sent);
    }

    [Fact]
    public void The_damage_over_time_on_us_says_how_long_it_has_left()
    {
        // NextA under a 301 s poison ticking ~130 every 3 s rested 4 min for nothing (EldFor01 12:37-12:41)
        using var t = new TestBot();
        t.Tick();
        var me = t.Ctx.World.Self.Handle;
        var self = new Fiesta.Bot.Api.SelfModule(t.Ctx);
        t.Ev(InboundKind.SelfAbstate, h: me, a: 176, b: 1, c: 301000);   // StaMob4Poison on us for 301 s
        t.Tick();
        Assert.Equal(0, self.DotLeftMs());                                  // on us, nothing ticked yet
        for (var i = 0; i < 3; i++)
        {
            t.Ev(InboundKind.Damage, h: -1, h2: me, a: 130, b: (long)t.Ctx.World.Self.Hp - 130, c: 176);
            t.Tick(1, 3000);
        }
        Assert.True(self.DotDps() > 30 && self.DotDps() < 60, $"dps {self.DotDps()}");
        var left = self.DotLeftMs();
        Assert.True(left > 280000 && left <= 301000, $"left {left}");
        t.Tick(1, 10000);                                                     // no tick for 10 s: it stopped
        Assert.Equal(0, self.DotLeftMs());
    }

    [Fact]
    public void A_damage_over_time_tick_is_no_hit_for_the_rest()
    {
        // NextA, diseased for 259 s, pitched and folded its tent 8 times in Eld - every tick read as 'attacked while resting'
        using var t = new TestBot();
        t.Tick();
        var me = t.Ctx.World.Self.Handle;
        var self = new Fiesta.Bot.Api.SelfModule(t.Ctx);
        t.Ev(InboundKind.Damage, h: -1, h2: me, a: 100, b: (long)t.Ctx.World.Self.Hp - 100, c: 194);   // a disease tick
        t.Tick();
        Assert.Equal(-1, self.LastHitMs());
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Ev(InboundKind.Damage, h: 2000, h2: me, a: 50, b: (long)t.Ctx.World.Self.Hp - 50);              // a swing
        t.Tick();
        Assert.True(self.LastHitMs() >= 0);
    }

    [Fact]
    public void Swings_wait_out_the_login_guard_and_its_ceases_are_no_desync()
    {
        // L1Archer sent STOP + swing start every tick for 3 s after its login, each ceased at once, and read them as a
        // desync; the same start from the same spot was taken 4.5 s after the entry (EldFor01 12:00:54-58)
        using var t = new TestBot();
        t.Tick();
        t.Ctx.Knowledge.ObserveAtLeast(-1, MobFact.LoginRefused, 4000);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Tick();
        Assert.True(GameRules.LoginGuardLeftMs(t.Ctx) > 0);
        t.Sent.Clear();
        var a = t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        Assert.Equal(ActionState.Refused, t.Ctx.Actions.Get(a).State);
        t.Tick(3);
        Assert.DoesNotContain(IntentEncoder.OpBashStart, t.Sent);
        // a cease inside the guard (a stream begun before it was known): no refusal by range, no step, no re-arm yet
        t.Ev(InboundKind.BashStop, h: t.Ctx.World.Self.Handle); t.Tick(3);
        t.Ev(InboundKind.BashStop, h: t.Ctx.World.Self.Handle); t.Tick(3);
        Assert.False(t.Ctx.Combat.Resyncing);
        Assert.DoesNotContain(IntentEncoder.OpBashStart, t.Sent);
        // past the guard the swings go out
        t.Clock.NowMs += 5000; t.Tick();
        Assert.Equal(0, GameRules.LoginGuardLeftMs(t.Ctx));
        var b2 = t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        Assert.NotEqual(ActionState.Refused, t.Ctx.Actions.Get(b2).State);
        Assert.Contains(IntentEncoder.OpBashStart, t.Sent);
    }

    [Fact]
    public void Swing_starts_refused_on_a_moving_target_take_no_resync_step()
    {
        // a chasing mob slides out of reach and the game ends the stream: no desync (27 such steps in an hour, NextA 09:04)
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Tick();
        t.Ev(InboundKind.EntityMoved, h: 2000, a: 5016, b: 5000, x: 5300, y: 5000, c: 20);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.False(t.Ctx.Combat.Resyncing);
    }

    [Fact]
    public void A_hit_between_the_death_menu_and_the_revive_does_not_leave_its_mob_on_us()
    {
        // NextA died, a Zombie's swing landed after the death menu and re-marked it as on us; the fight picked it from the
        // revive point and walked 7.9k u back into the pack (EldCem01 10:13:37)
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5040, y: 5000);
        t.Tick();
        t.Ev(InboundKind.DeadMenu, a: 180); t.Tick();
        t.Ev(InboundKind.Damage, h: 2000, h2: 1000, a: 40, b: 0); t.Tick();
        var s = t.Ctx.World.Entities.SlotOf(2000);
        Assert.Equal(1000, t.Ctx.World.Entities.TargetOf(s));                     // marked again while dead
        t.Ev(InboundKind.Revive, a: t.Ctx.World.Map.MapId, b: 1, x: 9000, y: 9000); t.Tick();
        Assert.Equal(-1, t.Ctx.World.Entities.TargetOf(s));
        Assert.True(t.Ctx.World.Entities.LastHitUsAt(s) < 0);
    }

    [Fact]
    public void Refused_swing_starts_are_counted_per_target()
    {
        // one refusal on the last target and one on the next are not 'two refusals': L1Joker took 64 re-sync steps in an
        // hour, each right after a kill (10:22)
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5016, y: 5000);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, x: 4984, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx); t.Tick();
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        t.Ctx.Combat.Bash(2001, 1, t.Ctx); t.Tick();
        t.Ev(InboundKind.BashStop, h: 1000); t.Tick(3);
        Assert.False(t.Ctx.Combat.Resyncing);
    }

    [Fact]
    public void A_swing_stream_that_landed_is_rearmed()
    {
        using var t = new TestBot();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5060, y: 5000);
        t.Tick();
        t.Ctx.Combat.Bash(2000, 1, t.Ctx);
        t.Tick();
        for (var i = 0; i < 4; i++) { t.Ev(InboundKind.Damage, h: 1000, h2: 2000, a: 5, b: 400); t.Ev(InboundKind.BashStop, h: 1000); t.Tick(); }
        Assert.True(t.Ctx.Combat.Bashing);
        Assert.True(t.Sent.Count(o => o == IntentEncoder.OpBashStart) >= 4);
    }

    [Fact]
    public void Gate_hop_succeeds_through_a_cross_server_handoff()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 5050, y: 5000, text: "Other");
        t.Tick();
        var a = t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, t.Ctx, 30000);
        t.Tick();
        Assert.Contains(IntentEncoder.OpNpcClick, t.Sent);
        var menu = InboundEvent.Of(InboundKind.ServerMenu, 0x3C01, t.Clock.NowMs); menu.Handle = 3000; menu.Options = [(0, "Yes"), (1, "No")]; menu.Text = "move?";
        t.In.TryWrite(menu);
        t.Tick();
        // LINKOTHER, then the link goes down for the reconnect, in one tick
        t.Ev(InboundKind.MapLink, a: 2, b: 1, x: 100, y: 100);
        t.Ev(InboundKind.LinkChanged, a: (long)LinkState.Connecting);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
    }

    [Fact]
    public void A_higher_layers_move_under_attack_cancels_a_mount_summon_and_others_wait_for_it()
    {
        // NextA's flee was held for a ride-layer summon under three mobs until it timed out, and died (21:06:14-22)
        using var t = new TestBot();
        t.Tick(30);
        var mount = t.Ctx.Actions.Issue(ActionKind.Mount, 6, 0, 0, [IntentEncoder.UseItem(0, 9, 0)]);
        Assert.True(mount.Value > 0);
        t.Sent.Clear();
        t.Ctx.Move.Order(new MoveOrder(5400, 5000, false, 10, ActionId.None), t.Ctx, 7);   // a lower layer: waits
        t.Tick(5);
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        Assert.True(t.Ctx.Actions.Get(mount).Pending);
        t.Ctx.Move.Order(new MoveOrder(4600, 5000, false, 10, ActionId.None), t.Ctx, 1);   // survival, nothing on us: waits too
        t.Tick(5);
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        Assert.True(t.Ctx.Actions.Get(mount).Pending);
        // (L1Cleric's rest walk cancelled its summon five times with nothing near and it walked into a pack, EldPri01 10:49)
        var me = t.Ctx.World.Self.Handle >= 0 ? t.Ctx.World.Self.Handle : 1000;
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: (long)EntityKind.Mob, b: 1, c: 10, x: 5100, y: 5000);
        t.Ev(InboundKind.Damage, h: 2001, h2: me, a: 5, b: 1);   // a mob on us: the survival move goes
        t.Ctx.Move.Order(new MoveOrder(4600, 5000, false, 10, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);
        Assert.Equal(ActionState.Cancelled, t.Ctx.Actions.Get(mount).State);
    }

    /// <summary>nav.atGate: a gate hop past its walk in (clicking, answering the menu) is at the gate - the fight rides on
    /// through it instead of reading the stop as 'not riding' (NextA fought four CemWolves at Linkfield01's gate).</summary>
    [Fact]
    public void A_gate_hop_at_its_gate_reads_at_gate_and_a_walk_to_it_does_not()
    {
        using var t = new TestBot();
        t.Tick(30);
        var nav = new Fiesta.Bot.Api.NavModule(t.Ctx);
        t.Ev(InboundKind.EntityAppeared, h: 3001, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 8000, y: 5000, text: "Far");
        t.Tick();
        t.Ctx.Procedures.Start(new GateHopProcedure(3001, "Far"), ActionKind.Gate, 1, t.Ctx, 60000);
        t.Tick();
        Assert.True(nav.Traveling());
        Assert.False(nav.AtGate(), "walking to a gate 3000 u off is not being at it");
        foreach (var p in t.Ctx.Procedures.Active) if (p is GateHopProcedure g) g.Cancel();
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 5050, y: 5000, text: "Other");
        t.Tick();
        t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, t.Ctx, 30000);
        t.Tick();
        Assert.Contains(IntentEncoder.OpNpcClick, t.Sent);
        Assert.True(nav.AtGate(), "clicked the gate, waiting for its menu: at the gate");
    }

    [Fact]
    public void A_lower_layers_gate_hop_does_not_cancel_a_pending_mount()
    {
        // the quest layer's hop never takes the legs from the ride layer's summon (NextA never mounted 21:23 - 08:35)
        using var t = new TestBot();
        t.Tick(30);
        var mount = t.Ctx.Actions.Issue(ActionKind.Mount, 2, 0, 0, [IntentEncoder.UseItem(0, 9, 0)]);   // the ride layer
        Assert.True(mount.Value > 0);
        t.Sent.Clear();
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 6000, y: 5000, text: "Other");
        t.Tick();
        t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 6, t.Ctx, 30000);   // the quest layer's hop
        t.Tick(80);
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        Assert.True(t.Ctx.Actions.Get(mount).Pending);
    }

    [Fact]
    public void A_mounted_gate_hop_rides_to_the_gate_and_gets_off_only_to_click()
    {
        // NextA fled mounted "through the gate (1051 u, 3.1 s at 335 u/s)" and the hop got off before the walk: it ran the
        // 1051 u on foot at 120 u/s into the mobs behind it (EldCem01 19:19:57, 19:20:17)
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 6000, y: 5000, text: "Other");
        t.Tick();
        Assert.True(t.Ctx.World.Self.Mounted);
        t.Sent.Clear();
        t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, t.Ctx, 30000);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);
        Assert.DoesNotContain(IntentEncoder.OpItemUse, t.Sent);   // still in the saddle on the way
        Assert.True(t.Ctx.World.Self.Mounted);
        // at the gate the click waits for the rider to get off (no mount item in this test bag: the hop says so)
        using var u = new TestBot();
        u.Tick(30);
        u.Ev(InboundKind.Mount, h: 9000, a: 1);
        u.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 5050, y: 5000, text: "Other");
        u.Tick();
        u.Sent.Clear();
        var a = u.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, u.Ctx, 30000);
        u.Tick(2);
        Assert.DoesNotContain(IntentEncoder.OpNpcClick, u.Sent);
        Assert.Equal(ActionState.Failed, u.Ctx.Actions.Get(a).State);
    }

    [Fact]
    public void A_gate_click_from_a_pitched_tent_folds_it_first_and_clicks_after_the_fold_ack()
    {
        // NextM camped at 02:24:35 and clicked three gates over five minutes: the server answers no camped click
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.Tent, a: 1, b: 0x0A81);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 5050, y: 5000, text: "Other");
        t.Tick();
        Assert.True(t.Ctx.World.Self.TentPitched);
        t.Sent.Clear();
        t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, t.Ctx, 30000);
        t.Tick(3);
        Assert.Contains(IntentEncoder.OpFoldTent, t.Sent);
        Assert.DoesNotContain(IntentEncoder.OpNpcClick, t.Sent);
        t.Ev(InboundKind.Tent, a: 0, b: 0x0A81);
        t.Tick(2);
        Assert.Contains(IntentEncoder.OpNpcClick, t.Sent);
    }

    [Fact]
    public void A_move_from_a_pitched_tent_folds_first_and_walks_after_the_fold_ack()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.Tent, a: 1, b: 0x0A81);
        t.Tick();
        t.Sent.Clear();
        t.Ctx.Move.Order(new MoveOrder(5400, 5000, false, 10, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpFoldTent));   // the fold goes with the first leg, after the path
        t.Tick(3);
        Assert.Contains(IntentEncoder.OpFoldTent, t.Sent);
        Assert.DoesNotContain(IntentEncoder.OpMoveRun, t.Sent);
        t.Ev(InboundKind.Tent, a: 0, b: 0x0A81);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun));
        Assert.Contains(IntentEncoder.OpMoveRun, t.Sent);
    }

    [Fact]
    public void An_unanswered_gate_click_is_logged_and_retried_never_a_map_avoid()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 5050, y: 5000, text: "Other");
        t.Tick();
        var a = t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, t.Ctx, 30000);
        t.Tick();
        Assert.Contains(IntentEncoder.OpNpcClick, t.Sent);
        t.Tick(150);                                   // no menu for 7.5 s
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(a).State);
        Assert.Empty(t.Ctx.RefusedMaps);               // a gate is never banned: the fault is ours
    }

    [Fact]
    public void A_gate_click_waits_for_the_game_held_position_to_be_in_reach()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)(EntityKind.Gate | EntityKind.Npc), b: 1, x: 5050, y: 5000, text: "Other");
        t.Tick();
        // the game still holds us 1600 away (e.g. moves it did not take): no click from here
        t.Ctx.World.Self.GetType().GetProperty("ServerPos")!.SetValue(t.Ctx.World.Self, ((uint)6650, (uint)5000));
        t.Sent.Clear();
        t.Ctx.Procedures.Start(new GateHopProcedure(3000, "Other"), ActionKind.Gate, 1, t.Ctx, 30000);
        t.Tick(2);
        Assert.DoesNotContain(IntentEncoder.OpNpcClick, t.Sent);
        // our belief is re-synced to where the game has us, so the walk in starts from the true spot (the test world
        // has no walkability map, so the walk itself is not run here)
        Assert.True(t.Ctx.World.Self.Pos.X > 6000);
    }

    [Fact]
    public void The_click_answer_timeout_and_reach_are_learned_from_answered_clicks()
    {
        using var t = new TestBot();
        t.Tick(30);
        Assert.Equal(4321, Camp.AnswerTimeoutMs(t.Ctx, 4321));            // nothing measured: the caller's prior
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 28, x: 5100, y: 5000);
        t.Tick();
        for (var i = 0; i < Camp.MinSamples; i++)
        {
            Camp.Click(t.Ctx, 3000, -1);
            t.Clock.NowMs += 40 + i;                                       // answers 40-47 ms later
            t.Ev(InboundKind.NpcMenu, a: 28);
            t.Tick(1, 0);
        }
        var timeout = Camp.AnswerTimeoutMs(t.Ctx, 4321);
        Assert.InRange(timeout, 47 * 2, 47 * 4 + 10);                     // a high percentile x4, at least the slowest x2
        Assert.Equal(100, Camp.AnsweredReach(t.Ctx), 0);                  // answered from 100 away (game-held position)
    }

    [Fact]
    public void A_refused_leg_blocks_its_tiles_on_that_map_and_they_survive_a_visit_elsewhere()
    {
        var o = new NavOverlay();
        o.OnMap("Eld");
        for (var tx = 10; tx <= 20; tx++) o.LearnBlocked(tx, 5, long.MaxValue);
        Assert.Equal(11, o.SnapshotBlocked(0).Count);
        o.OnMap("RouCos03");
        Assert.Empty(o.SnapshotBlocked(0));                 // another map: its own (none yet)
        o.Clear();                                          // a map change forgets doors only
        o.OnMap("Eld");
        Assert.Equal(11, o.SnapshotBlocked(0).Count);       // back on Eld: what the game taught us is still there
    }

    [Fact]
    public void A_move_the_game_refuses_teaches_every_tile_of_the_leg()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ctx.Move.Order(new MoveOrder(5100, 5000, false, 1, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        t.Ev(InboundKind.MoveFail, x: 5000, y: 5000);         // refused where we stand
        t.Tick();
        var blocked = t.Ctx.Overlay.SnapshotBlocked(t.Clock.NowMs);
        Assert.True(blocked.Count >= 15, $"{blocked.Count} tiles");   // 100 units = 16 tiles, the one we stand on excluded
        Assert.DoesNotContain(((long)800 << 32) | 800u, blocked);
    }

    /// <summary>The distance covered along a leg is summed tick by tick at that tick's speed: a speed change mid-leg (a
    /// dismount, 335 -> 120 u/s) must not rewrite the leg at the new speed and snap our belief back toward its start - 291 u
    /// short of the game's position after L1Sentinel's dismount (EldPri01 04:52:59).</summary>
    /// <summary>Damage over time ticking on us is counted as incoming once its gap between ticks is seen, and only while it
    /// still ticks: a dead Wd_Prock's DoT (89 every 3 s) ran through L1Mage's next fight uncounted (WindyCave 02:49:13-29).</summary>
    [Fact]
    public void A_dot_ticking_on_us_is_incoming_damage_while_it_ticks()
    {
        using var t = new TestBot();
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        t.Ev(InboundKind.Damage, h: -1, h2: me, a: 89, b: 600, c: 89); t.Tick();
        Assert.Equal(0, t.Ctx.World.Self.DotDps(t.Clock.NowMs));             // one tick: its gap is not known yet
        t.Clock.NowMs += 3000; t.Ev(InboundKind.Damage, h: -1, h2: me, a: 89, b: 511, c: 89); t.Tick();
        Assert.InRange(t.Ctx.World.Self.DotDps(t.Clock.NowMs), 28, 31);       // 89 a tick, ~3 s apart
        t.Clock.NowMs += 5000; t.Tick();
        Assert.Equal(0, t.Ctx.World.Self.DotDps(t.Clock.NowMs));             // it stopped ticking
    }

    /// <summary>Ticks of a poison re-applied by each hit come in bursts as well as on its period: the rate is the run's damage
    /// over its time, so a burst of ticks 0.1 s apart does not set it for the rest of the run - NextA read a 200-every-3-s
    /// DiaTrumpy poison as several hundred dps for a minute and backed off single mobs (19:23-19:32).</summary>
    [Fact]
    public void A_burst_of_poison_ticks_does_not_pin_its_rate()
    {
        using var t = new TestBot();
        t.Tick(2);
        var me = t.Ctx.World.Self.Handle;
        void tick() { t.Ev(InboundKind.Damage, h: -1, h2: me, a: 200, b: 1000, c: 179); t.Tick(); }
        tick(); t.Clock.NowMs += 100; tick();                                // two hits re-apply it 0.1 s apart
        for (var i = 0; i < 6; i++) { t.Clock.NowMs += 3000; tick(); }       // then its period: 200 every 3 s
        Assert.InRange(t.Ctx.World.Self.DotDps(t.Clock.NowMs), 55, 80);       // ~67 (it read 2,000 a second)
    }

    /// <summary>A ride takes us out of battle mode: the first cast after a dismount was refused 0x0FC0 (73 of 77 such refusals
    /// followed a ride since our last CHANGEMODE, 2026-12-03 02:00-03:07).</summary>
    [Fact]
    public void A_ride_takes_us_out_of_battle_mode()
    {
        using var t = new TestBot();
        t.Tick(2);
        t.Ev(InboundKind.EntityMode, h: t.Ctx.World.Self.Handle, a: 2);   // in battle mode
        t.Tick();
        Assert.True(t.Ctx.World.Self.BattleMode);
        t.Ev(InboundKind.Mount, h: 9000, a: 1);                         // ride on
        t.Tick();
        Assert.False(t.Ctx.World.Self.BattleMode);                      // the first cast after it asks for battle mode first
    }

    /// <summary>Off the mount mid-leg: a STOP where we stand, and the rest of the order walked on from there. L1Cleric believed
    /// its leg ran on after the ride-off and stood 4.5 s 236 u short of the mobs it had committed to (EldGbl01 22:41:24).</summary>
    [Fact]
    public void A_dismount_mid_leg_stops_there_and_plans_the_rest_on_foot()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.Mount, h: 9000, a: 1);
        t.Ev(InboundKind.MountSpeed, h: 9000, a: 38, b: 355); t.Tick();
        t.Ctx.Move.Order(new MoveOrder(6400, 5000, false, 1, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        t.Tick(3);
        t.Sent.Clear();
        var at = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.Mount, h: 9000, a: 0);
        t.Tick();
        Assert.Contains(IntentEncoder.OpStop, t.Sent);
        t.TickUntil(() => t.Sent.Contains(IntentEncoder.OpMoveRun) || t.Sent.Contains(IntentEncoder.OpMoveWalk));
        Assert.True(Math.Abs(t.Ctx.World.Self.ServerPos.X - at.X) < 60, $"stopped at {t.Ctx.World.Self.ServerPos.X}, was at {at.X:0}");
    }

    [Fact]
    public void A_speed_change_mid_leg_keeps_the_distance_already_covered()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.SelfSpeed, a: 36, b: 355); t.Tick();          // 335 u/s (a mount's)
        t.Ctx.Move.Order(new MoveOrder(6400, 5000, false, 1, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        var x0 = t.Ctx.World.Self.Pos.X;
        t.Tick(20);
        var x1 = t.Ctx.World.Self.Pos.X;
        Assert.True(x1 - x0 > 250, $"moved {x1 - x0:0} u");
        t.Ev(InboundKind.SelfSpeed, a: 36, b: 127); t.Tick();          // on foot again: 120 u/s
        Assert.True(t.Ctx.World.Self.Pos.X >= x1, $"snapped back: {x1:0} -> {t.Ctx.World.Self.Pos.X:0}");
    }

    /// <summary>A MOVEFAIL that answers our STOP (the one before a mount summon cuts a leg anywhere along it) is measured
    /// against the STOP's spot, not the leg's start: NextA logged five 'desyncs' of 239-673 u an hour though the game's
    /// position lay 28 u from its STOP (03:58). It refuses no leg: nothing is learned blocked.</summary>
    [Fact]
    public void A_movefail_answering_our_stop_is_measured_from_the_stop_and_blocks_nothing()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ctx.Move.Order(new MoveOrder(5600, 5000, false, 1, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        t.Tick(30);                                           // ~1.5 s along the leg
        var (px, py) = t.Ctx.World.Self.Pos;
        Assert.True(px > 5100, $"walked: {px:0}");
        t.Ctx.Move.Stop(t.Ctx);                               // STOP where we believe we are
        Assert.True(t.Ctx.Actions.LastToldStop);
        t.Ev(InboundKind.MoveFail, x: (uint)(px - 20), y: (uint)py);   // the game's answer: 20 u short of it
        t.Tick();
        Assert.Equal(0, t.Ctx.Move.Desyncs);
        Assert.Empty(t.Ctx.Overlay.SnapshotBlocked(t.Clock.NowMs));
        Assert.Equal(px - 20, t.Ctx.World.Self.Pos.X, 0);   // its position taken
        // far from the STOP it is a real desync - still nothing blocked
        t.Ctx.Move.Order(new MoveOrder(5900, 5000, false, 1, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        t.Tick(10);
        t.Ctx.Move.Stop(t.Ctx);
        var (sx, sy) = t.Ctx.World.Self.Pos;
        t.Ev(InboundKind.MoveFail, x: (uint)(sx - 400), y: (uint)sy);
        t.Tick();
        Assert.Equal(1, t.Ctx.Move.Desyncs);
        Assert.Empty(t.Ctx.Overlay.SnapshotBlocked(t.Clock.NowMs));
    }

    [Fact]
    public void An_out_of_range_refusal_re_syncs_our_position_and_learns_no_range()
    {
        using var t = new TestBot();
        t.Tick(30);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5000);
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));      // 80 < Range 100 + body 50 + 50
        t.Ctx.World.Self.GetType().GetProperty("ServerPos")!.SetValue(t.Ctx.World.Self, ((uint)4700, (uint)5000));
        t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Tick();
        t.Ev(InboundKind.CastFail, a: 0x0FCA);                                 // the game had us elsewhere
        t.Tick();
        Assert.Equal(4700, t.Ctx.World.Self.Pos.X, 0);                       // re-synced to the game's position
        t.Clock.NowMs += 2000; t.Tick();
        t.Ctx.World.Self.GetType().GetProperty("Pos")!.SetValue(t.Ctx.World.Self, (5000.0, 5000.0));
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));      // the skill's range is the data's, untouched
    }

    [Fact]
    public void A_mob_spawning_in_view_takes_skills_only_after_the_learned_guard()
    {
        using var t = new TestBot();
        t.Tick(30);
        const long spawning = (long)EntityKind.Mob | EntityDecoder.KSpawning;
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: spawning, b: 1, x: 5080, y: 5000);
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2000));         // nothing learned yet: try
        t.Ctx.Combat.Cast(0, 2000, 1, t.Ctx);
        t.Clock.NowMs += 500;
        t.Ev(InboundKind.CastFail, a: 0x0FCD);                                    // refused 500+ ms after its spawn
        t.Tick();
        Assert.Equal(1, t.Ctx.Combat.CastsRefused);
        t.Ev(InboundKind.EntityAppeared, h: 2001, a: spawning, b: 1, x: 5080, y: 5010);
        t.Tick();
        Assert.Equal(CanUseReason.Spawning, GameRules.CanUse(t.Ctx, 0, 2001));   // a fresh spawn waits the window out
        t.Ev(InboundKind.EntityAppeared, h: 2002, a: (long)EntityKind.Mob, b: 1, x: 5080, y: 5020);
        t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2002));         // came into view already spawned: no wait
        t.Clock.NowMs += 600; t.Tick();
        Assert.Equal(CanUseReason.Ok, GameRules.CanUse(t.Ctx, 0, 2001));         // past the window
        t.Ctx.Combat.Cast(0, 2001, 1, t.Ctx);
        t.Ev(InboundKind.SkillCastStart, a: 0, h2: 2001);                         // taken 600 ms after: an upper bound only
        t.Tick();
        t.Ev(InboundKind.EntityAppeared, h: 2003, a: spawning, b: 1, x: 5080, y: 5030);
        t.Tick();
        t.Clock.NowMs += 501; t.Tick();
        Assert.Equal(0, GameRules.SpawnGuardLeftMs(t.Ctx, t.Ctx.World.Entities.SlotOf(2003)));   // the wait is the refused bound, not the taken one
    }

    [Fact]
    public void The_burst_plan_holds_every_rank_of_a_skill_on_the_group_cooldown()
    {
        var d = new TestData();
        var sk = d.Skill(0)!;
        // (a use holds its group mates for its own cooldown - the client's Skill::RecordSkillUse; the data's DlyTimeGroup
        // equals DlyTime on the rows read)
        var data = new GroupData(sk with { Id = 0, DelayMs = 5000, DelayGroup = 10, DelayGroupMs = 5000 }, sk with { Id = 1, Step = 2, MinWc = sk.MinWc * 2, MaxWc = sk.MaxWc * 2, DelayMs = 5000, DelayGroup = 10, DelayGroupMs = 5000 });
        using var t = new TestBot(data);
        t.Ev(InboundKind.SkillLearned, a: 0); t.Ev(InboundKind.SkillLearned, a: 1);
        t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
        t.Ev(InboundKind.EntityHp, h: 2000, a: 100000, b: 100000);
        t.Tick(2);
        var sb = new System.Text.StringBuilder();
        var p = Burst.Decide(t.Ctx, 2000, swings: false, sb);
        Assert.Equal(1, p.FirstSkill);                                            // the higher rank first
        var at = System.Text.RegularExpressions.Regex.Matches(sb.ToString(), @"@([0-9.]+)").Take(2).Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.True(at[1] - at[0] >= 4.9, sb.ToString());                         // the next cast of the group waits its 5 s
    }

    [Fact]
    public void A_cancelled_move_stops_walking()
    {
        using var t = new TestBot();
        t.Tick(30);
        var a = t.Ctx.Move.Order(new MoveOrder(7000, 5000, false, 10, ActionId.None), t.Ctx, 1);
        t.TickUntil(() => t.Ctx.Move.Moving);
        Assert.True(t.Ctx.Move.Moving);
        t.Ctx.Actions.Cancel(a);
        t.Tick();
        Assert.False(t.Ctx.Move.Moving);
        Assert.Equal(IntentEncoder.OpStop, t.Sent[^1]);
    }

    [Fact]
    public void A_quest_accepted_in_dialogue_becomes_active()
    {
        using var t = new TestBot();
        t.Tick();
        Assert.False(t.Ctx.World.Quests.IsActive(956));
        t.Ev(InboundKind.QuestDialog, a: 956, b: 6);   // QUEST_SCRIPT_CMD ACCEPT, the only notice the server sends
        t.Tick();
        Assert.True(t.Ctx.World.Quests.IsActive(956));
        t.Ev(InboundKind.QuestDialog, a: 956, b: 10);  // DONE
        t.Tick();
        Assert.False(t.Ctx.World.Quests.IsActive(956));
        Assert.True(t.Ctx.World.Quests.IsDone(956));
    }

    [Fact]
    public void A_trip_survives_the_link_change_of_a_zone_handoff()
    {
        using var t = new TestBot();
        t.Tick(5);
        var trip = t.Ctx.Procedures.Start(new TravelProcedure("Nowhere"), ActionKind.Travel, 1, t.Ctx, 60000);
        var move = t.Ctx.Move.Order(new MoveOrder(6000, 5000, false, 10, ActionId.None), t.Ctx, 1);
        t.Ev(InboundKind.LinkChanged, a: (long)LinkState.Connecting);
        t.Tick();
        Assert.Equal(ActionState.Failed, t.Ctx.Actions.Get(move).State);          // an ordinary action fails on link loss
        Assert.NotEqual(LocalRefusal.LinkDown, (LocalRefusal)t.Ctx.Actions.Get(trip).Code);   // the trip decides itself
    }

    [Fact]
    public void A_trip_whose_walk_another_layer_takes_over_waits_instead_of_failing()
    {
        using var t = new TestBot();
        t.Ev(InboundKind.SelfBase, a: 10, b: 0, c: 100, text: "TestMap");
        t.Tick(5);
        var trip = t.Ctx.Procedures.Start(new TravelProcedure("TestMap", 9000, 5000, 50), ActionKind.Travel, 3, t.Ctx, 60000);
        t.Tick(2);
        Assert.Equal("walkFinal", t.Ctx.Procedures.Active[0].Step);
        // the combat layer walks us to a mob: the trip's own walk is cancelled
        t.Ctx.Move.Order(new MoveOrder(5100, 5000, true, 10, ActionId.None), t.Ctx, 1);
        t.Tick(5);
        Assert.True(t.Ctx.Actions.Get(trip).Pending, t.Ctx.Procedures.Recent.LastOrDefault().P?.FailReason);   // was: Failed "could not reach: Cancelled"
    }

    [Fact]
    public void A_shop_behind_a_quest_page_is_opened_with_the_menu_answer()
    {
        using var t = new TestBot();
        t.Tick(5);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 1, x: 5020, y: 5000);
        t.Tick();
        var a = t.Ctx.Procedures.Start(new OpenShopProcedure(3000), ActionKind.OpenShop, 1, t.Ctx);
        t.Tick();
        t.Sent.Clear();
        t.Ev(InboundKind.QuestDialog, a: 466, b: 2);   // the healer's quest page instead of its menu
        t.Tick();
        Assert.Contains(IntentEncoder.OpNpcMenuAck, t.Sent);
        t.Ev(InboundKind.ShopList, h: -1, a: 0x3C05);
        t.Tick();
        Assert.Equal(ActionState.Acked, t.Ctx.Actions.Get(a).State);
    }

    [Fact]
    public void Quest_counters_are_the_npc_mob_list_slots()
    {
        // the server keeps one counter per NPCMobList slot, talk slots included (PLAYER_QUEST_DATA.End_NPCMobCount[5],
        // counted at slot i). Quest 83 {talk 90, Bat, Zombie, 2015}:
        // after 27 credited Bats byte 1 read 8 and byte 2 read 3 - the old 'kill objectives in order' rule showed the Bats
        // 0/8 and the Zombies 8/8, one slot off
        var q83 = new QuestDef(83, "Purging", 30, 40, true, 90,
            [new QuestObjectiveDef(QuestObjectiveKind.Talk, 90, -1, 1) { Slot = 0 }, new QuestObjectiveDef(QuestObjectiveKind.Kill, 33, -1, 8) { Slot = 1 },
             new QuestObjectiveDef(QuestObjectiveKind.Kill, 37, -1, 8) { Slot = 2 }, new QuestObjectiveDef(QuestObjectiveKind.Kill, 2015, -1, 1) { Slot = 3 }], 100, 0, 0, 0, "");
        Assert.Equal(-1, q83.CounterOf(0));
        Assert.Equal(2, q83.CounterOf(1));
        Assert.Equal(3, q83.CounterOf(2));
        Assert.Equal(4, q83.CounterOf(3));
        // a collect objective (from QuestEndItem) has no slot and no counter
        var three = new QuestDef(421, "Kingdom", 1, 10, false, 92,
            [new QuestObjectiveDef(QuestObjectiveKind.Talk, 92, -1, 1) { Slot = 0 }, new QuestObjectiveDef(QuestObjectiveKind.Kill, 1030, -1, 5) { Slot = 1 },
             new QuestObjectiveDef(QuestObjectiveKind.Collect, 3, 3079, 8), new QuestObjectiveDef(QuestObjectiveKind.Kill, 1034, -1, 2) { Slot = 2 }], 100, 0, 0, 0, "");
        Assert.Equal(2, three.CounterOf(1));
        Assert.Equal(-1, three.CounterOf(2));
        Assert.Equal(3, three.CounterOf(3));
    }

    [Fact]
    public void A_hand_in_with_a_reward_choice_names_the_pick_before_the_ack()
    {
        using var t = new TestBot();
        t.Tick(5);
        t.Ev(InboundKind.QuestDialog, a: 8, b: 6);   // accepted earlier
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 1, x: 5020, y: 5000);
        t.Tick();
        t.Ctx.Procedures.Start(new QuestDialogueProcedure(3000, 8, -1), ActionKind.Talk, 1, t.Ctx);
        t.Tick();
        t.Sent.Clear();
        var page = InboundEvent.Of(InboundKind.QuestDialog, 0x4401, t.Clock.NowMs); page.A = 8; page.B = 2; page.C = 714; page.Handle2 = 88;
        t.In.TryWrite(page);
        t.Tick();
        var i = t.Sent.IndexOf(IntentEncoder.OpQuestRewardSelect);
        Assert.True(i >= 0 && i < t.Sent.IndexOf(IntentEncoder.OpQuestScriptAck), string.Join(",", t.Sent.Select(x => x.ToString("X4"))));
    }

    /// <summary>A give-up waits out the window after our last quest dialogue answer: L1Archer's and L1Cleric's board
    /// prunes asked 0.25 s after an accept talk and were refused (0x0B49, 2026-12-03).</summary>
    [Fact]
    public void A_give_up_waits_after_a_quest_dialogue_answer()
    {
        using var t = new TestBot();
        t.Tick(5);
        Assert.Equal(0, t.Ctx.World.Quests.GiveUpWaitMs(t.Clock.NowMs));          // no talk yet: at once
        t.Ev(InboundKind.QuestDialog, a: 8, b: 6);
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 1, x: 5020, y: 5000);
        t.Tick();
        t.Ctx.Procedures.Start(new QuestDialogueProcedure(3000, 8, -1), ActionKind.Talk, 1, t.Ctx);
        t.Tick();
        var page = InboundEvent.Of(InboundKind.QuestDialog, 0x4401, t.Clock.NowMs); page.A = 8; page.B = 2; page.C = 714; page.Handle2 = 88;
        t.In.TryWrite(page);
        t.Tick();
        Assert.Contains(IntentEncoder.OpQuestScriptAck, t.Sent);
        var wait = t.Ctx.World.Quests.GiveUpWaitMs(t.Clock.NowMs);
        Assert.InRange(wait, GameRules.GiveUpAfterTalkMs - 500, GameRules.GiveUpAfterTalkMs);
        t.Clock.NowMs += GameRules.GiveUpAfterTalkMs;
        Assert.Equal(0, t.Ctx.World.Quests.GiveUpWaitMs(t.Clock.NowMs));
    }

    [Fact]
    public void A_quest_the_NPC_chains_on_after_our_done_gets_its_pages_answered()
    {
        // the hand-in's DONE and the chain's next quest's first page come in one batch: the talk stays for that page (the
        // real client shows it) instead of ending at the DONE and leaving it unanswered
        using var t = new TestBot();
        t.Tick(5);
        t.Ev(InboundKind.QuestDialog, a: 8, b: 6);   // accepted earlier
        t.Ev(InboundKind.EntityAppeared, h: 3000, a: (long)EntityKind.Npc, b: 1, x: 5020, y: 5000);
        t.Tick();
        var id = t.Ctx.Procedures.Start(new QuestDialogueProcedure(3000, 8, -1), ActionKind.Talk, 1, t.Ctx);
        t.Tick();
        t.Sent.Clear();
        var done = InboundEvent.Of(InboundKind.QuestDialog, 0x4401, t.Clock.NowMs); done.A = 8; done.B = 10;
        var next = InboundEvent.Of(InboundKind.QuestDialog, 0x4401, t.Clock.NowMs); next.A = 9; next.B = 2; next.C = 9207;
        t.In.TryWrite(done); t.In.TryWrite(next);
        t.Tick();
        Assert.Contains(IntentEncoder.OpQuestScriptAck, t.Sent);
        Assert.True(t.Ctx.Actions.Get(id).Pending, "the talk ended at the DONE");
        var acc = InboundEvent.Of(InboundKind.QuestDialog, 0x4401, t.Clock.NowMs); acc.A = 9; acc.B = 6;
        t.In.TryWrite(acc);
        t.Tick();
        Assert.False(t.Ctx.Actions.Get(id).Pending);
    }

    private static List<ushort> Drain(TestBot t) { t.Tick(); return t.Sent; }
}

/// <summary>Brain format, linter and runtime semantics (API_SPEC 5).</summary>
public class BrainTests
{
    private const string Two = """
brain: t
api: 3
modules: [brain/t/m]
blackboard:
  fields: [A, B]
layers:
  - name: survival
    priority: 90
    machine:
      initial: ok
      states:
        ok:
          transitions:
            - { to: low, value: self.hpPct, op: "<", than: 35, hold: 200 }
        low:
          tick: m.low
          budget: 1000
          progress: self.hpPct
          transitions:
            - { to: ok, value: self.hpPct, op: ">=", than: 70 }
            - { to: ok, stuck: true }
  - name: work
    priority: 30
    machine:
      initial: a
      states:
        a:
          tick: m.count
          transitions:
            - { to: b, when: "bb.state.n ~= nil and bb.state.n >= 3" }
            - { to: b, after: 60000 }
        b:
          terminal: true
          transitions:
            - { to: a, after: 100000 }
""";
    private static readonly Dictionary<string, string> Mods = new()
    {
        ["brain/t/m"] = """
local M = {}
function M.count() bb.state.n = (bb.state.n or 0) + 1 end
function M.low() bb.bot.lowTicks = (bb.bot.lowTicks or 0) + 1 end
function M.spin() while true do end end
function M.bad() return act.cast("x") end
return M
""",
    };

    [Fact]
    public void Parses_yaml_and_json_to_the_same_model()
    {
        var y = BrainLoader.Parse(Two);
        var j = BrainLoader.FromJson(System.Text.Json.JsonSerializer.Serialize(new
        {
            brain = "t", api = 3, layers = new[] { new { name = "l", priority = 1, machine = new { initial = "s", states = new { s = new { terminal = true } } } } },
        }));
        Assert.Equal(2, y.Layers.Count);
        Assert.Equal("t", j.Brain);
        Assert.Equal(ConditionKind.Value, y.Layers[0].Machine.States["ok"].Transitions[0].Condition.Kind);
    }

    [Fact]
    public void Linter_rejects_states_without_exits_unknown_targets_and_sensors()
    {
        var bad = BrainLoader.Parse("""
brain: x
api: 3
layers:
  - name: l
    priority: 1
    machine:
      initial: s
      states:
        s:
          transitions:
            - { to: nowhere, value: self.noSuchSensor, op: "<", than: 1 }
        t: {}
""");
        var lint = BrainLinter.Lint(bad, new Dictionary<string, string>(), SensorRegistry.StaticPaths());
        Assert.Contains(lint, l => l.Code == "TARGET_UNKNOWN");
        Assert.Contains(lint, l => l.Code == "SENSOR");
        Assert.Contains(lint, l => l.Code == "NO_EXIT" && l.State == "t");
        var unknownApi = BrainLinter.Lint(BrainLoader.Parse(Two), new Dictionary<string, string> { ["brain/t/m"] = "local M = {} function M.f() return self.noSuchFn() end return M" });
        Assert.Contains(unknownApi, l => l.Code == "API_NAME");
        var shadow = BrainLinter.Lint(BrainLoader.Parse(Two), new Dictionary<string, string> { ["brain/t/social"] = "local M = {} return M" });
        Assert.Contains(shadow, l => l.Code == "MODULE_SHADOWS_API");
        // a state hook naming a function its module does not define fails at publish, not on the bots (09:01 incident)
        var gone = Two.Replace("tick: m.low", "tick: m.gone");
        Assert.NotEqual(Two, gone);
        Assert.Contains(BrainLinter.Lint(BrainLoader.Parse(gone), Mods), l => l.Code == "FN_MISSING");
        Assert.DoesNotContain(BrainLinter.Lint(BrainLoader.Parse(Two), Mods), l => l.Code == "FN_MISSING");
    }

    [Fact]
    public void Value_hold_progress_and_stuck()
    {
        using var t = new TestBot();
        var b = t.Load(Two, Mods);
        t.Tick(3);
        Assert.Equal("ok", b.Layers[0].ActivePath[0].Name);
        t.Ev(InboundKind.SelfHp, a: 20);
        t.Tick(2);
        Assert.Equal("ok", b.Layers[0].ActivePath[0].Name);   // hold 200 ms
        t.Tick(5);
        Assert.Equal("low", b.Layers[0].ActivePath[0].Name);
        t.Tick(22);                                             // no progress for 1 s -> stuck -> ok (and back after the hold)
        Assert.Contains(b.Debug.Transitions(), x => x.Kind == "stuck");
        Assert.True(t.Ctx.Events.Total(EventKind.Stuck) > 0);
    }

    [Fact]
    public void Lua_condition_state_scope_and_layers()
    {
        using var t = new TestBot();
        var b = t.Load(Two, Mods);
        t.Tick(6);
        Assert.Equal("b", b.Layers[1].ActivePath[0].Name);
        var bb = b.BlackboardJson();
        Assert.Equal(2, bb["bot"]!["fields"]!.AsObject().Count);   // the definition's blackboard
    }

    [Fact]
    public void Hot_swap_restores_bb_bot_before_a_kept_state_is_entered()
    {
        // a swap mid-trip entered quest/go with bb.bot still empty: trip:24 indexed a nil task (NextA 12:11:11)
        using var t = new TestBot();
        var b = t.Load(Two, Mods);
        t.Ev(InboundKind.SelfHp, a: 20);
        t.Tick(8);
        Assert.Equal("low", b.Layers[0].ActivePath[0].Name);
        var v2 = Two.Replace("        low:\n          tick: m.low", "        low:\n          enter: m.seen\n          tick: m.low");
        Assert.NotEqual(Two, v2);
        var mods2 = new Dictionary<string, string>(Mods);
        mods2["brain/t/m"] = Mods["brain/t/m"].Replace("return M", "function M.seen() bb.bot.enterSaw = bb.bot.lowTicks ~= nil end\nreturn M");
        b.Swap(BrainCompiler.Compile(BrainLoader.Parse(v2), mods2), keepState: true);
        Assert.True(b.BlackboardJson()["bot"]!["enterSaw"]!.GetValue<bool>());
    }

    /// <summary>A version that does not load is refused: the running brain is rebuilt and keeps ticking (a swap to a brain
    /// whose state named a missing function left five bots brainless for 90 s and three died, 09:01-09:03).</summary>
    [Fact]
    public void Hot_swap_to_a_brain_that_does_not_load_keeps_the_running_one()
    {
        using var t = new TestBot();
        var b = t.Load(Two, Mods);
        t.Ev(InboundKind.SelfHp, a: 20);
        t.Tick(8);
        Assert.Equal("low", b.Layers[0].ActivePath[0].Name);
        var hash = b.VersionHash;
        var bad = Two.Replace("        low:\n          tick: m.low", "        low:\n          enter: m.gone\n          tick: m.low");
        Assert.NotEqual(Two, bad);
        b.Swap(BrainCompiler.Compile(BrainLoader.Parse(bad), Mods), keepState: true);
        Assert.Empty(b.LoadErrors);
        Assert.Equal(hash, b.VersionHash);
        var before = b.BlackboardJson()["bot"]!["lowTicks"]!.GetValue<long>();
        t.Tick(4);
        Assert.True(b.BlackboardJson()["bot"]!["lowTicks"]!.GetValue<long>() > before, "the running brain stopped ticking");
    }

    [Fact]
    public void Hot_swap_keeps_bb_bot_and_states_and_seeds_new_defaults()
    {
        using var t = new TestBot();
        var b = t.Load(Two, Mods);
        t.Ev(InboundKind.SelfHp, a: 20);
        t.Tick(8);
        Assert.Equal("low", b.Layers[0].ActivePath[0].Name);
        var v2 = Two.Replace("fields: [A, B]", "fields: [A, B]\n  extra: 5").Replace("budget: 1000", "budget: 5000");
        var c2 = BrainCompiler.Compile(BrainLoader.Parse(v2), Mods);
        var before = b.BlackboardJson()["bot"]!["lowTicks"]!.GetValue<long>();
        b.Swap(c2, keepState: true);
        Assert.Equal("low", b.Layers[0].ActivePath[0].Name);
        var bot = b.BlackboardJson()["bot"]!;
        Assert.True(bot["lowTicks"]!.GetValue<long>() >= before);
        Assert.Equal(5, bot["extra"]!.GetValue<long>());
    }

    [Fact]
    public void Budget_is_enforced_three_overruns_restart_the_layer_and_repeated_restarts_halt_it()
    {
        using var t = new TestBot();
        var yaml = Two.Replace("tick: m.count", "tick: m.spin");
        var b = t.Load(yaml, Mods);
        var sw = Stopwatch.StartNew();
        // the first 30 s warm the caches: overruns are logged, not counted
        t.Tick(3);
        Assert.False(b.Suspended);
        t.Tick(1, 30_000);
        t.Tick(3);
        Assert.False(b.Suspended);                 // three overruns restart the layer, the brain runs on
        t.Tick(6);
        Assert.True(sw.ElapsedMilliseconds < 4000, "the spinning state was not stopped by the budget");
        Assert.True(b.Suspended);                  // a layer restarted three times within the window halts
        Assert.Contains(b.Debug.Errors(), e => e.Error.Contains("E_BUDGET"));
    }

    [Fact]
    public void Argument_errors_are_reported_without_lua_error()
    {
        using var t = new TestBot();
        var b = t.Load(Two.Replace("tick: m.count", "tick: m.bad"), Mods);
        t.Tick(2);
        Assert.Contains(b.Debug.Errors(), e => e.Error.Contains("E_ARG"));
    }

    [Fact]
    public void Operator_force_state()
    {
        using var t = new TestBot();
        var b = t.Load(Two, Mods);
        t.Tick();
        var r = (TransitionRecord)b.Control(new ControlCommand(ControlKind.ForceState, Layer: "work", State: "b"), t.Ctx)!;
        Assert.Equal("operator", r.Kind);
        Assert.Equal("b", b.Layers[1].ActivePath[0].Name);
        Assert.Throws<ArgumentException>(() => b.Control(new ControlCommand(ControlKind.ForceState, Layer: "work", State: "zz"), t.Ctx));
    }
}

/// <summary>The Lua API: zero allocation for the common crossings, iterators, constants.</summary>
public class ApiTests
{
    [Fact]
    public void Iterators_and_queries_work_and_do_not_allocate_per_tick()
    {
        using var t = new TestBot();
        for (var i = 0; i < 20; i++) t.Ev(InboundKind.EntityAppeared, h: 2000 + i, a: (long)EntityKind.Mob, b: 1, x: (uint)(5000 + 30 * i), y: 5000);
        var b = t.Load("""
brain: a
api: 3
modules: [brain/a/m]
layers:
  - name: l
    priority: 1
    machine:
      initial: s
      states:
        s:
          tick: m.t
          terminal: true
          transitions: [ { to: s, after: 99999999 } ]
""", new() { ["brain/a/m"] = """
local M = {}
function M.t()
  local n = 0
  for h in ents.near(2000, ents.MOB) do n = n + 1 end
  for h in ents.near(100, ents.MOB) do
    for h2 in ents.near(100, ents.MOB) do n = n + 0 end
  end
  bb.state.n = n
  bb.state.c = ents.count(2000, ents.MOB)
  bb.state.near = ents.nearest(ents.MOB)
  local x, y = self.pos()
  bb.state.ok = canUse(0, ents.nearest(ents.MOB))
  dbg.watch("hp", self.hpPct())
end
return M
""" });
        t.Tick(20);
        var s = b.BlackboardJson()["state"]!["l"]!;
        Assert.Equal(20, s["n"]!.GetValue<long>());
        Assert.Equal(20, s["c"]!.GetValue<long>());
        Assert.Equal(2000, s["near"]!.GetValue<long>());
        var a0 = GC.GetAllocatedBytesForCurrentThread();
        t.Tick(100);
        var per = (GC.GetAllocatedBytesForCurrentThread() - a0) / 100.0;
        Assert.True(per < 256, $"{per} B per tick");
    }

    [Fact]
    public void Manifest_and_constants()
    {
        Assert.True(GeneratedApi.FunctionCount > 200);
        Assert.Contains("skills.canUse", ApiManifest.Names());
        Assert.Contains("self.hpPct", ApiManifest.ZeroArgNumeric());
        Assert.Equal((long)EntityKind.Huntable, LuaConstants.Ents["HUNTABLE"]);
    }
}

/// <summary>Logging: zero cost when off, collapsing.</summary>
public class LoggingTests
{
    [Fact]
    public void Filtered_call_does_not_allocate()
    {
        var log = new BotLogger("x", new LogRing(64), null, new ManualClock());
        var v = 42;
        log.Log(LogCategory.Nav, LogLevel.Debug, $"warm {v}");
        var a0 = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) log.Log(LogCategory.Nav, LogLevel.Debug, $"path {i} to {v}");
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - a0);
    }

    [Fact]
    public void Repeats_collapse()
    {
        var clock = new ManualClock { NowMs = 1 };
        var log = new BotLogger("x", new LogRing(64), null, clock);
        for (var i = 0; i < 10; i++) log.Text(LogCategory.Nav, LogLevel.Note, $"walk {i} unreachable");
        clock.NowMs += 11_000;
        log.Text(LogCategory.Nav, LogLevel.Note, "other");
        var buf = new LogEntry[64];
        var n = log.Ring.Read(LogLevel.Trace, null, 0, long.MaxValue, buf);
        Assert.Equal(3, n);
        Assert.Equal(9, buf[1].Repeat);
        // the flushed line is the last repeat, not a copy of the first (a second death read as a phantom of the first)
        Assert.Equal("walk 9 unreachable", buf[1].Text);
        Assert.Contains("this is the last, at", LogRenderer.Render(buf[1]));
    }
}

/// <summary>Deterministic replay of recorded sessions (REDESIGN 12.1).</summary>
public class ReplayTests
{
    [Fact]
    public void A_recorded_session_replays_to_the_same_intents()
    {
        var file = Path.Combine(Path.GetTempPath(), $"t-{Guid.NewGuid():N}.botrec");
        List<ushort> live;
        const string brain = """
brain: r
api: 3
modules: [brain/r/m]
layers:
  - name: c
    priority: 1
    machine:
      initial: s
      states:
        s:
          tick: m.t
          terminal: true
          transitions: [ { to: s, after: 99999999 } ]
""";
        var mods = new Dictionary<string, string> { ["brain/r/m"] = "local M = {} function M.t() local h = ents.nearest(ents.MOB) if h >= 0 and not combat.bashing() then act.bash(h) end end return M" };
        using (var t = new TestBot())
        {
            var rec = new SessionRecorder(file, "t", "x", "2016");
            t.Agent.Recorder = rec.Record;
            t.Load(brain, mods);
            t.Tick(2);
            t.Ev(InboundKind.EntityAppeared, h: 2000, a: (long)EntityKind.Mob, b: 1, x: 5050, y: 5000);
            t.Tick(5);
            t.Ev(InboundKind.EntityDied, h: 2000, h2: 1000);
            t.Tick(5);
            rec.Dispose();
            live = t.Sent.ToList();
        }
        using var r = new TestBot();
        while (r.In.TryRead(out _)) { }
        r.Load(brain, mods);
        var result = new SessionReplayer(file).Run(r.Agent, r.Clock);
        Assert.Equal(live, result.Intents.Select(x => x.Opcode).ToList());
        Assert.Contains(IntentEncoder.OpBashStart, live);
    }
}

/// <summary>The test data with a mob type on the players' side (id 3: a town guard).</summary>
public sealed class GuardData : IClientData
{
    private readonly TestData _t = new();
    public MobInfoRow? Mob(int id) => id == 3 ? TestData.M with { Id = 3, InxName = "Town_Safer", IsPlayerSide = true } : _t.Mob(id);
    public ActiveSkillRow? Skill(int id) => _t.Skill(id);
    public ItemInfoRow? Item(int id) => _t.Item(id);
    public MapInfoRow? Map(int id) => _t.Map(id);
    public MapInfoRow? Map(string mapName) => _t.Map(mapName);
    public QuestDef? Quest(int id) => _t.Quest(id);
    public string? Dialog(int id) => null;
    public int ClassFamily(int classId) => 1;
    public string ClassName(int classId) => "";
    public IReadOnlyCollection<QuestDef> Quests => [];
    public string Dir => "";
}
