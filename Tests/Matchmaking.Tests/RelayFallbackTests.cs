using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Federation;
using ServerInfinite.Matchmaking;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>[2026-12-09 relay fallback] Relay sessions, the wire format shared with the hook, grants, federation, bench hook.</summary>
public class RelayFallbackTests
{
    private const uint OneOnOne = 20, Mix = 23;
    private static readonly byte[] Secret = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private static PlayerConn Wired() => new(LinkKind.Wired, ConnPref.Anyone) { Bars = 5, RttMs = 20 };

    private static RelayHub Hub(int port = 28093, int pps = 250, int bps = 49152) =>
        new(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), port)) { PacketsPerSecondPerLeg = pps, BytesPerSecondPerLeg = bps, ForwardData = true }; // forwarding tests: turn relaying on explicitly

    private static RelayMember M(int slot, uint node, string gip, uint gport = 50000, bool hard = false) =>
        new(slot, node, gip, gport, "192.168.1." + (10 + slot), 48000, hard, RelayHub.IsUnreachable(gip, gport));

    private static Dictionary<string, string> Kv(string grant) =>
        grant.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith("peer=")).Select(l => l.Split('=', 2)).ToDictionary(x => x[0], x => x[1]);

    private static byte[] KeyOf(string grant) => Convert.FromHexString(Kv(grant)["key"]);
    private static ulong SessionOf(string grant) => ulong.Parse(Kv(grant)["session"], System.Globalization.NumberStyles.HexNumber);

    // ---------------- wire format ----------------

    [Fact]
    public void SipHash_MatchesTheReferenceVectors_SameAsTheHook()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var msg = Enumerable.Range(0, 15).Select(i => (byte)i).ToArray();
        Assert.Equal(0xa129ca6149be45e5UL, RelayWire.SipHash24(key, msg));
        Assert.Equal(0x726fdb47dd0e0e31UL, RelayWire.SipHash24(key, Array.Empty<byte>()));
    }

    [Fact]
    public void BuildParseVerify_RoundTrip_AndTamperFails()
    {
        var k = new byte[16]; k[3] = 7;
        var d = RelayWire.Build(RelayWire.Data, 1, 2, 0x0123456789abcdefUL, 5, Encoding.ASCII.GetBytes("hello"), k);
        Assert.Equal(5 + RelayWire.Overhead, d.Length);
        var h = RelayWire.Parse(d)!.Value;
        Assert.Equal((RelayWire.Data, 1, 2, 0x0123456789abcdefUL, 5u, 5), (h.Type, h.Src, h.Dst, h.Session, h.Seq, h.PayloadLength));
        Assert.True(RelayWire.Verify(d, k));
        d[RelayWire.Header] ^= 1;
        Assert.False(RelayWire.Verify(d, k));
        Assert.Null(RelayWire.Parse(new byte[10]));
        Assert.Null(RelayWire.Parse(new byte[48]));   // a game probe is not a relay datagram
    }

    // ---------------- prediction ----------------

    [Fact]
    public void RelayFirst_OnlyForPairsThatCantConnect()
    {
        Assert.True(RelayHub.IsUnreachable("100.72.1.2", 50000));    // carrier-grade NAT
        Assert.True(RelayHub.IsUnreachable("", 0));
        Assert.True(RelayHub.IsUnreachable("192.168.1.5", 50000));
        Assert.False(RelayHub.IsUnreachable("203.0.113.5", 50000));
        var all = new[] { M(0, 1, "203.0.113.1"), M(1, 2, "100.72.1.2"), M(2, 3, "203.0.113.3", hard: true), M(3, 4, "203.0.113.4", hard: true) };
        Assert.Equal(1u << 1, RelayHub.FirstMaskFor(all[0], all));                          // the CGNAT seat only
        Assert.Equal((1u << 0) | (1u << 2) | (1u << 3), RelayHub.FirstMaskFor(all[1], all)); // CGNAT: every pair
        Assert.Equal((1u << 1) | (1u << 3), RelayHub.FirstMaskFor(all[2], all));           // CGNAT + the other port-changing NAT
        var lan = new[] { M(0, 1, "203.0.113.9", hard: true), M(1, 2, "203.0.113.9", hard: true) };
        Assert.Equal(0u, RelayHub.FirstMaskFor(lan[0], lan));                               // same public address: LAN, never relay first
    }

    // ---------------- sessions and forwarding ----------------

    private static (RelayHub H, string G0, string G1) TwoSeatRoom(double now = 10)
    {
        var h = Hub();
        Assert.True(h.EnsureHosted(77, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2") }, now));
        return (h, h.GrantText(77, 11, now)!, h.GrantText(77, 12, now)!);
    }

    [Fact]
    public void Grant_HasTheHookFormat_OwnKeyOnly_AndPeers()
    {
        var (h, g0, g1) = TwoSeatRoom();
        var kv = Kv(g0);
        Assert.Equal("1", kv["v"]);
        Assert.Equal("198.51.100.1:28093", kv["relay"]);
        Assert.Equal(16, kv["session"].Length);
        Assert.Equal("0", kv["slot"]);
        Assert.Equal(32, kv["key"].Length);
        Assert.Contains("peer=1,12,203.0.113.2:50000,192.168.1.11:48000\n", g0);
        Assert.DoesNotContain("peer=0,", g0);
        Assert.NotEqual(Kv(g0)["key"], Kv(g1)["key"]);
        Assert.Equal(Kv(g0)["session"], Kv(g1)["session"]);
        Assert.Null(h.GrantText(77, 999, 10));
        Assert.Null(h.GrantText(78, 11, 10));
        Assert.True(h.EnsureHosted(77, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2") }, 11));   // same room: same session
        Assert.Equal(Kv(g0)["session"], Kv(h.GrantText(77, 11, 11)!)["session"]);
    }

    [Fact]
    public void HelloRegisters_AndDataIsForwardedResignedForTheReceiver()
    {
        var (h, g0, g1) = TwoSeatRoom();
        ulong s = SessionOf(g0); byte[] k0 = KeyOf(g0), k1 = KeyOf(g1);
        var ep0 = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 50000);
        var ep1 = new IPEndPoint(IPAddress.Parse("100.72.1.2"), 61000);   // the relay sees the CGNAT's port, that's fine

        var ack = Assert.Single(h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, default, k0), ep0, 11));
        Assert.Equal(ep0, ack.To);
        Assert.True(RelayWire.Verify(ack.Data, k0));
        var ah = RelayWire.Parse(ack.Data)!.Value;
        Assert.Equal((RelayWire.HelloAck, (int)RelayWire.CtrlSlot, 0), (ah.Type, ah.Src, ah.Dst));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(ack.Data.AsSpan(RelayWire.Header)));   // registered: slot 0

        // seat 1 not registered yet: nothing forwarded
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Data, 0, 1, s, 2, new byte[] { 0xc4, 1 }, k0), ep0, 11.1));
        var ack1 = Assert.Single(h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, default, k1), ep1, 11.2));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(ack1.Data.AsSpan(RelayWire.Header)));

        var data = RelayWire.Build(RelayWire.Data, 0, 1, s, 3, new byte[] { 0xc4, 2, 3 }, k0);
        var f = Assert.Single(h.Handle(data, ep0, 11.3));
        Assert.Equal(ep1, f.To);
        Assert.True(RelayWire.Verify(f.Data, k1));     // re-signed with the receiver's key
        Assert.False(RelayWire.Verify(f.Data, k0));
        Assert.Equal(data.AsSpan(0, data.Length - RelayWire.Mac).ToArray(), f.Data.AsSpan(0, f.Data.Length - RelayWire.Mac).ToArray());
        Assert.True(h.WasRelayed(77, 11) && h.WasRelayed(77, 12) && h.PairRelayed(77, 12, 11));

        Assert.Empty(h.Handle(data, ep0, 11.4));                                                         // replay
        var forged = RelayWire.Build(RelayWire.Data, 0, 1, s, 9, new byte[] { 1 }, k1);                   // seat 1's key claiming seat 0
        Assert.Empty(h.Handle(forged, ep0, 11.5));
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Data, 0, 5, s, 10, new byte[] { 1 }, k0), ep0, 11.6));   // no such seat
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Data, 0, 1, s ^ 1, 11, new byte[] { 1 }, k0), ep0, 11.7)); // other session
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Data, 0, 0, s, 12, new byte[] { 1 }, k0), ep0, 11.8));   // to itself
        Assert.True(h.BadMac >= 1);
    }

    [Fact]
    public void RateLimitPerSeat_AndSessionsExpire()
    {
        var h = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { PacketsPerSecondPerLeg = 30, SessionMaxSeconds = 120, ForwardData = true };
        Assert.True(h.EnsureHosted(5, new[] { M(0, 1, "203.0.113.1"), M(1, 2, "203.0.113.2") }, 0));
        string g0 = h.GrantText(5, 1, 0)!, g1 = h.GrantText(5, 2, 0)!;
        ulong s = SessionOf(g0);
        var e0 = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 1); var e1 = new IPEndPoint(IPAddress.Parse("203.0.113.2"), 2);
        h.Handle(RelayWire.Build(RelayWire.Hello, 1, 255, s, 1, default, KeyOf(g1)), e1, 0);
        var sent = 0;
        for (uint i = 1; i <= 100; i++) sent += h.Handle(RelayWire.Build(RelayWire.Data, 0, 1, s, i, new byte[] { 1 }, KeyOf(g0)), e0, 0.001 * i).Count;
        Assert.InRange(sent, 30, 33);
        Assert.Null(h.GrantText(5, 1, 121));
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Data, 0, 1, s, 500, new byte[] { 1 }, KeyOf(g0)), e0, 121));
        h.Sweep(121);
        Assert.Equal(0, h.SessionCount);
    }

    [Fact]
    public void NoPublicAddress_NoSessions()
    {
        var h = new RelayHub(Secret, null);
        Assert.False(h.CanHost);
        Assert.False(h.EnsureHosted(1, new[] { M(0, 1, "203.0.113.1"), M(1, 2, "203.0.113.2") }, 0));
    }

    [Fact]
    public void ExportAndAdopt_GiveTheHomeItsOwnSeatsOnly()
    {
        var host = Hub();
        Assert.True(host.EnsureHosted(9, new[] { M(0, 1, "203.0.113.1"), M(1, 2, "203.0.113.2") }, 0));
        var part = host.ExportFor(9, node => node == 2)!;
        Assert.DoesNotContain(Kv(host.GrantText(9, 1, 0)!)["key"], part.ToJsonString());
        var home = Hub(port: 1);
        Assert.True(home.Adopt(9, JsonNode.Parse(part.ToJsonString())!.AsObject(), 0));
        Assert.Null(home.GrantText(9, 1, 0));   // not our seat
        var g = home.GrantText(9, 2, 0)!;
        Assert.Equal(host.GrantText(9, 2, 0), g);   // same relay, session and key as the host gave
        Assert.False(home.Adopt(10, new JsonObject { ["v"] = 1, ["endpoint"] = "not an address" }, 0));
    }

    // ---------------- matchmaker: local and cross-server rooms ----------------

    [Fact]
    public void LocalRoom_EachPlayerGetsTheGrantForTheirSeat()
    {
        var w = new FedWorld();
        var relayLog = new List<string>();
        var la = w.Add("LA", 101, mmTweak: mm => mm.Relay = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { Log = relayLog.Add });
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        var b = w.Enter(la, OneOnOne, Wired(), waited: 0);
        var room = w.Room(la, a.Node)!;
        w.Room(la, b.Node);
        var ga = la.Mm.RelayGrantFor(a.Am, w.Now())!;
        var gb = la.Mm.RelayGrantFor(b.Am, w.Now())!;
        Assert.Equal(room.RoomId, ga.RoomId);
        Assert.Equal(Matchmaker.SeatSerialKey(room.RoomId, $"PCB{a.Node}"), ga.Sk);
        Assert.Contains($",{b.Node},", ga.Grant);
        Assert.Contains($",{a.Node},", gb.Grant);
        Assert.Equal(Kv(ga.Grant)["session"], Kv(gb.Grant)["session"]);
        Assert.Null(la.Mm.RelayGrantFor(999, w.Now()));
        Assert.Contains(relayLog, l => l.StartsWith("RELAY session room="));
        Assert.DoesNotContain(relayLog, l => l.Contains("203.0.113.") || l.Contains("198.51.100."));   // no addresses in logs
    }

    [Fact]
    public void RelayOff_NoGrants()
    {
        var w = new FedWorld();
        var la = w.Add("LA", 101);
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired(), waited: 1);
        w.Enter(la, OneOnOne, Wired(), waited: 0);
        Assert.NotNull(w.Room(la, a.Node));
        Assert.Null(la.Mm.RelayGrantFor(a.Am, w.Now()));
    }

    [Fact]
    public async Task CrossServerRoom_BothHomesHandOutTheHostsRelay()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, mmTweak: mm => mm.Relay = Hub(port: 1001));
        var fr = w.Add("fr", 202, mmTweak: mm => mm.Relay = Hub(port: 2002));
        w.Start();
        Assert.Contains(FedCaps2.Relay, la.Node.Descriptor["caps"]!.AsArray().Select(x => (string?)x));
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        var ra = w.Room(la, a.Node); var rb = w.Room(fr, b.Node);
        Assert.NotNull(ra); Assert.NotNull(rb);
        var ga = la.Mm.RelayGrantFor(a.Am, w.Now());
        var gb = fr.Mm.RelayGrantFor(b.Am, w.Now());
        Assert.NotNull(ga); Assert.NotNull(gb);
        Assert.Equal(Kv(ga!.Grant)["session"], Kv(gb!.Grant)["session"]);
        Assert.Equal(Kv(ga.Grant)["relay"], Kv(gb.Grant)["relay"]);   // the host's relay for both
        var host = w.Servers.Single(s => s.Mm.FedCounters().Committed == 1);
        Assert.EndsWith(host == la ? ":1001" : ":2002", Kv(ga.Grant)["relay"]);
        Assert.NotEqual(Kv(ga.Grant)["key"], Kv(gb.Grant)["key"]);
    }

    [Fact]
    public void CrossServerStart_GrantDiagnosticsDistinguishMissingKeyAndExpiry()
    {
        var (hub, _, _) = TwoSeatRoom();
        var mm = new Matchmaker(3, false, 0, 1) { Relay = Hub() };
        var part = hub.ExportFor(77, _ => false)!;
        Assert.Equal("no-seat-key", mm.RelayAdopt(77, part, 10));
        part["expires"] = 0L;
        Assert.Equal("expired", mm.RelayAdopt(77, part, 10));
        part["v"] = "invalid";
        Assert.Equal("invalid-fields", mm.RelayAdopt(77, part, 10));
    }

    [Fact]
    public async Task CrossServerStart_OneAnonymousSummaryPerSide_ReportsFirstReadsAndOrigin()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, mmTweak: mm => mm.Relay = Hub());
        var fr = w.Add("fr", 202, mmTweak: mm => mm.Relay = Hub());
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump();
        var room = w.Room(la, a.Node)!.RoomId;
        Assert.Equal(room, w.Room(fr, b.Node)!.RoomId);
        var host = w.Servers.Single(s => s.Mm.FedCounters().Committed == 1);
        var start = host.Mm.StartFor(room)!;
        var ga = la.Mm.RelayGrantFor(a.Am, w.Now())!.Grant;
        var gb = fr.Mm.RelayGrantFor(b.Am, w.Now())!.Grant;
        var grants = new[] { ga, gb }.OrderBy(g => Kv(g)["slot"]).ToArray();
        void Register(byte seat, uint seq, double seconds, byte flags)
        {
            var g = grants[seat];
            var hello = RelayWire.Build(RelayWire.Hello, seat, RelayWire.CtrlSlot, SessionOf(g), seq, new[] { flags }, KeyOf(g));
            Assert.Single(host.Mm.Relay!.Handle(hello, new IPEndPoint(IPAddress.Loopback, 9000 + seat), start.At + seconds));
        }
        Register(0, 1, 1, 0);
        Register(1, 1, 2, 0);
        Register(1, 2, 3, RelayWire.StartReport | RelayWire.StartTx | RelayWire.StartRx);
        Register(0, 2, 4, RelayWire.StartReport | RelayWire.StartTx | RelayWire.StartRx);
        w.Offset += 5;
        Assert.True(la.Mm.NoteRoomDrop(room, Array.Empty<string>(), Matchmaker.SeatPilotKey(room, a.Am), w.Now()));
        await w.Pump(2);
        w.Offset += 65;
        await w.Pump(2);
        foreach (var server in w.Servers)
        {
            var line = Assert.Single(server.Log, l => l.StartsWith("ROOM-START "));
            Assert.Contains("relay=exported mode=forward grant=adopted@", line);
            Assert.Contains($"source={(server == la ? "local" : "peer")} cause=report named=0", line);
            Assert.DoesNotContain("fetch=-", line);
            Assert.DoesNotContain(room.ToString(), line);
            Assert.DoesNotContain(Kv(ga)["key"], line);
            Assert.DoesNotContain("203.0.", line);
            Assert.DoesNotContain("peerFetch=-", line);
            Assert.Contains("reg=1000/2000", line);
            Assert.Contains("rx=4000/3000 bothRx=4000", line);
        }
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("default")]
    [InlineData("old-hook")]
    [InlineData("one-read")]
    [InlineData("forwarded")]
    [InlineData("gap")]
    [InlineData("not-waiting")]
    [InlineData("no-adoption")]
    [InlineData("no-home")]
    [InlineData("home-disabled")]
    [InlineData("ended")]
    public void StartSignal_RequiresContinuousTwoSidedEvidenceAndNoForwarding(string scenario)
    {
        var h = new RelayHub(Secret, new IPEndPoint(IPAddress.Loopback, 28093))
            { OneOnOneStartFail = scenario != "default", ForwardData = true };
        var start = new OneOnOneStart(10, true, "peer", "offer");
        start.Commit(10);
        start.Fetch(10);
        if (scenario != "no-home") start.ReceiveUpdate(new JsonObject { ["fetch"] = 5, ["enabled"] = scenario != "home-disabled" });
        if (scenario != "no-adoption") start.Adoption("adopted", 10);
        Assert.True(h.EnsureHosted(77, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2") }, 10, start));
        var grants = new[] { h.GrantText(77, 11, 10)!, h.GrantText(77, 12, 10)! };
        for (uint i = 1; i <= 13; ++i)
            for (byte seat = 0; seat < 2; seat++)
            {
                if (scenario == "ended" && i == 9 && seat == 0) start.End(10 + i);
                var g = grants[seat];
                var ep = new IPEndPoint(IPAddress.Loopback, 9000 + seat);
                byte flags = RelayWire.StartReport | RelayWire.StartTx | RelayWire.StartWaiting;
                if (seat == 1)
                {
                    if (scenario == "gap" && i == 9) continue;
                    if (scenario == "old-hook") flags = RelayWire.FlagCanPunch;
                    if (scenario == "one-read" && i == 5) flags |= RelayWire.StartRx;
                    if (scenario == "not-waiting") flags = RelayWire.StartReport | RelayWire.StartTx;
                    if (scenario == "forwarded" && i == 5)
                        Assert.Single(h.Handle(RelayWire.Build(RelayWire.Data, 1, 0, SessionOf(g), i * 2 - 1, new byte[] { 1 }, KeyOf(g)), ep, 10 + i));
                }
                var pkt = RelayWire.Build(RelayWire.KeepAlive, seat, RelayWire.CtrlSlot, SessionOf(g), 2 * i, new[] { flags }, KeyOf(g));
                var ack = Assert.Single(h.Handle(pkt, ep, 10 + i)).Data;
                var fail = (ack[RelayWire.Header + 4] & RelayWire.StartFail) != 0;
                Assert.Equal(scenario == "enabled" && i >= 12, fail);
                if (fail) Assert.Equal(2 * i, BinaryPrimitives.ReadUInt32BigEndian(ack.AsSpan(RelayWire.Header + 11)));
            }
        if (scenario == "default") Assert.Contains("candidate=12000 signal=-", start.Summary());
    }

    [Fact]
    public async Task CrossServerRoom_AHomeWithoutRelay_PlaysDirect()
    {
        var w = new FedWorld();
        var la = w.Add("la", 101, mmTweak: mm => mm.Relay = Hub(port: 1001));
        var fr = w.Add("fr", 202);   // older server / relay off: no fed-relay-v1
        w.Start();
        var a = w.Enter(la, OneOnOne, Wired());
        var b = w.Enter(fr, OneOnOne, Wired());
        await w.Pump(4);
        Assert.NotNull(w.Room(la, a.Node)); Assert.NotNull(w.Room(fr, b.Node));
        Assert.Null(la.Mm.RelayGrantFor(a.Am, w.Now()));
        Assert.Null(fr.Mm.RelayGrantFor(b.Am, w.Now()));
        w.Offset += 66;
        await w.Pump(2);
        foreach (var s in w.Servers)
            Assert.Contains(s.Log, l => l.StartsWith("ROOM-START ") && l.Contains("relay=unsupported-home") && l.Contains("grant=absent"));
    }

    // ---------------- bench hook ----------------

    private static Request.EntryMatching Entry(uint node, uint apply)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = $"PCB{node}", LocId = "JPN0JPN1", PrefCode = 1, GlobalIpaddress = $"203.0.113.{node % 250}",
            LocalIpaddress = $"192.168.1.{node % 250}", LocalPort = 48000, GlobalPort = 48000,
            NatMappingType = NatMappingType.NmEndpointIndependent, NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "Y" });
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = c, MatchingTimeout = 150, SeqNum = 1, CreateRoomFlag = 1,
            Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 106547, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 4, parameter = 3 });
        return e;
    }

    private static int BenchAddsAfterThreeFailedRooms(Func<uint, uint, bool>? relayed)
    {
        var log = new List<string>();
        var mm = new Matchmaker(fillAfter: 3, allowPartial: true, softWait: 15, seed: 1)
        {
            StaleAfter = 1e6, MaxFillWait = 3, InStoreFillAfter = 3, InStoreMaxFillWait = 3, NoCpuPartner = true, RoomEndLog = true,
            BenchSeconds = 600, BenchStrikes = 3, BenchWindowSeconds = 1800, RoomFailSeconds = 60, Log = log.Add, RelayedInRoom = relayed,
        };
        const uint X = 1001;
        var others = new[] { new uint[] { 1002, 1003, 1004 }, new uint[] { 1002, 1005, 1006 }, new uint[] { 1003, 1005, 1007 } };
        var apply = new Dictionary<uint, uint>();
        uint Apply(uint n) => apply[n] = apply.GetValueOrDefault(n) + 1;
        double t = 100;
        foreach (var o in others)
        {
            var nodes = new[] { X }.Concat(o).ToArray();
            t += 100;
            foreach (var n in new uint[] { X, 1002, 1003, 1004, 1005, 1006, 1007 }) mm.Cancel(n, t);
            foreach (var n in nodes) Assert.Equal(ErrorCode.Success, mm.Entry(Entry(n, Apply(n)), t));
            Assert.NotNull(mm.Check(nodes[0], t + 0.5).Room);
            foreach (var n in nodes) mm.Check(n, t + 1);
            t += 35;
            mm.Entry(Entry(nodes[0], Apply(nodes[0])), t);
            mm.Entry(Entry(nodes[1], Apply(nodes[1])), t + 1);
        }
        return log.Count(l => l.StartsWith("BENCH add "));
    }

    [Fact]
    public void Bench_IgnoresShortRoomsOfACabThatWasRelayed()
    {
        Assert.Equal(1, BenchAddsAfterThreeFailedRooms(null));                         // as before: the common cab is benched
        Assert.Equal(0, BenchAddsAfterThreeFailedRooms((_, node) => node == 1001));    // its traffic was relayed: not its failure
    }

    // ---------------- hole punch ----------------

    [Theory]
    [InlineData("drop")]
    [InlineData("report")]
    [InlineData("end")]
    [InlineData("drop-played")]
    public void Logical_room_end_emits_a_checkpoint_without_waiting_for_relay_expiry(string ending)
    {
        var relayLog = new List<string>();
        var hub = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { Log = relayLog.Add };
        var mm = new Matchmaker(3, false, 0, 1) { Relay = hub, StaleAfter = 1e6 };
        var a = Entry(1001, 1); a.World.WorldId = OneOnOne;
        var b = Entry(1002, 1); b.World.WorldId = OneOnOne;
        mm.Entry(a, 100); mm.Entry(b, 100);
        var room = mm.Check(1001, 101).Room!;
        Assert.Equal(room.RoomId, mm.Check(1002, 101).Room!.RoomId);
        var pk = Matchmaker.SeatPilotKey(room.RoomId, 1001);
        if (ending == "drop" || ending == "drop-played")
        {
            Assert.True(mm.NoteRoomDrop(room.RoomId, Array.Empty<string>(), pk, 110));
            Assert.True(mm.NoteRoomDrop(room.RoomId, Array.Empty<string>(), pk, 111));
            if (ending == "drop-played")
                Assert.True(mm.NoteRoomReport(room.RoomId, pk, new JsonObject { ["pk"] = pk, ["win"] = true }, 112));
        }
        else if (ending == "report")
        {
            var report = new JsonObject { ["pk"] = pk, ["win"] = true };
            Assert.True(mm.NoteRoomReport(room.RoomId, pk, report, 110));
            Assert.True(mm.NoteRoomReport(room.RoomId, pk, report, 111));
        }
        else
        {
            mm.Cancel(1001, 110);
            mm.Cancel(1002, 111);
        }
        var checkpoints = relayLog.Where(l => l.StartsWith("RELAY checkpoint")).ToArray();
        Assert.Equal(ending is "end" or "drop-played" ? 2 : 1, checkpoints.Length);
        Assert.Contains($"reason={(ending is "report" or "drop-played" ? "played" : ending == "drop" ? "drop" : "ended")} ",
            checkpoints[^1]);
        if (ending is "end" or "drop-played") Assert.Contains("reason=drop ", checkpoints[0]);
        Assert.DoesNotContain(relayLog, l => l.StartsWith("RELAY end"));
        Assert.Equal(1, hub.SessionCount);
        Assert.NotNull(hub.GrantText(room.RoomId, 1001, 112));
        hub.Sweep(2000);
        Assert.Single(relayLog, l => l.StartsWith("RELAY end"));
    }

    [Fact]
    public void GoPad_MatchesTheHook()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var hdr = Enumerable.Range(0, 16).Select(i => (byte)(0x40 + i)).ToArray();
        Assert.Equal("b03136661366ab7cfd8979ec649167cf", Convert.ToHexString(RelayWire.GoPad(key, hdr)).ToLowerInvariant());   // printed by the hook's go_pad
    }

    [Fact]
    public void PortStep_FromTheMainAndProbePorts()
    {
        IPEndPoint E(string ip, int port) => new(IPAddress.Parse(ip), port);
        Assert.Equal(0, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.1", 50000)));   // keeps its port
        Assert.Equal(1, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.1", 50001)));
        Assert.Equal(1, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.1", 50003)));   // small: other traffic in between
        Assert.Equal(-1, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.1", 49998)));
        Assert.Equal(8, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.1", 50008)));
        Assert.Equal(0, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.1", 61234)));   // random: no guessing
        Assert.Equal(0, RelayHub.PortStep(E("203.0.113.1", 50000), E("203.0.113.9", 50001)));   // another outside address
        Assert.Equal(0, RelayHub.PortStep(E("203.0.113.1", 50000), null));
    }

    private static (RelayHub H, ulong S, byte[] K0, byte[] K1) PunchRoom(bool punch = true)
    {
        var h = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093)) { ProbePort = 28094, PunchEnabled = punch };
        Assert.True(h.EnsureHosted(77, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "203.0.113.2") }, 10));
        var g0 = h.GrantText(77, 11, 10)!; var g1 = h.GrantText(77, 12, 10)!;
        return (h, SessionOf(g0), KeyOf(g0), KeyOf(g1));
    }

    [Fact]
    public void Punch_RelayAnswersWithFlags_ProbeGivesTheStep_AndOneGoReachesBothCabs()
    {
        var (h, s, k0, k1) = PunchRoom();
        var ep0 = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 50000);
        var ep1 = new IPEndPoint(IPAddress.Parse("203.0.113.2"), 31002);
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, new byte[] { 1 }, k0), ep0, 11);
        var ack = Assert.Single(h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, new byte[] { 1 }, k1), ep1, 11));
        var a = ack.Data.AsSpan(RelayWire.Header);
        Assert.Equal(11, ack.Data.Length - RelayWire.Overhead);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(a));       // registered
        Assert.Equal(1, a[4]);                                            // the relay coordinates punches
        Assert.Equal(28094, BinaryPrimitives.ReadUInt16BigEndian(a[5..]));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(a[7..]));   // both can punch
        // seat 1's router changes ports: its probe comes from the next port
        Assert.True(h.HandleProbe(RelayWire.Build(RelayWire.Probe, 1, RelayWire.CtrlSlot, s, 2, default, k1), new IPEndPoint(ep1.Address, 31003), 11.1));
        Assert.False(h.HandleProbe(RelayWire.Build(RelayWire.Probe, 1, RelayWire.CtrlSlot, s, 3, default, k0), new IPEndPoint(ep1.Address, 31009), 11.1));   // wrong key
        var gos = h.Handle(RelayWire.Build(RelayWire.PunchReq, 0, 1, s, 2, default, k0), ep0, 11.2);
        Assert.Equal(2, gos.Count);
        var to0 = gos.Single(g => g.To.Equals(ep0)).Data; var to1 = gos.Single(g => g.To.Equals(ep1)).Data;
        Assert.True(RelayWire.Verify(to0, k0)); Assert.True(RelayWire.Verify(to1, k1));
        Assert.Equal(RelayWire.PunchGo, RelayWire.Parse(to0)!.Value.Type);
        Assert.Equal(RelayWire.GoLength, to0.Length - RelayWire.Overhead);
        byte[] Pair(byte[] d, byte[] k) { var pad = RelayWire.GoPad(k, d); return Enumerable.Range(0, 16).Select(i => (byte)(d[RelayWire.Header + 18 + i] ^ pad[i])).ToArray(); }
        Assert.Equal(Pair(to0, k0), Pair(to1, k1));                       // both cabs get the same pair key
        Assert.NotEqual(Pair(to0, k0), to0.AsSpan(RelayWire.Header + 18, 16).ToArray());   // not in the clear
        var p0 = to0.AsSpan(RelayWire.Header); var p1 = to1.AsSpan(RelayWire.Header);
        Assert.Equal(1, p0[0]);                                           // about seat 1
        Assert.Equal(150, BinaryPrimitives.ReadUInt16BigEndian(p0[2..]));
        Assert.Equal(ep1.Address.GetAddressBytes(), p0.Slice(4, 4).ToArray());
        Assert.Equal(31002, BinaryPrimitives.ReadUInt16BigEndian(p0[8..]));
        Assert.Equal(1, BinaryPrimitives.ReadInt16BigEndian(p0[10..]));    // port step +1
        Assert.Equal(16, p0[12]);                                          // spray
        Assert.Equal(0, p1[0]);
        Assert.Equal(50000, BinaryPrimitives.ReadUInt16BigEndian(p1[8..]));
        Assert.Equal(0, BinaryPrimitives.ReadInt16BigEndian(p1[10..]));    // seat 0: no probe, no guessing
        Assert.Equal(0, p1[12]);
        Assert.Equal(BinaryPrimitives.ReadUInt32BigEndian(p0[14..]), BinaryPrimitives.ReadUInt32BigEndian(p1[14..]));
        // the other cab's request right after: already answered; later tries are answered up to 4 per pair, the fifth is refused
        Assert.Equal(4, RelayHub.MaxPunchesPerPair);
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.PunchReq, 1, 0, s, 4, default, k1), ep1, 11.3));
        Assert.Equal(2, h.Handle(RelayWire.Build(RelayWire.PunchReq, 1, 0, s, 5, default, k1), ep1, 15).Count);
        Assert.Equal(2, h.Handle(RelayWire.Build(RelayWire.PunchReq, 1, 0, s, 6, default, k1), ep1, 20).Count);
        Assert.Equal(2, h.Handle(RelayWire.Build(RelayWire.PunchReq, 1, 0, s, 7, default, k1), ep1, 25).Count);
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.PunchReq, 1, 0, s, 8, default, k1), ep1, 30));
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.PunchReq, 0, 1, s, 9, default, k0), ep0, 40));
    }

    [Fact]
    public void Punch_NeedsBothCabsAndTheRelaySetting()
    {
        var (h, s, k0, k1) = PunchRoom();
        var ep0 = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 50000); var ep1 = new IPEndPoint(IPAddress.Parse("203.0.113.2"), 50000);
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, new byte[] { 1 }, k0), ep0, 11);
        var ack = Assert.Single(h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, default, k1), ep1, 11));   // older hook: no flags
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(ack.Data.AsSpan(RelayWire.Header + 7)));   // only seat 0 can punch
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.PunchReq, 0, 1, s, 2, default, k0), ep0, 11.1));
        var (off, s2, a0, a1) = PunchRoom(punch: false);
        var ack2 = Assert.Single(off.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s2, 1, new byte[] { 1 }, a0), ep0, 11));
        Assert.Equal(0, ack2.Data[RelayWire.Header + 4]);                 // Relay.HolePunch off: cabs go straight to the relay
        off.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s2, 1, new byte[] { 1 }, a1), ep1, 11);
        Assert.Empty(off.Handle(RelayWire.Build(RelayWire.PunchReq, 0, 1, s2, 2, default, a0), ep0, 11.1));
    }

    // ---------------- [2026-12-11] Relay.ForwardData=false: signaling only ----------------

    private static (RelayHub H, ulong S, byte[] K0, byte[] K1) SignalOnlyRoom(bool forward = false, bool predictFirst = true)
    {
        var h = new RelayHub(Secret, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 28093))
            { ProbePort = 28094, PunchEnabled = true, Ipv6Signal = true, ForwardData = forward, PredictFirst = predictFirst };
        // seat 1 is behind carrier-grade NAT: with relay-first prediction on, both seats would be "relay first"
        Assert.True(h.EnsureHosted(77, new[] { M(0, 11, "203.0.113.1"), M(1, 12, "100.72.1.2") }, 10));
        var g0 = h.GrantText(77, 11, 10)!; var g1 = h.GrantText(77, 12, 10)!;
        return (h, SessionOf(g0), KeyOf(g0), KeyOf(g1));
    }

    [Fact]
    public void ForwardDataOff_DropsRelayedGameData_AndNeverCountsItAsRelayed()
    {
        var (h, s, k0, k1) = SignalOnlyRoom();
        var ep0 = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 50000);
        var ep1 = new IPEndPoint(IPAddress.Parse("100.72.1.2"), 50000);
        h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, new byte[] { 1 }, k0), ep0, 11);
        h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, new byte[] { 1 }, k1), ep1, 11);
        var dropped0 = h.Dropped;
        var data = RelayWire.Build(RelayWire.Data, 0, 1, s, 2, Encoding.ASCII.GetBytes("game"), k0);
        Assert.Empty(h.Handle(data, ep0, 11.1));
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Data, 1, 0, s, 2, Encoding.ASCII.GetBytes("game"), k1), ep1, 11.2));
        Assert.Equal(0, h.Forwarded);
        Assert.Equal(dropped0 + 2, h.Dropped);
        Assert.False(h.PairRelayed(77, 11, 12));
        Assert.False(h.WasRelayed(77, 11));
        Assert.NotEqual(true, h.SeatUsesRelay(77, 11, 11.3));
        // the same room with forwarding on (the default) still forwards
        var (on, s2, a0, a1) = SignalOnlyRoom(forward: true);
        Assert.True(on.ForwardData);
        on.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s2, 1, new byte[] { 1 }, a0), ep0, 11);
        on.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s2, 1, new byte[] { 1 }, a1), ep1, 11);
        var fwd = Assert.Single(on.Handle(RelayWire.Build(RelayWire.Data, 0, 1, s2, 2, Encoding.ASCII.GetBytes("game"), a0), ep0, 11.1));
        Assert.Equal(ep1, fwd.To);
        Assert.True(RelayWire.Verify(fwd.Data, a1));
        Assert.Equal(1, on.Forwarded);
        Assert.True(on.PairRelayed(77, 11, 12));
    }

    [Fact]
    public void ForwardDataOff_KeepsHelloPunchProbeIpv6DeadAndBye()
    {
        var (h, s, k0, k1) = SignalOnlyRoom();
        var ep0 = new IPEndPoint(IPAddress.Parse("203.0.113.1"), 50000);
        var ep1 = new IPEndPoint(IPAddress.Parse("100.72.1.2"), 31002);
        static byte[] Hello6(byte[] addr, ushort port)
        {
            var p = new byte[RelayWire.Hello6Length];
            p[0] = RelayWire.FlagCanPunch | RelayWire.FlagHasV6;
            addr.CopyTo(p, 1);
            BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(17), port);
            return p;
        }
        var a0 = IPAddress.Parse("2a00:1::10").GetAddressBytes(); var a1 = IPAddress.Parse("2600:1::20").GetAddressBytes();
        Assert.Single(h.Handle(RelayWire.Build(RelayWire.Hello, 0, RelayWire.CtrlSlot, s, 1, Hello6(a0, 48001), k0), ep0, 11));
        var hello1 = h.Handle(RelayWire.Build(RelayWire.Hello, 1, RelayWire.CtrlSlot, s, 1, Hello6(a1, 48002), k1), ep1, 11);
        // HELLO_ACK advertises punches and the probe port, plus the IPv6 candidates of the other seat
        var ack = hello1.Single(x => RelayWire.Parse(x.Data)!.Value.Type == RelayWire.HelloAck);
        var a = ack.Data.AsSpan(RelayWire.Header);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(a));
        Assert.Equal(1, a[4]);
        Assert.Equal(28094, BinaryPrimitives.ReadUInt16BigEndian(a[5..]));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(a[7..]));
        var v6 = hello1.Where(x => RelayWire.Parse(x.Data)!.Value.Type == RelayWire.V6Go).ToList();
        Assert.NotEmpty(v6);
        Assert.Contains(v6, x => x.To.Equals(ep1) && RelayWire.Verify(x.Data, k1));
        Assert.Contains(v6, x => x.To.Equals(ep0) && RelayWire.Verify(x.Data, k0));
        // KEEPALIVE answered
        Assert.Contains(h.Handle(RelayWire.Build(RelayWire.KeepAlive, 0, RelayWire.CtrlSlot, s, 2, Hello6(a0, 48001), k0), ep0, 11.1),
            x => RelayWire.Parse(x.Data)!.Value.Type == RelayWire.KeepAlive);
        // probe recorded
        Assert.True(h.HandleProbe(RelayWire.Build(RelayWire.Probe, 1, RelayWire.CtrlSlot, s, 2, default, k1), new IPEndPoint(ep1.Address, 31003), 11.1));
        // punch request: one go to each cab
        var gos = h.Handle(RelayWire.Build(RelayWire.PunchReq, 0, 1, s, 3, default, k0), ep0, 11.2);
        Assert.Equal(2, gos.Count);
        Assert.All(gos, g => Assert.Equal(RelayWire.PunchGo, RelayWire.Parse(g.Data)!.Value.Type));
        Assert.Contains(gos, g => g.To.Equals(ep0)); Assert.Contains(gos, g => g.To.Equals(ep1));
        // dead-room report: answered, and handed to the matchmaker
        RelayDeadReport? got = null;
        h.DeadSeats = rep => got = rep;
        var dp = new byte[RelayWire.DeadLength];
        BinaryPrimitives.WriteUInt32BigEndian(dp, 1u << 1);
        dp[4] = RelayWire.DeadWentSilent;
        var deadAck = Assert.Single(h.Handle(RelayWire.Build(RelayWire.Dead, 0, RelayWire.CtrlSlot, s, 4, dp, k0), ep0, 11.3));
        Assert.Equal(RelayWire.Dead, RelayWire.Parse(deadAck.Data)!.Value.Type);
        Assert.NotNull(got);
        Assert.Equal(77u, got!.RoomId);
        Assert.Equal(new[] { (1, 1) }, got.Dead.ToArray());
        // BYE
        Assert.Empty(h.Handle(RelayWire.Build(RelayWire.Bye, 1, RelayWire.CtrlSlot, s, 3, default, k1), ep1, 11.4));
        Assert.Equal(0, h.Forwarded);
    }

    [Fact]
    public void ForwardData_DefaultsOff()
    {
        Assert.False(new RelayHub(Secret, null).ForwardData); // [2026-12-17] game-packet relaying off by default
    }
}
