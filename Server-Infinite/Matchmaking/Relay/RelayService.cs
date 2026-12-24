using System.Net;
using System.Net.Sockets;
using ServerInfinite.Models.Config;

namespace ServerInfinite.RelayFallback;

using ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-09 relay fallback] The relay's UDP socket (Relay.Port). Every datagram goes through <see cref="RelayHub.Handle"/>;
/// only datagrams for a live session, signed with that seat's key, are ever answered or forwarded, so the port can't be
/// used to reach anyone outside a room. Logs carry room ids and counts only.
/// </summary>
public sealed class RelayService : BackgroundService
{
    private readonly RelayHub? _hub;
    private readonly RelayConfigurations _cfg;
    private readonly ILogger<RelayService> _log;

    public RelayService(RelayHub? hub, RelayConfigurations cfg, ILogger<RelayService> log) { _hub = hub; _cfg = cfg; _log = log; }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>The relay secret: read from <paramref name="path"/>, or 32 random bytes written there on first run
    /// (owner-only on Linux). A missing or unwritable file still works with a per-run secret.</summary>
    public static byte[] LoadSecret(string path, Action<string>? warn = null)
    {
        try
        {
            if (File.Exists(path) && File.ReadAllBytes(path) is { Length: >= 32 } have) return have;
            var s = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, s);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return s;
        }
        catch (Exception e)
        {
            warn?.Invoke($"Relay: secret file not usable ({e.GetType().Name}); using a secret for this run only");
            return System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        }
    }

    /// <summary>The address cabs send relay traffic to: Relay.PublicIp, else OnlineMatching.StunHost (IPv4 literals only).</summary>
    public static IPEndPoint? PublicEndpoint(RelayConfigurations r, OnlineMatchingConfigurations mm)
    {
        foreach (var s in new[] { r.PublicIp, mm.StunHost })
            if (IPAddress.TryParse(s?.Trim(), out var a) && a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any) && r.Port is > 0 and < 65536)
                return new IPEndPoint(a, r.Port);
        return null;
    }

    /// <summary>The relay of this matchmaker from config, or null when Relay.Enabled is false.</summary>
    public static RelayHub? Create(CardServerConfig cfg, string contentRoot, Action<string>? log, Action<string>? warn)
    {
        var r = cfg.Relay;
        if (!r.Enabled) return null;
        var path = Path.IsPathRooted(r.SecretFile) ? r.SecretFile : Path.Combine(contentRoot, string.IsNullOrWhiteSpace(r.SecretFile) ? "relay-secret.bin" : r.SecretFile);
        return new RelayHub(LoadSecret(path, warn), PublicEndpoint(r, cfg.OnlineMatching))
        {
            MaxSessions = Math.Max(16, r.MaxSessions), SessionMaxSeconds = Math.Clamp(r.SessionMaxSeconds, 120, 7200),
            PacketsPerSecondPerLeg = Math.Max(30, r.PacketsPerSecondPerLeg), BytesPerSecondPerLeg = Math.Max(8192, r.BytesPerSecondPerLeg),
            ForwardData = r.ForwardData,
            OneOnOneStartFail = r.OneOnOneStartFail,
            // signaling only: seats are never told to start on the relay before trying direct / hole punch
            PredictFirst = r.ForwardData && r.RelayFirstPrediction, Log = r.LogSessions ? log : null,
            PunchEnabled = r.HolePunch, ProbePort = r.HolePunch && r.ProbePort is > 0 and < 65536 && r.ProbePort != r.Port ? r.ProbePort : 0,
            SprayPorts = Math.Clamp(r.PunchSprayPorts, 0, 32), PunchDelayMs = Math.Clamp(r.PunchDelayMs, 50, 600),
            Ipv6Signal = r.Ipv6Signal,
        };
    }

    private UdpClient? Bind(int port, out string error)
    {
        error = "";
        try
        {
            var bind = IPAddress.TryParse(_cfg.BindIp?.Trim(), out var b) ? b : IPAddress.Any;
            var s = new UdpClient(AddressFamily.InterNetwork);
            if (OperatingSystem.IsWindows())
            {
                const int SIO_UDP_CONNRESET = -1744830452;   // ignore ICMP port-unreachable resets
                s.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
            }
            s.Client.Bind(new IPEndPoint(bind, port));
            return s;
        }
        catch (Exception e) { error = e.Message; return null; }
    }

    /// <summary>The probe port only records where a cab's probe came from (see <see cref="RelayHub.HandleProbe"/>).</summary>
    private async Task ProbeLoop(UdpClient sock, CancellationToken ct)
    {
        using (sock)
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await sock.ReceiveAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { continue; }
                try { _hub!.HandleProbe(r.Buffer, r.RemoteEndPoint, Now()); }
                catch (Exception e) { _log.LogDebug("Relay: bad probe ({Error})", e.GetType().Name); }
            }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_hub is null || !_cfg.Enabled) return;
        if (!_hub.CanHost)
            _log.LogWarning("Relay: no public IPv4 address (set Relay.PublicIp or OnlineMatching.StunHost to an IP); rooms here play direct only");
        var sock = Bind(_cfg.Port, out var err);
        if (sock is null)
        {
            _log.LogError("Relay: could not bind UDP {Port}: {Error}; rooms here play direct only", _cfg.Port, err);
            return;
        }
        _log.LogInformation("Relay on UDP {Port} (open it for UDP in the firewall; without it every pair plays direct)", _cfg.Port);
        if (!_hub.ForwardData)
            _log.LogInformation("Relay signaling only (Relay.ForwardData=false): hole punching, probing, IPv6 candidates and dead-room reports stay on; relayed game traffic is dropped (forward=off)");
        if (_hub.ProbePort > 0)
        {
            var probe = Bind(_hub.ProbePort, out var perr);
            if (probe is null) _log.LogWarning("Relay: could not bind the probe port UDP {Port}: {Error}; hole punches go without port guessing", _hub.ProbePort, perr);
            else
            {
                _log.LogInformation("Relay probe port UDP {Port} (open it for UDP too; it never answers)", _hub.ProbePort);
                _ = Task.Run(() => ProbeLoop(probe, ct), ct);
            }
        }
        var sweepAt = Now() + 30;
        using (sock)
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await sock.ReceiveAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { continue; }
                var now = Now();
                List<(byte[] Data, IPEndPoint To)> outQ;
                try { outQ = _hub.Handle(r.Buffer, r.RemoteEndPoint, now); }
                catch (Exception e) { _log.LogDebug("Relay: bad datagram ({Error})", e.GetType().Name); continue; }
                foreach (var (data, to) in outQ)
                    try { sock.Send(data, data.Length, to); } catch (SocketException) { }
                if (now >= sweepAt) { _hub.Sweep(now); sweepAt = now + 30; }
            }
        }
    }
}
