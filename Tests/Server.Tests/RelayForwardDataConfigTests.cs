using ServerInfinite.Operator;
using ServerInfinite.Models.Config;
using ServerInfinite.RelayFallback;
using Xunit;

namespace Server.Tests;

// [2026-12-11] Relay.ForwardData: signaling only (hole punch, probe, IPv6, dead-room reports) without relaying game traffic.
public class RelayForwardDataConfigTests
{
    private static RelayHub? Create(RelayConfigurations relay)
    {
        var cfg = new CardServerConfig { Relay = relay };
        return RelayService.Create(cfg, Path.Combine(Path.GetTempPath(), "exvs2-relay-fwd-" + Guid.NewGuid().ToString("N")), null, null);
    }

    [Fact]
    public void Defaults_ForwardDataOff_SignalingOnly()
    {
        // [2026-12-17] game-packet relaying is off unless server.json turns it on
        Assert.False(new RelayConfigurations().ForwardData);
        var h = Create(new RelayConfigurations { PublicIp = "198.51.100.1" })!;
        Assert.False(h.ForwardData);
        Assert.False(h.PredictFirst); // relay-first prediction follows ForwardData
        Assert.True(h.PunchEnabled); // signaling stays on
    }

    [Fact]
    public void ShippedServerJson_WithoutRelayForwardData_BindsToOff()
    {
        var shipped = Path.Combine(ServerJsonStoreTests.RepoRoot(), "Server-Infinite", "Configurations", "server.json");
        var text = File.ReadAllText(shipped);
        Assert.DoesNotContain("\"ForwardData\": true", text);
        Assert.False(ServerJsonStore.Bind(text.TrimStart('\uFEFF'))!.Relay.ForwardData);
    }

    [Fact]
    public void ForwardDataOff_KeepsSignaling_AndTurnsOffRelayFirst()
    {
        var h = Create(new RelayConfigurations { PublicIp = "198.51.100.1", ForwardData = false, RelayFirstPrediction = true, HolePunch = true, ProbePort = 28094, Ipv6Signal = true })!;
        Assert.NotNull(h);
        Assert.False(h.ForwardData);
        Assert.False(h.PredictFirst);
        Assert.True(h.PunchEnabled);
        Assert.Equal(28094, h.ProbePort);
        Assert.True(h.Ipv6Signal);
        Assert.True(h.CanHost);
    }

    [Fact]
    public void StartFailure_RequiresExplicitOptInAndDoesNotEnableForwarding()
    {
        Assert.False(Create(new RelayConfigurations())!.OneOnOneStartFail);
        var hub = Create(new RelayConfigurations { OneOnOneStartFail = true })!;
        Assert.True(hub.OneOnOneStartFail);
        Assert.False(hub.ForwardData);
    }

    [Fact]
    public void RelayDisabled_StillMeansNoHub()
    {
        Assert.Null(Create(new RelayConfigurations { Enabled = false, ForwardData = false }));
    }
}
