namespace ServerInfinite.Models.Config;

/// <summary>
/// [2026-12-09 relay fallback] Per-room UDP relay inside the matchmaker (docs/RELAY-FALLBACK.md). A cab whose hook and
/// Client support it registers with the relay; a pair of cabs that can't reach each other directly (CGNAT, strict NAT)
/// sends its game traffic through it, every other pair stays direct. Cabs and servers without relay support play
/// direct as before. On by default; needs <see cref="Port"/> open for UDP in the firewall (without it nothing is relayed).
/// </summary>
public class RelayConfigurations
{
    public bool Enabled { get; set; } = true;
    /// <summary>Opt-in queued two-human partner transport leases (30s renewals for as long as the queued search lasts, never past
    /// the original room's relay authorization).
    /// Requires the matching Client consumer and a hook enforcing grant expiry on both send and receive.</summary>
    public bool PairTransportEnabled { get; set; } = false;
    /// <summary>UDP port of the relay (one port for every room).</summary>
    public int Port { get; set; } = 28093;
    /// <summary>Address cabs send relay traffic to (an IPv4 literal). Empty = OnlineMatching.StunHost when that is an IPv4
    /// literal; with neither, no grants are handed out (direct play only).</summary>
    public string PublicIp { get; set; } = "";
    /// <summary>Local address to bind. Empty = any.</summary>
    public string BindIp { get; set; } = "";
    /// <summary>File holding the random relay secret (created on first run, relative to the content root).</summary>
    public string SecretFile { get; set; } = "relay-secret.bin";
    /// <summary>[2026-12-11] Forward relayed game traffic (RelayWire.Data) between cabs. false = signaling only: the relay
    /// socket stays open and keeps hole punch coordination, port probing, IPv6 candidate exchange and fast dead-room
    /// reporting running, but every relayed game datagram is dropped, and no seat is told to start on the relay
    /// (relay-first prediction is off, whatever RelayFirstPrediction says). Pairs that can't connect directly or through a
    /// hole punch then fail instead of playing through the relay.</summary>
    public bool ForwardData { get; set; } = false;
    /// <summary>Experimental: signal both waiting hooks after sustained, corroborated 1on1 start silence.</summary>
    public bool OneOnOneStartFail { get; set; } = false;
    /// <summary>Start a pair on the relay at once when it can't connect directly (a seat with no public address or a
    /// carrier-grade NAT address, or both seats behind port-changing NATs). Others start direct and switch only on failure.</summary>
    public bool RelayFirstPrediction { get; set; } = true;
    /// <summary>A room's relay session ends this long after the room formed (s).</summary>
    public int SessionMaxSeconds { get; set; } = 1800;
    public int MaxSessions { get; set; } = 1024;
    /// <summary>Per cab, per peer it relays to, per room: datagrams per second and bytes per second the relay forwards
    /// (a cab that relays to three peers gets three budgets). Control datagrams have a separate small budget.</summary>
    public int PacketsPerSecondPerLeg { get; set; } = 300;
    public int BytesPerSecondPerLeg { get; set; } = 98304;
    /// <summary>Coordinate hole punches for cabs whose hook has HolePunch=1: before a pair goes to the relay, both cabs
    /// get a shared start time and each other's outside address and punch at the same moment. Cabs without it are not affected.</summary>
    public bool HolePunch { get; set; } = true;
    /// <summary>Second UDP port where cabs send one probe, so the relay can see whether a cab's router changes the outside
    /// port per destination and by what step (open it for UDP too). 0 = no probe port (punches still work, without port guessing).</summary>
    public int ProbePort { get; set; } = 28094;
    /// <summary>How many predicted ports a cab tries for a peer whose router changes ports (0-32).</summary>
    public int PunchSprayPorts { get; set; } = 16;
    /// <summary>Both cabs punch this long after the relay's go (ms), so the go reaches both first.</summary>
    public int PunchDelayMs { get; set; } = 150;
    /// <summary>[2026-12-10] Hand IPv6 candidates between cabs of a room whose hooks have Ipv6Direct=1 (over the relay's
    /// own control channel; the server itself needs no IPv6). When both cabs of a pair have working IPv6 they carry the
    /// game straight to each other over it; otherwise nothing changes. Cabs without it are not affected.</summary>
    public bool Ipv6Signal { get; set; } = true;
    /// <summary>One line per relay session when it ends (seats and counts only).</summary>
    public bool LogSessions { get; set; } = true;
}
