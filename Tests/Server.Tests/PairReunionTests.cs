using Microsoft.Extensions.Configuration;
using nue.protocol.mms;
using ServerInfinite.Handlers.Match;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;
using Xunit;

namespace Server.Tests;

public sealed class PairReunionTests
{
    private static Request.EntryMatching Entry(uint node, uint apply = 1, uint partner = 0, bool cpu = false)
    {
        Client Cab(uint id, bool human) => new()
        {
            NodeId = id, PcbSerial = human ? $"synthetic-{id}" : Matchmaker.NpcSerial, LocId = "synthetic",
            GlobalIpaddress = "192.0.2.10",
            Properties = { new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" } },
        };
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cab(node, true), Myplayer = new Player { BanapassportAmId = node },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = 23 }, MatchingTimeout = 150,
        };
        if (partner != 0 || cpu)
            e.Groups.Add(new Request.EntryMatching.Group
            {
                Client = Cab(cpu ? node + 500 : partner, !cpu),
                Player = new Player { BanapassportAmId = cpu ? 0 : partner },
            });
        return e;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundOptInControlsReunion_AndHandlerSerializesBothPollersOwnApply(bool enabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OnlineMatching:PairReunionEnabled"] = enabled.ToString(),
            ["OnlineMatching:PairReunionWindowSeconds"] = "15",
        }).Build();
        var cfg = new CardServerConfig();
        configuration.Bind(cfg);
        var opt = cfg.OnlineMatching;
        Assert.Equal(6, opt.PairReentryHoldSeconds);
        var mm = new Matchmaker(allowPartial: false, seed: 1)
        {
            NoCpuPartner = true, PlaceCpuPartnerTeams = false, CpuPartnerCancelSeconds = 5,
            PairNeverCpu = true, PairPracticeSearch = true, StaleAfter = 10000,
            PairReentryHoldSeconds = opt.PairReentryHoldSeconds,
            PairReunionEnabled = opt.PairReunionEnabled, PairReunionWindowSeconds = opt.PairReunionWindowSeconds,
        };
        var now = System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        mm.Entry(Entry(101, partner: 103), now - 100);
        mm.Entry(Entry(111), now - 99);
        mm.Entry(Entry(113), now - 99);
        Assert.NotNull(mm.Check(101, now - 98).Room);
        mm.Entry(Entry(101, 2, cpu: true), now - 9);
        Assert.Equal(enabled ? ErrorCode.Success : ErrorCode.MatchCanceled, mm.Check(101, now - 1).Code);
        mm.Entry(Entry(103, 17, cpu: true), now);
        mm.Entry(Entry(121), now);
        mm.Entry(Entry(123), now);
        var handler = new CheckMatchingCommandHandler(mm);
        async Task<Response> Check(uint node) => ProtoBuf.Serializer.DeepClone(await handler.Handle(
            new CheckMatchingCommand(new Request
            {
                Type = MethodType.CheckMatching, RequestId = "synthetic", check_matching = new Request.CheckMatching { NodeId = node },
            }), CancellationToken.None));
        var a = await Check(101);
        var b = await Check(103);
        if (!enabled)
        {
            Assert.Empty(a.check_matching.Clients);
            Assert.Empty(b.check_matching.Clients);
            return;
        }
        Assert.Equal(ErrorCode.Success, a.Code);
        Assert.Equal(ErrorCode.Success, b.Code);
        Assert.NotEqual(0u, a.check_matching.RoomId);
        Assert.Equal(a.check_matching.RoomId, b.check_matching.RoomId);
        Assert.Equal(2u, a.check_matching.ApplyId);
        Assert.Equal(17u, b.check_matching.ApplyId);
        Assert.Equal(4, a.check_matching.Clients.Count);
        Assert.All(a.check_matching.Clients, c => Assert.True(Matchmaker.Unit.IsHuman(c.Client)));
        Assert.Equal(a.check_matching.Clients.Select(c => (c.GroupId, c.Client.NodeId)),
            b.check_matching.Clients.Select(c => (c.GroupId, c.Client.NodeId)));
    }

    [Fact]
    public void AbsentExperimentalKeys_PreserveLegacyDefaults()
    {
        var cfg = new CardServerConfig();
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build().Bind(cfg);
        Assert.False(cfg.OnlineMatching.PairReunionEnabled);
        Assert.Equal(15, cfg.OnlineMatching.PairReunionWindowSeconds);
        Assert.Equal(6, cfg.OnlineMatching.PairReentryHoldSeconds);
    }
}
