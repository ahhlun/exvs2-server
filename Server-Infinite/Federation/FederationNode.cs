// [exvs2-lobbies 2026-11-20 federation F2/F3] Cross-server matchmaking between mutual peers (docs/FEDERATION.md 13).
// Transport-independent: the HTTP controller and the in-process tests both call HandleAsync / TickAsync.
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.Master.Protocol;
using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using ServerInfinite.Models.Config;

namespace ServerInfinite.Federation;

public sealed record FedHttpResult(int Status, byte[] Body, IReadOnlyDictionary<string, string> Headers)
{
    public static FedHttpResult Of(int status, JsonNode body) => new(status, Encoding.UTF8.GetBytes(body.ToJsonString()), new Dictionary<string, string>());
}

/// <summary>How a node reaches a peer (HTTP in production; an in-memory switchboard with latency / faults in tests).</summary>
public interface IFedTransport
{
    Task<FedHttpResult> SendAsync(string baseUrl, string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, int timeoutMs, CancellationToken ct);
}

/// <summary>One configured peer and what we know about it.</summary>
public sealed class FedPeer
{
    public string ServerId = "";
    public string Name = "";
    public string ConfiguredUrl = "";
    public bool Enabled = true;
    public FedDescriptorInfo? Descriptor;
    /// <summary>The operator's configured URL wins (a private link, a VPN); else the endpoint the peer signed into its descriptor.</summary>
    public string Url => ConfiguredUrl.Length > 0 ? ConfiguredUrl : Descriptor?.Endpoint ?? "";
    /// <summary>Last successful request we made to it (it answers us).</summary>
    public double LastOutOk = double.NegativeInfinity;
    /// <summary>Last authenticated request it made to us.</summary>
    public double LastInOk = double.NegativeInfinity;
    public string? LastError;
    public long LastSeqIn;
    public readonly Queue<double> RttSamples = new();
    public double? ReportedRttMs;
    public bool Compatible;
    public string? Incompatible;
    /// <summary>[2026-12-13 auto-pause] The peer runs another server version than we do: <see cref="Compatible"/> is false and nothing is
    /// sent to or accepted from it until its descriptor shows ours again. <see cref="PauseReason"/> says how the versions differ.</summary>
    public bool Paused;
    public string? PauseReason;
    public DateTimeOffset? PausedSince;
    /// <summary>The pause was written to the log (a pause read from the start-up cache is not, so a peer that already updated shows no flip).</summary>
    public bool PauseLogged;
    /// <summary>Last time its descriptor was read successfully (it answers, whether paused or not).</summary>
    public double LastDescriptorOk = double.NegativeInfinity;
    /// <summary>Descriptor fetch backoff (a peer that is down or still on the old build is asked rarely, not every tick).</summary>
    public double NextDescriptorAt;
    /// <summary>[2026-11-26 peer refresh] re-read this peer's descriptor on the next round (it restarted or changed settings).</summary>
    public bool RefetchDescriptor;
    public double NextSeqHintAt;
    public int DescriptorFails;
    /// <summary>[2026-12-08 refusing peer] Ticket pushes that got no signed answer in a row (a peer that has not added us
    /// answers 403, a peer that is down times out). From the third one the peer is asked with backoff, not every tick.</summary>
    public int PushFails;
    /// <summary>[2026-12-08 refusing peer] No ticket push to this peer before this time (0 = every tick).</summary>
    public double NextPushAt;
    public double TokenBucket = 0, TokenAt;
    public int TicketsIn, TicketsOut, Offers, OffersAcked, Commits, Aborts, AuthFailures;
    /// <summary>[2026-11-22 batch] An older peer without /partners and /drop: don't ask again until then.</summary>
    public double PartnersOffUntil;
    /// <summary>An older peer without /bans: don't ask again until then.</summary>
    public double BanOffUntil;
    /// <summary>[2026-12-06 room data] An older peer without /roomdata: don't send again until then.</summary>
    public double RoomDataOffUntil;
    /// <summary>[2026-12-11 room issues] An older peer without /issues: don't send again until then.</summary>
    public double IssuesOffUntil;
    /// <summary>[2026-12-13 room data flood] Outbound room data budget (token bucket) and counters.</summary>
    public double RoomDataTokens = -1, RoomDataTokensAt;
    public long RoomDataOut, RoomDataIn, RoomDataDropped, RoomDataFailed;
    /// <summary>[2026-12-13 master-list peers] Added from a trusted master list (not Federation.Peers): removed again when it leaves the list.</summary>
    public bool Auto;
    /// <summary>[2026-12-13 master-list peers] Listed on a trusted master list at the last good poll (static or auto).</summary>
    public bool OnMasterList;
    /// <summary>[2026-12-13 master-list peers] Auto peer: the host its signed descriptor endpoint must be on (null = not checked).</summary>
    public string? MasterListHost;
    /// <summary>[2026-12-13 master-list peers] Its public matchmaker endpoint on the master list.</summary>
    public string MasterListEndpoint = "";
    public int MissedPolls;
    /// <summary>[2026-12-13 fed sim] When (node clock) it was first missing from a good poll in the current run of misses; null = not missing.</summary>
    public double? MissingSince;
    public double? HopRttMs
    {
        get
        {
            lock (RttSamples) return RttSamples.Count > 0 ? RttSamples.Min() : ReportedRttMs;
        }
    }
}

public sealed class FederationNode
{
    public const string Prefix = "/fed/v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly FederationConfigurations _cfg;
    private readonly Matchmaker _mm;
    private readonly FedKey _key;
    private readonly IFedTransport _transport;
    private readonly Func<double> _clock;
    private readonly Func<DateTimeOffset> _utc;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nonces = new();
    private readonly Dictionary<string, FedPeer> _peers = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, int> _resolveTries = new();
    private readonly ConcurrentDictionary<string, Task> _running = new();
    private long _seq;
    private JsonObject _descriptor;
    private DateTimeOffset _descriptorAt;
    private readonly List<JsonObject> _records = new();

    public string SelfId => _key.ServerId;

    /// <summary>Master-scope bans to send a peer (null = nothing to say). Set by the moderation sync.</summary>
    public Func<string, JsonObject>? BanOffer;
    /// <summary>[master host player list] Inbound signed /operator-players: this server's online players for a peer's operator page.</summary>
    public Func<JsonObject>? OperatorPlayersAnswer { get; set; }

    /// <summary>Inbound signed /bans. Returns the rows to send back.</summary>
    public Func<string, JsonObject, JsonObject>? BanAnswer;
    private double _nextBanAt;
    public int WireBlock { get; }
    public string Version { get; }
    public string GameVersion { get; }
    public bool SharedQueues => _cfg.Enabled && _cfg.SharedQueues;
    /// <summary>Descriptors from the masters (F3 discovery); null = no masters.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<JsonNode>>>? MasterDescriptors { get; set; }
    /// <summary>Test hook: drop this node's outgoing messages to these paths (simulates a peer dying mid-handshake).</summary>
    public Func<string, string, bool>? DropOutgoing { get; set; }
    public IReadOnlyList<JsonObject> Records { get { lock (_records) return _records.ToList(); } }
    public int AuthFailures;

    private FedResultWatch? _watch;
    /// <summary>[2026-11-23 federation trust T0] Signed match log + watch-only result check (null = off). Evidence only.</summary>
    public FedResultWatch? Watch
    {
        get => _watch;
        set
        {
            _watch = value;
            if (value != null) value.HostOfRoom = HostOfRoom;
            // [confirmed leaderboard] rooms this matchmaker makes get a (self-signed) record too when local rooms are watched
            _mm.LocalRoomFormed = value is { WatchLocalRooms: true } ? OnLocalRoom : null;
        }
    }

    /// <summary>[confirmed leaderboard] Turn the local-room watch on or off after the watch was attached.</summary>
    public void WatchLocalRooms(bool on)
    {
        if (_watch is null) return;
        _watch.WatchLocalRooms = on;
        _mm.LocalRoomFormed = on ? OnLocalRoom : null;
    }

    /// <summary>[confirmed leaderboard] Called by the matchmaker (under its lock: only builds and queues) when it made a room
    /// of its own: a record like the cross-server one, scope "local", humans only (CPU seats never claim).</summary>
    private void OnLocalRoom(Matchmaker.LocalRoomInfo r)
    {
        var w = _watch;
        if (w is null || r.Humans.Count == 0) return;
        var sides = new JsonArray();
        foreach (var g in r.Humans.GroupBy(h => h.Team).OrderBy(g => g.Key))
            sides.Add(new JsonObject { ["team"] = g.Key, ["gids"] = new JsonArray(g.Select(x => (JsonNode)JsonValue.Create(x.Am == 0 ? $"{SelfId}/unknown-{x.Node}" : $"{SelfId}/{x.Am}")!).ToArray()) });
        var rec = new JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{SelfId}/L{r.BootId}/{r.RoomId}", ["host"] = SelfId, ["scope"] = "local",
            ["roomId"] = r.RoomId, ["world"] = r.World, ["mode"] = r.WorldName, ["committedAt"] = _utc().ToUnixTimeSeconds(), ["sides"] = sides,
        };
        rec["sig"] = _key.Sign(FedCanonical.Bytes(rec));
        w.OnRecord(rec);
    }

    /// <summary>[T0] Which server hosts a cross-server room: the wire block in its id (see Matchmaker fed room ids).</summary>
    public string? HostOfRoom(uint roomId)
    {
        if (!Matchmaker.IsFedRoomId(roomId)) return null;
        var block = (roomId >> 19) & 0xFFFu;
        if (((uint)Math.Max(0, WireBlock) & 0xFFFu) == block) return SelfId;
        return Peers.FirstOrDefault(p => p.Descriptor is { WireBlock: > 0 } d && ((uint)d.WireBlock & 0xFFFu) == block)?.ServerId;
    }

    /// <summary>[T0] This server's card server saved an online result for one of its cards (watch only; never blocks).</summary>
    public void ResultSaved(uint pilotWire, uint roomId, bool win, string resultHash, LeaderboardRowRef? row = null, IEnumerable<uint>? seen = null) =>
        _watch?.OnLocalResult(pilotWire, roomId, win ? FedOutcome.Win : FedOutcome.Loss, resultHash, "local", row, seen);

    /// <summary>[confirmed leaderboard] This server's card server: the game reported the match as failed for this card
    /// (SaveFailedBattleLogOn: it dropped, or the match broke); its seat still answers, as "abandon".</summary>
    public void ResultAbandoned(uint pilotWire, uint roomId, LeaderboardRowRef? row = null) =>
        _watch?.OnLocalResult(pilotWire, roomId, FedOutcome.Abandon, "", "local", row);

    public FederationNode(FederationConfigurations cfg, Matchmaker mm, FedKey key, IFedTransport transport, int wireBlock,
        string version, string gameVersion, Func<double>? clock = null, Func<DateTimeOffset>? utc = null, Action<string>? log = null)
    {
        _cfg = cfg; _mm = mm; _key = key; _transport = transport; WireBlock = wireBlock; Version = version; GameVersion = gameVersion;
        _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
        _utc = utc ?? (() => DateTimeOffset.UtcNow);
        _log = log;
        _seq = _utc().ToUnixTimeMilliseconds();
        foreach (var p in cfg.Peers.Where(p => p.ServerId.StartsWith("srv1-", StringComparison.Ordinal) && p.ServerId != key.ServerId))
            _peers[p.ServerId] = new FedPeer { ServerId = p.ServerId, Name = p.Name, ConfiguredUrl = p.Url.TrimEnd('/'), Enabled = p.Enabled };
        _descriptor = BuildDescriptor();
        _descriptorAt = _utc();
        _descSeq = (long?)_descriptor["seq"] ?? 0;
        mm.FedEnabled = SharedQueues;
        mm.FedInStore = SharedQueues && cfg.SharedInStore;   // [2026-11-25 in-store federation]
        mm.FedSelfId = SelfId;
        mm.CrossAfterSeconds = cfg.CrossServerAfterSeconds;
        mm.OfferRaceBackoffMinSeconds = cfg.OfferRaceBackoffMinSeconds;   // [2026-12-11 offer race]
        mm.OfferRaceBackoffMaxSeconds = cfg.OfferRaceBackoffMaxSeconds;
        mm.FedRoomBlock = (uint)Math.Max(0, wireBlock);
        mm.FedReserveSeconds = cfg.ReserveSeconds;
        mm.FedTicketTtl = cfg.TicketTtlSeconds;
        mm.MaxCrossPairRttMs = cfg.MaxCrossPairRttMs;
        mm.FedProposalTimeout = (cfg.OfferTimeoutMs + cfg.CommitTimeoutMs) / 1000.0 + 6;
        mm.FedMayHostWith = MayHostWith;
        // [2026-11-23 room federation] a custom room's id carries its home's wire block
        mm.FedRooms = cfg.SharedRooms;
        mm.FedRoomHome = RoomHomePeer;
        mm.FedReach = id => Peer(id) is { } rp && rp.Compatible && _clock() - rp.LastOutOk <= _cfg.PeerDownAfterSeconds;
        mm.FedHopRttMs = h => Peer(h)?.HopRttMs;
        mm.FedPeerBlocks = () => Peers.Where(p => p.Descriptor is { WireBlock: > 0 }).Select(p => p.Descriptor!.WireBlock).ToList();
        // [2026-11-20 current room] server names for the room view ("LA", "France")
        mm.ServerName = id => id.Length == 0 || id == SelfId ? (_cfg.Name.Length > 0 ? _cfg.Name : null)
            : Peer(id) is { } p ? (p.Descriptor?.Name is { Length: > 0 } dn ? dn : p.Name.Length > 0 ? p.Name : null) : null;
    }

    public IReadOnlyList<FedPeer> Peers { get { lock (_gate) return _peers.Values.ToList(); } }

    private bool _friendsCap;
    /// <summary>[2026-12-14 federated friends] Advertise <see cref="FedCaps2.Friends"/> (rebuilds the descriptor).</summary>
    public bool FriendsCap
    {
        get { lock (_gate) return _friendsCap; }
        set
        {
            lock (_gate)
            {
                if (_friendsCap == value) return;
                _friendsCap = value;
                _descriptor = BuildDescriptor(); _descriptorAt = _utc(); _descSeq = (long?)_descriptor["seq"] ?? 0;
            }
        }
    }

    /// <summary>[2026-12-14 federated friends] Handler for signed <c>/fed/v1/friends/{op}</c> calls: (peer id, op, body) -> reply.
    /// Null = friends federation off here (peers get "not found").</summary>
    public Func<string, string, JsonObject, Task<JsonObject>>? FriendsHandler { get; set; }

    /// <summary>[2026-12-14 federated friends] Enabled peers with a verified descriptor that advertise <see cref="FedCaps2.Friends"/>.
    /// A master-list peer counts only with MasterListPeers.ShareFriends; a peer configured in Federation.Peers always counts.</summary>
    public IReadOnlyList<string> FriendPeerIds() =>
        Peers.Where(p => IsFriendPeer(p)).Select(p => p.ServerId).ToList();

    public bool IsFriendPeer(string id) => Peer(id) is { } p && IsFriendPeer(p);

    private bool IsFriendPeer(FedPeer p) =>
        _cfg.Enabled && p.Enabled && p.Descriptor is { } d && d.Caps.Contains(FedCaps2.Friends) &&
        (_cfg.Peers.Any(c => c.ServerId == p.ServerId) || (p.OnMasterList && _cfg.MasterListPeers.Enabled && _cfg.MasterListPeers.ShareFriends));

    /// <summary>[2026-12-14 federated friends] The peer answered one of our calls lately.</summary>
    public bool PeerAnswering(string id) => Peer(id) is { } p && _clock() - p.LastOutOk <= _cfg.PeerDownAfterSeconds;
    private FedPeer? Peer(string id) { lock (_gate) return _peers.TryGetValue(id, out var p) ? p : null; }

    private JsonObject BuildDescriptor()
    {
        var caps = new List<string> { FedCaps2.Sign };
        if (SharedQueues) { caps.Add(FedCaps2.Queues); caps.Add("fed-failed-room-retry-v1"); }
        if (SharedQueues && _cfg.SharedInStore) caps.Add(FedCaps2.InStore);
        if (SharedQueues && _mm.Relay != null) caps.Add(FedCaps2.Relay);   // [2026-12-09 relay fallback]
        if (_cfg.Enabled && _friendsCap) caps.Add(FedCaps2.Friends);   // [2026-12-14 federated friends]
        return FedDescriptor.Build(_key, _utc().ToUnixTimeSeconds(), _utc(), _cfg.PublicUrl.TrimEnd('/'), _cfg.Name, Version, GameVersion,
            WireBlock, caps, SharedQueues);
    }

    /// <summary>[2026-11-26 peer refresh] Unsigned hint on every request and reply: the seq of the sender's current descriptor.
    /// A peer that holds an older one re-reads it (rate limited), so a restart or a settings change is seen in one round, not 30 min.</summary>
    public const string HeaderDescSeq = "X-Fed-Desc-Seq";
    private long _descSeq;
    private string DescSeqText { get { lock (_gate) return _descSeq.ToString(System.Globalization.CultureInfo.InvariantCulture); } }

    /// <summary>[2026-11-26 peer refresh] The peer says its descriptor is newer than ours, or acts in a way ours says it can't: re-read it.</summary>
    private void HintRefetch(FedPeer p, string why)
    {
        var now = _clock();
        lock (_gate)
        {
            if (p.RefetchDescriptor || now < p.NextSeqHintAt) return;
            p.RefetchDescriptor = true;
            p.NextDescriptorAt = 0;
            p.NextSeqHintAt = now + 10;
        }
        _log?.Invoke($"federation: re-reading {(p.Name.Length > 0 ? p.Name : p.ServerId)}'s descriptor ({why})");
    }

    private void NoteDescSeq(FedPeer p, IReadOnlyDictionary<string, string> headers, string where)
    {
        if (p.Descriptor is null || !headers.TryGetValue(HeaderDescSeq, out var v)) return;
        if (!long.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq)) return;
        if (seq > p.Descriptor.Seq) HintRefetch(p, $"newer descriptor in a {where}: seq {p.Descriptor.Seq} -> {seq}");
    }

    public JsonObject Descriptor
    {
        get
        {
            lock (_gate)
            {
                if (_utc() - _descriptorAt > TimeSpan.FromHours(1)) { _descriptor = BuildDescriptor(); _descriptorAt = _utc(); _descSeq = (long?)_descriptor["seq"] ?? 0; }
                return _descriptor;
            }
        }
    }

    /// <summary>First cabinet node id for a server with this wire block when Federation.NodeIdRanges is on (below 2^31).</summary>
    public static uint NodeIdStart(int wireBlock) => 1000u + (uint)(Math.Max(0, wireBlock) % 2000) * 1_000_000u;

    /// <summary>[room federation] The peer whose wire block is in this custom room id, if it is up and compatible now.</summary>
    public string? RoomHomePeer(long roomId)
    {
        var block = ServerInfinite.Matchmaking.CustomRoomStore.BlockOfRoom(roomId);
        if (block == 0 || block == ((uint)Math.Max(0, WireBlock) & 0xFFFu)) return null;
        var p = PeerByBlock(block);
        if (p is null || !p.Compatible) return null;
        return _clock() - p.LastOutOk <= _cfg.PeerDownAfterSeconds ? p.ServerId : null;
    }

    /// <summary>[room federation] The enabled peer with this wire block (low 12 bits), whatever its state.</summary>
    public FedPeer? PeerByBlock(uint block) =>
        block == 0 ? null : Peers.FirstOrDefault(p => p.Enabled && p.Descriptor is { WireBlock: > 0 } d && ((uint)d.WireBlock & 0xFFFu) == block);

    /// <summary>[room federation] Is this peer usable for room calls right now (descriptor known, compatible, answered lately)?</summary>
    public bool PeerUp(string id) => Peer(id) is { } p && p.Enabled && p.Compatible && p.Descriptor != null &&
                                     _clock() - p.LastOutOk <= _cfg.PeerDownAfterSeconds;

    /// <summary>[2026-12-08 cross-match links] Federation ids of the peers that cross-match with this server right now: shared queues on
    /// here and on the peer's descriptor, compatible, and answering our signed calls. Sent to the master in the heartbeat; the master only
    /// counts a link when the peer lists this server too. Ids only.</summary>
    public IReadOnlyList<string> LinkedPeerIds()
    {
        if (!SharedQueues) return Array.Empty<string>();
        var now = _clock();
        return Peers.Where(p => p.Enabled && p.Compatible && p.Descriptor is { SharedQueues: true } && now - p.LastOutOk <= _cfg.PeerDownAfterSeconds)
            .Select(p => p.ServerId).OrderBy(i => i, StringComparer.Ordinal).ToList();
    }

    /// <summary>[room federation] Display name of a peer (descriptor name, else the configured one), or of this server.</summary>
    public string NameOf(string id) => id == SelfId ? (_cfg.Name.Length > 0 ? _cfg.Name : SelfId[..Math.Min(10, SelfId.Length)])
        : Peer(id) is { } p ? (p.Descriptor?.Name is { Length: > 0 } dn ? dn : p.Name.Length > 0 ? p.Name : Short(id)) : Short(id);

    public string SelfName => NameOf(SelfId);

    /// <summary>[room federation] Rooms API for peers (POST /fed/v1/rooms); set by <see cref="FedRooms"/>.</summary>
    public Func<FedPeer, JsonObject, JsonObject>? RoomsHandler { get; set; }

    /// <summary>Lower server id hosts; the other side hosts when the lower one can't reach it (no request from it lately).</summary>
    private bool MayHostWith(string home)
    {
        var p = Peer(home);
        if (p is null || !p.Compatible) return false;
        var now = _clock();
        var reachOut = now - p.LastOutOk <= _cfg.PeerDownAfterSeconds;
        var heardIn = now - p.LastInOk <= _cfg.PeerDownAfterSeconds;
        if (!reachOut) return false;
        return string.CompareOrdinal(SelfId, home) < 0 || !heardIn;
    }

    // ===================== descriptors (F2) and discovery (F3) =====================

    /// <summary>Accept a peer descriptor if it verifies, is pinned in config and is not older than what we have.</summary>
    public bool OfferDescriptor(JsonNode? node, string source)
    {
        if (!FedDescriptor.TryVerify(node, _utc(), out var info, out var err))
        {
            _log?.Invoke($"federation: descriptor from {source} refused: {err}");
            return false;
        }
        var p = Peer(info!.ServerId);
        if (p is null) return false;   // not a peer of ours: listing is not trust
        if (!EndpointHostOk(p, info))
        {
            var why = $"descriptor endpoint is not on the host the master list gives ({source})";
            if (p.LastError != why) _log?.Invoke($"federation: {Short(p.ServerId)}: {why}; refused");
            p.LastError = why;
            return false;
        }
        string? logLine = null;
        var purge = false;
        lock (_gate)
        {
            if (p.Descriptor != null && p.Descriptor.Seq > info.Seq) return false;
            p.Descriptor = info;
            // [2026-12-13 auto-pause] same server version or no peering; judged again on every descriptor, so an update resumes it
            var ver = _cfg.RequireMatchingVersion ? FedVersionGate.Check(Version, info.Version, _cfg.RequireSameBuild) : new FedVersionGate.Verdict(true, null);
            var wasPaused = p.Paused;
            var label = p.Name.Length > 0 ? p.Name : info.Name.Length > 0 ? info.Name : Short(p.ServerId);
            if (!ver.Ok)
            {
                if (!wasPaused) p.PausedSince = _utc();
                if (!(wasPaused && p.PauseReason == ver.Reason) && source != "cache")
                {
                    logLine = $"federation: peering with {label} PAUSED: {ver.Reason}. No tickets, offers or rooms go to or from it until it runs this build; its version is checked every {_cfg.PausedPollSeconds:0.#} s";
                    p.PauseLogged = true;
                }
                purge = !wasPaused;
            }
            else if (wasPaused)
            {
                if (p.PauseLogged) logLine = $"federation: peering with {label} RESUMED: it now runs {FedVersionGate.Parse(info.Version)} (this server runs {FedVersionGate.Parse(Version)})";
                p.PauseLogged = false;
                p.PausedSince = null;
            }
            p.Paused = !ver.Ok;
            p.PauseReason = ver.Reason;
            p.Incompatible = info.WireBlock > 0 && info.WireBlock == WireBlock ? $"same wire block {WireBlock} (OnlineTag.ServerId) as this server"
                : !ver.Ok ? "paused: " + ver.Reason
                : !info.Caps.Contains(FedCaps2.Queues) || !info.SharedQueues ? "no shared queues (old version or opted out)"
                : info.GameVersion.Length > 0 && GameVersion.Length > 0 && info.GameVersion != GameVersion ? $"game version {info.GameVersion}"
                : !_cfg.AllowHttpPeers && info.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "http:// endpoint (AllowHttpPeers is off)"
                : null;
            p.Compatible = p.Incompatible is null;
        }
        if (logLine != null) _log?.Invoke(logLine);
        // [2026-12-13 auto-pause] its tickets here are dropped now (tickets held by an offer in flight finish or time out as usual)
        if (purge) _mm.IngestTickets(p.ServerId, Array.Empty<FedTicketIn>(), _clock(), 0);
        return true;
    }

    private double _nextMasterFetch;

    private double PausedPoll => Math.Max(1, _cfg.PausedPollSeconds);

    /// <summary>[2026-12-08 refusing peer] Longest wait between tries at a peer that refuses or does not answer our calls.</summary>
    public const double RefusingPeerRetrySeconds = 60;

    private async Task RefreshDescriptorsAsync(CancellationToken ct)
    {
        var now = _clock();
        foreach (var p in Peers.Where(p => p.Enabled))
        {
            if (!p.RefetchDescriptor && !p.Paused && p.Descriptor != null && _utc() - p.Descriptor.IssuedAt < TimeSpan.FromMinutes(30) && now - p.LastOutOk < 60) continue;
            if (now < p.NextDescriptorAt) continue;
            if (p.Url.Length == 0) continue;
            string? fail = null;
            var oldBuild = false;
            try
            {
                var r = await _transport.SendAsync(p.Url, "GET", Prefix + "/descriptor", new Dictionary<string, string>(), Array.Empty<byte>(), _cfg.RequestTimeoutMs, ct);
                if (r.Status == 200)
                {
                    JsonNode? node = null;
                    try { node = JsonNode.Parse(r.Body); } catch (JsonException) { }
                    if (node is JsonObject && OfferDescriptor(node, p.Url) && p.Descriptor != null)
                    {
                        p.LastDescriptorOk = now;
                        p.DescriptorFails = 0;
                        // [2026-12-13 fed sim] a descriptor error from before (peer was down, host mismatch) is over: status showed it on a working peer
                        if (p.LastError is { } le && (le.StartsWith("descriptor", StringComparison.Ordinal) || le.StartsWith("no federation descriptor", StringComparison.Ordinal) || le.StartsWith("peer has no federation API", StringComparison.Ordinal))) p.LastError = null;
                        p.RefetchDescriptor = false;
                        // [2026-12-08 refusing peer] the descriptor is public, but a peer that has not added us refuses every
                        // signed call, so LastOutOk never moves and the skip above never applies: without this its
                        // descriptor was fetched again on every tick (beamMag's servers, Dec 8). A hint or a restart still
                        // re-reads it at once (HintRefetch resets NextDescriptorAt).
                        if (p.Paused) p.NextDescriptorAt = now + PausedPoll;   // [2026-12-13 auto-pause] a paused peer is watched closely: its update is seen within one poll
                        else if (now - p.LastOutOk >= 60) p.NextDescriptorAt = now + RefusingPeerRetrySeconds;
                        continue;
                    }
                    // 200 but no descriptor of THIS peer: an old build's web app answering any path, or another server
                    fail = "no federation descriptor at that URL (old version, federation off, or another server)";
                    oldBuild = node is not JsonObject;
                }
                else
                {
                    fail = r.Status == 404 ? "peer has no federation API (old version or federation off)" : $"descriptor HTTP {r.Status}";
                    oldBuild = r.Status == 404;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                fail = "descriptor: " + ex.GetType().Name;
            }
            p.LastError = fail;
            p.DescriptorFails++;
            // 5 s, 10 s, 20 s ... capped at 5 min; an old build is asked again every 5 min (it may get upgraded)
            p.NextDescriptorAt = now + (oldBuild ? 300 : Math.Min(300, 5 * Math.Pow(2, Math.Min(6, p.DescriptorFails - 1))));
            if (p.Paused) p.NextDescriptorAt = now + PausedPoll;   // [2026-12-13 auto-pause] it is restarting to update: ask again soon, never back off to minutes
            if (oldBuild && p.Descriptor is null) { p.Compatible = false; p.Incompatible = fail; }
        }
        if (MasterDescriptors is null || !_cfg.DiscoverViaMasters) return;
        var missing = Peers.Any(p => p.Enabled && (p.Descriptor is null || _utc() - p.Descriptor.IssuedAt > TimeSpan.FromHours(2)) &&
                                     p.Incompatible is null);
        if (!missing || now < _nextMasterFetch) return;
        _nextMasterFetch = now + 30;
        try
        {
            foreach (var d in await MasterDescriptors(ct)) OfferDescriptor(d, "master");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log?.Invoke($"federation: master descriptors: {ex.GetType().Name}"); }
    }

    public JsonObject PeerCache()
    {
        var arr = new JsonArray();
        foreach (var p in Peers.Where(p => p.Descriptor != null)) arr.Add(p.Descriptor!.Raw.DeepClone());
        // [2026-12-13 master-list peers] auto peers survive a restart while every master is down (last known good list)
        var auto = new JsonArray();
        foreach (var p in Peers.Where(p => p.Auto).OrderBy(p => p.ServerId, StringComparer.Ordinal))
            auto.Add(new JsonObject { ["serverId"] = p.ServerId, ["name"] = p.Name, ["host"] = p.MasterListHost, ["endpoint"] = p.MasterListEndpoint });
        return new JsonObject { ["descriptors"] = arr, ["autoPeers"] = auto };
    }

    public void LoadPeerCache(JsonNode? cache)
    {
        if (_cfg.MasterListPeers.Enabled && cache?["autoPeers"] is JsonArray ap)
        {
            var list = new List<MasterListEntry>();
            foreach (var n in ap.OfType<JsonObject>())
                if ((string?)n["serverId"] is { } id && MasterListPeerSync.IsFedId(id))
                    list.Add(new MasterListEntry(id, (string?)n["name"] ?? "", (string?)n["endpoint"] ?? "", (string?)n["host"]));
            ApplyMasterList(list, complete: false, source: "cache");
        }
        if (cache?["descriptors"] is JsonArray a) foreach (var d in a) OfferDescriptor(d?.DeepClone(), "cache");
        // [2026-11-26 peer refresh] the cache is a fallback for start-up: a peer may have restarted or changed settings
        // while we were down, so read every cached peer's descriptor again on the first round
        foreach (var p in Peers.Where(p => p.Descriptor != null)) p.RefetchDescriptor = true;
    }

    // ===================== outgoing signed requests =====================

    private async Task<(bool Ok, JsonNode? Body, string? Error)> CallAsync(FedPeer p, string path, JsonObject body, int timeoutMs, CancellationToken ct)
    {
        if (p.Descriptor is null || p.Url.Length == 0) return (false, null, "no descriptor");
        if (DropOutgoing?.Invoke(p.ServerId, path) == true) return (false, null, "dropped (test)");
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        var ts = _utc().ToUnixTimeSeconds();
        var nonce = FedSigning.NewNonce();
        var headers = new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = SelfId, [FedSigning.HeaderAudience] = p.ServerId,
            [FedSigning.HeaderTimestamp] = ts.ToString(System.Globalization.CultureInfo.InvariantCulture), [FedSigning.HeaderNonce] = nonce,
            [FedSigning.HeaderSignature] = _key.Sign(FedSigning.RequestString("POST", p.ServerId, Prefix + path, ts, nonce, bytes)),
            [HeaderDescSeq] = DescSeqText,
        };
        var t0 = _clock();
        FedHttpResult r;
        try { r = await _transport.SendAsync(p.Url, "POST", Prefix + path, headers, bytes, timeoutMs, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            p.LastError = $"{path}: {ex.GetType().Name}";
            return (false, null, p.LastError);
        }
        var rtt = (_clock() - t0) * 1000;
        // the reply must be signed by the peer for THIS request (nonce), so a man in the middle can't forge acks
        if (!r.Headers.TryGetValue(FedSigning.HeaderSignature, out var rs) ||
            !FedKey.Verify(p.Descriptor.PublicSpki, FedSigning.ReplyString(SelfId, nonce, r.Status, r.Body), rs))
        {
            p.LastError = $"{path}: HTTP {r.Status}, reply not signed by the peer";
            return (false, null, p.LastError);
        }
        p.LastOutOk = _clock();
        NoteDescSeq(p, r.Headers, "reply");
        if (path == "/tickets")
            lock (p.RttSamples) { p.RttSamples.Enqueue(rtt); while (p.RttSamples.Count > 10) p.RttSamples.Dequeue(); }
        JsonNode? node;
        try { node = JsonNode.Parse(r.Body); } catch (JsonException) { return (false, null, "bad json"); }
        // every reply is a JSON object: anything else is treated like a failed call, so callers can index it safely
        if (node is not JsonObject) { p.LastError = $"{path}: HTTP {r.Status}, reply is not a JSON object"; return (false, null, p.LastError); }
        if (r.Status != 200) { p.LastError = $"{path}: HTTP {r.Status} {Str(node["error"])}"; return (false, node, p.LastError); }
        p.LastError = null;
        return (true, node, null);
    }

    // ===================== inbound =====================

    public async Task<FedHttpResult> HandleAsync(string method, string path, IReadOnlyDictionary<string, string> headers, byte[] body, CancellationToken ct = default)
    {
        if (!_cfg.Enabled) return FedHttpResult.Of(404, new JsonObject { ["error"] = "federation off" });
        if (method == "GET" && path == Prefix + "/descriptor") return FedHttpResult.Of(200, Descriptor);
        if (method != "POST" || !path.StartsWith(Prefix + "/", StringComparison.Ordinal)) return FedHttpResult.Of(404, new JsonObject { ["error"] = "not found" });
        string H(string k) => headers.TryGetValue(k, out var v) ? v : "";
        var from = H(FedSigning.HeaderServer);
        var p = Peer(from);
        if (p is null || !p.Enabled) { Interlocked.Increment(ref AuthFailures); return FedHttpResult.Of(403, new JsonObject { ["error"] = "not a peer" }); }
        if (body.Length > FedSigning.MaxBodyBytes) return FedHttpResult.Of(413, new JsonObject { ["error"] = "too large" });
        if (p.Descriptor is null)
        {
            await RefreshDescriptorsAsync(ct);
            if (p.Descriptor is null) return FedHttpResult.Of(401, new JsonObject { ["error"] = "unknown key" });
        }
        var nonce = H(FedSigning.HeaderNonce);
        if (H(FedSigning.HeaderAudience) != SelfId || !long.TryParse(H(FedSigning.HeaderTimestamp), out var ts) || !FedSigning.NonceOk(nonce))
            return Fail(p, 401, "bad headers");
        var now = _utc();
        if (Math.Abs(now.ToUnixTimeSeconds() - ts) > _cfg.MaxClockSkewSeconds) return Fail(p, 401, "clock");
        if (!FedKey.Verify(p.Descriptor.PublicSpki, FedSigning.RequestString(method, SelfId, path, ts, nonce, body), H(FedSigning.HeaderSignature)))
        {
            // the peer may have rotated its key: refresh once and retry
            p.Descriptor = p.Descriptor with { IssuedAt = DateTimeOffset.MinValue };
            return Fail(p, 401, "bad signature");
        }
        if (!UseNonce(from, nonce, now)) return Fail(p, 401, "replay");
        // [2026-11-27 security] the per-peer budget is charged only for requests the peer really signed, so anyone
        // naming a peer's public id can't keep it at 429 (unsigned traffic is limited per source IP by SecurityGuard)
        if (!TakeToken(p)) return FedHttpResult.Of(429, new JsonObject { ["error"] = "slow down" });
        p.LastInOk = _clock();
        p.NextPushAt = 0;   // [2026-12-08 refusing peer] it signs calls to us now, so it has added us: try it on the next round
        NoteDescSeq(p, headers, "request");
        JsonNode? req;
        try { req = JsonNode.Parse(body); } catch (JsonException) { return Signed(p, nonce, 400, new JsonObject { ["error"] = "bad json" }); }
        if (req is not JsonObject o) return Signed(p, nonce, 400, new JsonObject { ["error"] = "bad json" });
        JsonObject reply;
        try
        {
            var sub = path[Prefix.Length..];
            reply = sub.StartsWith("/friends/", StringComparison.Ordinal)
                ? (FriendsHandler is { } fh ? await fh(p.ServerId, sub["/friends/".Length..], o) : new JsonObject { ["error"] = "not found" })   // [2026-12-14 federated friends]
                : sub switch
            {
                "/tickets" => OnTickets(p, o),
                "/offer" => OnOffer(p, o),
                "/commit" => OnCommit(p, o),
                "/abort" => OnAbort(p, o),
                "/status" => OnStatus(p, o),
                "/partners" => OnPartners(p, o),   // [2026-11-22 batch] older peers answer "not found"
                "/drop" => OnDrop(p, o),
                "/issues" => OnIssues(p, o),   // [2026-12-11 room issues] older peers answer "not found"
                "/roomdata" => OnRoomData(p, o),   // [2026-12-06 room data] older peers answer "not found"
                "/profile" => OnProfile(o),   // [2026-11-22 profiles]
                "/claim" => OnClaim(p, o),   // [2026-11-23 T0] older peers answer "not found"
                "/verdict" => OnVerdict(p, o),   // [2026-11-23 confirmed leaderboard] older peers answer "not found"
                "/rooms" => RoomsHandler is { } rh && SharedQueues && _cfg.SharedRooms ? rh(p, o) : new JsonObject { ["error"] = "rooms off" },   // [room federation]
                "/log/head" => OnLogHead(),
                "/log/entries" => OnLogEntries(o),
                "/bans" => BanAnswer?.Invoke(p.ServerId, o) ?? new JsonObject { ["records"] = new JsonArray(), ["relayed"] = new JsonArray() },
                "/operator-players" => OperatorPlayersAnswer?.Invoke() ?? new JsonObject { ["error"] = "not found" },   // [master host player list] older servers answer "not found"
                _ => new JsonObject { ["error"] = "not found" },
            };
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            return Signed(p, nonce, 400, new JsonObject { ["error"] = "malformed: " + ex.GetType().Name });
        }
        return Signed(p, nonce, reply.ContainsKey("error") ? 400 : 200, reply);
    }

    /// <summary>What reading a peer's JSON (wrong types, bad base64 / protobuf, missing keys) can throw.</summary>
    internal static bool IsMalformed(Exception ex) =>
        ex is InvalidOperationException or FormatException or JsonException or ProtoBuf.ProtoException or KeyNotFoundException or ArgumentException or OverflowException;

    /// <summary>A string field of a peer's reply; null when absent or not a string.</summary>
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private FedHttpResult Fail(FedPeer p, int status, string error)
    {
        Interlocked.Increment(ref AuthFailures);
        p.AuthFailures++;
        return FedHttpResult.Of(status, new JsonObject { ["error"] = error });
    }

    private FedHttpResult Signed(FedPeer p, string nonce, int status, JsonObject body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        return new FedHttpResult(status, bytes, new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = SelfId,
            [FedSigning.HeaderSignature] = _key.Sign(FedSigning.ReplyString(p.ServerId, nonce, status, bytes)),
            [HeaderDescSeq] = DescSeqText,
        });
    }

    private bool TakeToken(FedPeer p)
    {
        lock (p)
        {
            var now = _clock();
            var rate = Math.Max(1, _cfg.RequestsPerSecondPerPeer);
            p.TokenBucket = Math.Min(rate * 2, p.TokenBucket + (now - p.TokenAt) * rate);
            if (p.TokenAt == 0) p.TokenBucket = rate * 2;
            p.TokenAt = now;
            if (p.TokenBucket < 1) return false;
            p.TokenBucket -= 1;
            return true;
        }
    }

    private bool UseNonce(string from, string nonce, DateTimeOffset now)
    {
        if (_nonces.Count > 100_000)
            foreach (var kv in _nonces.Where(kv => kv.Value < now)) _nonces.TryRemove(kv.Key, out _);
        return _nonces.TryAdd(from + "\n" + nonce, now.AddSeconds(_cfg.MaxClockSkewSeconds * 2 + 5));
    }

    // ---- tickets (both directions: the reply carries our tickets for the sender) ----

    private JsonObject OnTickets(FedPeer p, JsonObject o)
    {
        var gone = IngestBatch(p, o);
        var reply = SharedQueues && p.Compatible ? BuildBatch(p) : new JsonObject { ["seq"] = Interlocked.Increment(ref _seq), ["tickets"] = new JsonArray(), ["off"] = !SharedQueues };
        // [room federation] the sender's searches for rooms of ours that are closed now: it stops sending them
        if (gone.Count > 0) reply["roomGone"] = new JsonArray(gone.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        return reply;
    }

    private List<string> IngestBatch(FedPeer p, JsonNode? o)
    {
        var gone = new List<string>();
        if (o is null) return gone;
        var seq = (long?)o["seq"] ?? 0;
        if ((double?)o["rttMs"] is double rr && rr is > 0 and < 5000) p.ReportedRttMs = rr;
        if (!SharedQueues || !p.Compatible) return gone;
        lock (p) { if (seq <= p.LastSeqIn) return gone; p.LastSeqIn = seq; }
        if (o["starts"] is JsonArray starts)
            foreach (var update in starts.Take(16).OfType<JsonObject>())
                if (update["room"] is JsonValue r && r.TryGetValue<uint>(out var room) &&
                    _mm.StartFor(room) is { } start && start.Peer == p.ServerId && start.Offer == Str(update["offer"]))
                    start.ReceiveUpdate(update);
        var list = new List<FedTicketIn>();
        foreach (var t in (o["tickets"] as JsonArray ?? new JsonArray()).Take(400))
        {
            if (t is null) continue;
            var entryBytes = FedB64.FromUrl((string?)t["entry"]);
            if (entryBytes is null || entryBytes.Length > 16384) continue;
            Request.EntryMatching e;
            try { e = ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(new MemoryStream(entryBytes)); }
            catch (Exception) { continue; }
            var conns = (t["conns"] as JsonArray ?? new JsonArray()).Select(ConnFrom).Take(4).ToArray();
            var tags = (t["tags"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Take(8).ToArray();
            // [2026-11-20 current room] optional; older peers don't send it
            var pubs = t["pub"] is JsonArray pa ? pa.Take(4).Select(PubFrom).ToArray() : null;
            // [in-store federation] optional; older peers never send in-store searches
            var shop = t["shop"] is JsonValue sv && sv.TryGetValue<string>(out var ss) && NetDiag.IsShopTag(ss) ? ss : null;
            if (shop != null && p.Descriptor?.Caps.Contains(FedCaps2.InStore) != true) HintRefetch(p, "in-store search from a peer we had as not in-store");
            // [2026-12-05 hook lock] optional; older peers (and peers with the lock off) don't send them
            static string[]? Keys(JsonNode? n) => n is JsonArray a
                ? a.Take(4).Select(x => x is JsonValue hv && hv.TryGetValue<string>(out var hs) ? HookLock.Normalize(hs) : HookLock.Unknown).ToArray()
                : null;
            // [2026-12-13] optional; older peers don't send them. A value that isn't clean is "" (unknown), never a partial one
            static string[]? Strings(JsonNode? n, Func<string, string?> clean) => n is JsonArray a
                ? a.Take(4).Select(x => x is JsonValue sv2 && sv2.TryGetValue<string>(out var ss2) ? clean(ss2) ?? "" : "").ToArray()
                : null;
            list.Add(new FedTicketIn((string?)t["id"] ?? "", e, (double?)t["waited"] ?? 0, conns, tags, pubs)
            { ShopTag = shop, HookKeys = Keys(t["hooks"]), CardDllKeys = Keys(t["cardDlls"]), LmDllKeys = Keys(t["lmDlls"]),
              NetcodeProfiles = Strings(t["nets"], s => NetcodeFingerprint.Clean(s)), ClientVersions = Strings(t["cvs"], s => BuildInfo.CleanVersion(s)),
              SearchAge = t["searchAge"] is JsonValue age && age.TryGetValue<double>(out var seconds) && double.IsFinite(seconds) ? seconds : null,
              FailedPairs = ReadFailedPairAvoidances(t["failedPairs"] as JsonArray) });
        }
        p.TicketsIn += list.Count;
        _mm.IngestTickets(p.ServerId, list, _clock(), p.Descriptor?.WireBlock ?? 0, gone);
        return gone;
    }

    private JsonObject BuildBatch(FedPeer p)
    {
        var arr = new JsonArray();
        HashSet<string>? peerIps = null;
        foreach (var t in _mm.ExportTickets(_clock()))
        {
            if (t.OnlyTo != null && t.OnlyTo != p.ServerId) continue;   // [room federation] room searches go to the room's home only
            if (t.OnlyTo != null) Interlocked.Increment(ref _mm.FedRoomTicketsOut);
            // [in-store federation] in-store searches only to peers that share in-store queues
            if (t.ShopTag != null && p.Descriptor?.Caps.Contains(FedCaps2.InStore) != true) continue;
            var o = new JsonObject
            {
                ["id"] = t.TicketId, ["entry"] = FedB64.Url(EntryForPeer(t, peerIps ??= _mm.RemoteGlobalIps(p.ServerId))), ["waited"] = t.Waited,
                ["conns"] = new JsonArray(t.Conns.Select(c => (JsonNode)ConnTo(c)).ToArray()),
                ["tags"] = new JsonArray(t.TagHashes.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
                ["pub"] = new JsonArray((t.Pubs ?? Array.Empty<SeatProfile?>()).Select(x => (JsonNode?)PubTo(x)).ToArray()),
            };
            if (t.ShopTag != null) o["shop"] = t.ShopTag;
            if (t.HookKeys != null) o["hooks"] = new JsonArray(t.HookKeys.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());
            if (t.CardDllKeys != null) o["cardDlls"] = new JsonArray(t.CardDllKeys.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());
            if (t.LmDllKeys != null) o["lmDlls"] = new JsonArray(t.LmDllKeys.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());
            if (t.NetcodeProfiles != null) o["nets"] = new JsonArray(t.NetcodeProfiles.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());   // [2026-12-13]
            if (t.ClientVersions != null) o["cvs"] = new JsonArray(t.ClientVersions.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray());
            if (t.SearchAge != null) o["searchAge"] = t.SearchAge;
            if (t.FailedPairs.Length > 0) o["failedPairs"] = new JsonArray(t.FailedPairs.Select(x => (JsonNode)new JsonObject
                { ["seat"] = x.Seat, ["peer"] = x.Peer, ["seconds"] = x.Seconds }).ToArray());
            arr.Add(o);
        }
        p.TicketsOut += arr.Count;
        var batch = new JsonObject { ["seq"] = Interlocked.Increment(ref _seq), ["rttMs"] = p.HopRttMs, ["tickets"] = arr };
        if (_mm.StartUpdates(p.ServerId) is { } starts) batch["starts"] = starts;
        return batch;
    }

    /// <summary>
    /// [2026-11-27 security] A peer learns a queued player's LAN address only when it can need it: in-store searches
    /// (one shop, different matchmakers), a ticket whose own players share a public IP (split-home pair from one
    /// house), or when the peer has sent us a search from that same public IP. Otherwise LAN address/port go out as
    /// 0.0.0.0:0, so a peer cannot map every searching player's home network. Public addresses are unchanged.
    /// </summary>
    internal static byte[] EntryForPeer(FedTicketOut t, IReadOnlySet<string> peerPublicIps)
    {
        if (t.ShopTag != null) return t.Entry;
        Request.EntryMatching e;
        try { e = ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(new MemoryStream(t.Entry)); }
        catch (Exception) { return t.Entry; }
        var clients = new List<Client>();
        if (e.Myclient != null) clients.Add(e.Myclient);
        clients.AddRange(e.Groups.Where(g => g.Client != null).Select(g => g.Client!));
        var globals = clients.Select(c => NetDiag.Norm(c.GlobalIpaddress)).Where(g => g.Length > 0 && g != "0.0.0.0").ToList();
        if (globals.Count != globals.Distinct(StringComparer.OrdinalIgnoreCase).Count()) return t.Entry;   // same house inside the ticket
        if (globals.Any(peerPublicIps.Contains)) return t.Entry;
        var changed = false;
        foreach (var c in clients)
        {
            if (Matchmaker.IsNoLan(c)) continue;
            c.LocalIpaddress = "0.0.0.0"; c.LocalPort = 0; changed = true;
        }
        if (!changed) return t.Entry;
        using var ms = new MemoryStream();
        ProtoBuf.Serializer.Serialize(ms, e);
        return ms.ToArray();
    }

    /// <summary>[2026-11-27 security] The "lan" part of an offer answer, for the offered tickets only (bounded).</summary>
    internal static List<(uint Node, string Ip, uint Port)> ParseLan(JsonObject lan, IEnumerable<string> tickets)
    {
        var list = new List<(uint, string, uint)>();
        foreach (var t in tickets.Take(4))
        {
            if (lan[t] is not JsonArray a) continue;
            foreach (var x in a.Take(4))
            {
                try
                {
                    var n = (uint?)x?["n"] ?? 0; var ip = (string?)x?["ip"] ?? ""; var port = (uint?)x?["p"] ?? 0;
                    if (n != 0 && ip.Length is > 0 and <= 45 && port is > 0 and <= 65535) list.Add((n, ip, port));
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException) { }
            }
        }
        return list;
    }

    internal static JsonObject ConnTo(PlayerConn c) => new()
    {
        ["k"] = ConnectionFilter.Name(c.Kind), ["p"] = ConnectionFilter.Name(c.Pref), ["b"] = c.Bars, ["mb"] = c.MinBars,
        ["rtt"] = c.RttMs, ["nw"] = c.NoWiden, ["sw"] = c.StrictWired, ["r"] = c.Region, ["sr"] = c.SameRegion,
        ["s"] = ConnectionFilter.Name(c.Shown),   // [2026-11-22] shown word (older peers ignore it)
        ["bb"] = c.ChosenMinBars,   // [2026-12-20 bars + P2P] minimum bars as chosen (older peers ignore it; absent = mb)
        ["mp"] = c.MaxP2pMs,   // [2026-12-18 max P2P ping] raw choice (older peers ignore it; absent = Any)
        ["al"] = c.AvoidLag,   // [2026-12-19 lag separation] 0 off / 1 on / 2 always (older peers ignore it; absent = off)
        ["vpn"] = c.Vpn, ["xv"] = c.ExcludeVpn,   // [2026-12-20 VPN tag / filter] older peers ignore both
    };

    internal static PlayerConn ConnFrom(JsonNode? n)
    {
        if (n is null) return PlayerConn.Default;
        var region = (string?)n["r"];
        double? rtt = (double?)n["rtt"];
        return new PlayerConn(ConnectionFilter.ParseKind((string?)n["k"]), ConnectionFilter.ParsePref((string?)n["p"]))
        {
            Bars = Math.Clamp((int?)n["b"] ?? 0, 0, 5),
            MinBars = ConnectionFilter.CleanMinBars((int?)n["mb"]),
            RttMs = rtt is > 0 and < 5000 ? rtt : null,
            NoWiden = (bool?)n["nw"] ?? false,
            StrictWired = (bool?)n["sw"] ?? false,
            Region = Exvs2.Master.Protocol.RegionCodes.Clean(region) is { Length: > 0 } rc ? rc : null,
            SameRegion = (bool?)n["sr"] ?? false,
            ShownKind = n["s"] is null ? null : ConnectionFilter.ParseKind((string?)n["s"]),
            MaxP2pMs = ConnectionFilter.CleanMaxP2pMs((int?)n["mp"]),
            ChosenMinBars = n["bb"] is null ? ConnectionFilter.CleanMinBars((int?)n["mb"]) : ConnectionFilter.CleanMinBars((int?)n["bb"]),
            AvoidLag = Math.Clamp((int?)n["al"] ?? 0, 0, 2),
            Vpn = (bool?)n["vpn"] ?? false,               // [2026-12-20] an older peer sends neither: not a VPN, doesn't exclude
            ExcludeVpn = (bool?)n["xv"] ?? false,
        };
    }

    // [2026-11-20 current room] public profile on the wire: name (none when hidden), flair, quality word. No ids.
    internal static JsonObject? PubTo(SeatProfile? s) => s is null ? null : new JsonObject
    {
        ["nm"] = s.Hidden ? null : s.Name, ["hd"] = s.Hidden, ["ms"] = s.FavMsId, ["cl"] = s.ClassId, ["gr"] = s.Grade, ["q"] = s.Quality,
        ["pk"] = s.Hidden ? null : s.ProfileKey,   // [2026-11-22 profiles] older peers ignore it
        ["pi"] = s.Hidden || s.PilotId == 0 ? null : s.PilotId,   // [2026-12-17 friend id] older peers ignore it
    };

    internal static SeatProfile? PubFrom(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        static uint U(JsonNode? x) => x is JsonValue && long.TryParse(x.ToJsonString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0;
        var hidden = (bool?)o["hd"] ?? false;
        var name = hidden ? null : TagInviteStore.CleanName((string?)o["nm"]) is { Length: > 0 } nm ? nm : null;
        var cls = PresenceFlair.ClassId(U(o["cl"]));
        return new SeatProfile(name, hidden, hidden ? 0 : PresenceFlair.MsId(U(o["ms"])), hidden ? 0 : cls, hidden || cls == 0 ? 0 : PresenceFlair.Grade(U(o["gr"])),
            PlayerPresenceStore.NormBadge((string?)o["q"], "stable", "unstable", "unknown"))
        { ProfileKey = hidden ? null : PlayerProfileStore.CleanKey(o["pk"] is JsonValue pk && pk.TryGetValue<string>(out var pks) ? pks : null),
          PilotId = hidden ? 0 : U(o["pi"]) };   // [2026-12-17 friend id] older peers send none
    }

    public static JsonArray SeatsTo(IEnumerable<SeatExport> seats)
    {
        var a = new JsonArray();
        foreach (var s in seats)
            a.Add(new JsonObject { ["n"] = s.NodeId, ["h"] = s.Home, ["pk"] = s.PilotKey, ["pub"] = PubTo(s.Pub), ["c"] = ConnTo(s.Conn) });
        return a;
    }

    public static List<SeatExport>? SeatsFrom(JsonArray? a)
    {
        if (a is null) return null;
        var list = new List<SeatExport>();
        foreach (var x in a.Take(4))
        {
            if (x is not JsonObject o) continue;
            uint node; try { node = (uint?)o["n"] ?? 0; } catch (Exception) { continue; }
            if (node == 0) continue;
            var home = (string?)o["h"] is { Length: > 0 and <= 80 } h && h.StartsWith("srv1-", StringComparison.Ordinal) ? h : "";
            list.Add(new SeatExport(node, home, (string?)o["pk"], PubFrom(o["pub"]), ConnFrom(o["c"])));
        }
        return list;
    }

    // ---- home side: offer / commit / abort ----

    private JsonObject OnOffer(FedPeer p, JsonObject o)
    {
        var offer = (string?)o["offerId"] ?? "";
        if (offer.Length is < 16 or > 64 || (string?)o["host"] != p.ServerId) return new JsonObject { ["error"] = "bad offer" };
        var answers = new JsonObject();
        var lan = new JsonObject();
        foreach (var t in (o["tickets"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Take(4))
        {
            // [2026-12-13 auto-pause] a paused peer's offer is not taken: "gone" makes the host forget these tickets of ours
            if (!SharedQueues || !p.Compatible) { answers[t] = "gone"; continue; }
            var a = _mm.ReserveTicket(t, offer, p.ServerId, _clock());
            answers[t] = a.ToString().ToLowerInvariant();
            // [2026-11-27 security] LAN addresses travel only with a real room (older hosts ignore "lan")
            if (a == ReserveAnswer.Ack && _mm.LanOfExported(t) is { Count: > 0 } l)
                lan[t] = new JsonArray(l.Select(x => (JsonNode)new JsonObject { ["n"] = x.Node, ["ip"] = x.Ip, ["p"] = x.Port }).ToArray());
        }
        var r = new JsonObject { ["answers"] = answers };
        if (lan.Count > 0) r["lan"] = lan;
        return r;
    }

    private JsonObject OnCommit(FedPeer p, JsonObject o)
    {
        var offer = (string?)o["offerId"] ?? "";
        if ((string?)o["host"] != p.ServerId) return new JsonObject { ["error"] = "bad commit" };
        var roomId = (uint?)o["roomId"] ?? 0;
        var clients = ParseRoster(o["clients"] as JsonArray);
        if (clients is null) return new JsonObject { ["error"] = "bad roster" };
        var verified = o["record"] is JsonObject rec && VerifyRecord(p, rec, roomId) ? rec : null;
        if (verified != null) lock (_records) { _records.Add((JsonObject)verified.DeepClone()); if (_records.Count > 500) _records.RemoveAt(0); }
        var answers = new JsonObject();
        var took = true;
        var seats = 0;
        foreach (var t in (o["tickets"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Take(4))
        {
            var ok = _mm.CommitTicket(t, offer, p.ServerId, roomId, clients, _clock());
            answers[t] = ok;
            took &= ok;
            seats++;
        }
        // [T0] kept on disk (signed by the host, checked above) when this home took the room; a retried commit is deduped.
        // [2026-11-23 fed-lab] a commit with no tickets took no seat here: a peer could otherwise write any record it
        // signs (a match that never happened) into this home's log.
        if (verified != null && took && seats > 0) _watch?.RecordNow(verified);   // [fed-release] on disk before the host hears "taken"
        // [2026-11-20 current room] only a commit that seated our tickets makes the sender this room's host here
        if (took && seats > 0) _mm.CurSetSeats(roomId, p.ServerId, SeatsFrom(o["seats"] as JsonArray));
        var response = new JsonObject { ["answers"] = answers };
        if (took && seats > 0)
        {
            var result = o["relay"] is JsonObject part ? _mm.RelayAdopt(roomId, part, _clock()) : "absent";
            if (_mm.StartFor(roomId) is { Host: false } start)
            {
                var status = Str(o["startRelay"]);
                var mode = Str(o["startMode"]);
                start.Relay(status is "exported" or "disabled" or "no-endpoint" or "unsupported-home" or "session-failed" or "export-failed" ? status : "unknown",
                    mode is "off" or "signal" or "forward" ? mode : "unknown");
                start.Adoption(result, _clock());
                response["startGrant"] = result;
            }
        }
        _resolveTries.TryRemove(offer, out _);
        p.Commits++;
        return response;
    }

    private static FailedPairAvoidance[] ReadFailedPairAvoidances(JsonArray? array) =>
        (array ?? new JsonArray()).OfType<JsonObject>().Take(32)
            .Where(x => x["seat"] is JsonValue s && s.TryGetValue<int>(out _) &&
                x["peer"] is JsonValue p && p.TryGetValue<string>(out _) &&
                x["seconds"] is JsonValue t && t.TryGetValue<double>(out var d) && double.IsFinite(d))
            .Select(x => new FailedPairAvoidance((int)x["seat"]!, (string)x["peer"]!, (double)x["seconds"]!)).ToArray();

    private JsonObject OnAbort(FedPeer p, JsonObject o)
    {
        var offer = (string?)o["offerId"] ?? "";
        // [2026-12-10 no-show seat] "dead" = the room id the host dropped after the commit; "noshow" = the tickets whose seat never showed up
        var dead = o["dead"] is JsonValue dv && dv.TryGetValue<long>(out var dl) && dl > 0 ? (uint)dl : 0u;
        var noShow = (o["noshow"] as JsonArray)?.Select(x => (string?)x ?? "").Take(4).ToHashSet() ?? new HashSet<string>();
        // [2026-12-10 relay support] "norelay" = "ticket/seat" strings: the no-show seats whose hook has no relay support (older hosts never send it)
        // [2026-12-10 team partner] "noshowseats" = "ticket/seat" strings: the seats that did not show up (older hosts never send it)
        var noShowSeats = (o["noshowseats"] as JsonArray)?.Select(x => (string?)x ?? "").Take(4).ToList() ?? new List<string>();
        var noRelay = (o["norelay"] as JsonArray)?.Select(x => (string?)x ?? "").Take(4).ToList() ?? new List<string>();
        var retry = o["retry"] is JsonValue rv && rv.TryGetValue<uint>(out var rid) ? rid : 0;
        var retryRelease = o["retryRelease"] is JsonValue release && release.TryGetValue<bool>(out var shouldRelease) && shouldRelease;
        var excluded = (o["retryExcluded"] as JsonArray)?.Select(x => (string?)x ?? "").Take(4).ToHashSet() ?? new HashSet<string>();
        var pairs = (o["retryPairs"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(12)
            .Select(x => new FailedPairNotice((int?)x["a"] ?? -1, (int?)x["b"] ?? -1,
                (string?)x["keyA"] ?? "", (string?)x["keyB"] ?? "")).ToArray();
        foreach (var t in (o["tickets"] as JsonArray ?? new JsonArray()).Select(x => (string?)x ?? "").Take(4))
        {
            if (retry != 0)
            {
                _mm.NoteFailedRoomRetry(t, offer, p.ServerId, retry, excluded.Contains(t), pairs, _clock(), retryRelease);
                if (dead == 0) continue; // additive credit/evidence notice, not an offer cancellation
            }
            var seats = noRelay.Where(x => x.StartsWith(t + "/", StringComparison.Ordinal)).Select(x => int.TryParse(x[(t.Length + 1)..], out var i) ? i : -1).Where(i => i >= 0).Take(4).ToList();
            var named = noShowSeats.Where(x => x.StartsWith(t + "/", StringComparison.Ordinal)).Select(x => int.TryParse(x[(t.Length + 1)..], out var i) ? i : -1).Where(i => i >= 0).Take(4).ToList();
            _mm.AbortTicket(t, offer, p.ServerId, _clock(), roomDead: dead != 0, noShow: noShow.Contains(t), noRelaySeats: seats, noShowSeats: named);
        }
        _resolveTries.TryRemove(offer, out _);
        p.Aborts++;
        return new JsonObject { ["ok"] = true };
    }

    // ---- [2026-11-22 profiles] shared player profiles, fetched on demand by opaque profile key ----

    /// <summary>This server's stored profile for a key (null = none / not sharing). Set by Program.</summary>
    public Func<string, JsonObject?>? LocalProfile { get; set; }

    /// <summary>[2026-12-18 cross-server friend id] The Friend ID (wire pilot id) of the pilot that stored a profile key
    /// (0 = unknown or expired). Set by Program; when unset the /profile answer carries no pilotId, like older servers.</summary>
    public Func<string, uint>? LocalProfilePilot { get; set; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (double Until, JsonObject? Profile, uint Pilot)> _profileCache = new(StringComparer.Ordinal);
    public const double ProfileCacheSeconds = 60, ProfileMissSeconds = 20;

    private JsonObject OnProfile(JsonObject o)
    {
        var key = PlayerProfileStore.CleanKey((string?)o["key"]);
        if (key is null) return new JsonObject { ["error"] = "bad key" };
        JsonObject? prof = null;
        try { prof = LocalProfile?.Invoke(key); } catch (Exception) { }
        if (prof is null) return new JsonObject { ["found"] = false };
        var reply = new JsonObject { ["found"] = true, ["profile"] = prof };
        // [2026-12-18 cross-server friend id] the owner's Friend ID beside the profile (never inside it), so the asking
        // server can show it and offer Add friend. Older peers ignore the extra field.
        uint pilot = 0;
        try { pilot = LocalProfilePilot?.Invoke(key) ?? 0; } catch (Exception) { }
        if (pilot != 0) reply["pilotId"] = pilot;
        return reply;
    }

    /// <summary>
    /// A profile shared on a peer (asked one peer at a time; first hit wins). Results are cached briefly (misses too)
    /// so a busy profile page can't flood peers. Re-validated with the same rules as a card server's report.
    /// </summary>
    public async Task<JsonObject?> FetchProfileAsync(string? key, CancellationToken ct)
        => (await FetchProfileWithPilotAsync(key, ct)).Profile;

    /// <summary>
    /// [2026-12-18 cross-server friend id] Like <see cref="FetchProfileAsync"/>, plus the peer player's Friend ID (wire pilot id)
    /// sent beside the profile (0 = the peer is an older server that sends none, or the id is unknown). Cached with the profile.
    /// </summary>
    public async Task<(JsonObject? Profile, uint PilotId)> FetchProfileWithPilotAsync(string? key, CancellationToken ct)
    {
        var k = PlayerProfileStore.CleanKey(key);
        if (!_cfg.Enabled || k is null) return (null, 0);
        var now = _clock();
        if (_profileCache.TryGetValue(k, out var c) && c.Until > now) return ((JsonObject?)c.Profile?.DeepClone(), c.Profile is null ? 0 : c.Pilot);
        if (_profileCache.Count > 2048)
            foreach (var kv in _profileCache.Where(kv => kv.Value.Until <= now).ToList()) _profileCache.TryRemove(kv.Key, out _);
        JsonObject? found = null;
        uint pilot = 0;
        foreach (var p in Peers.Where(p => p.Enabled && p.Compatible && p.Descriptor is not null))
        {
            var (ok, body, _) = await CallAsync(p, "/profile", new JsonObject { ["key"] = k }, Math.Min(_cfg.RequestTimeoutMs, 3000), ct);
            if (!ok || (bool?)body?["found"] != true) continue;
            found = PlayerProfileStore.FromPeer(body?["profile"], k);
            if (found is not null) { pilot = PeerPilotId(body?["pilotId"]); break; }
        }
        _profileCache[k] = (now + (found is null ? ProfileMissSeconds : ProfileCacheSeconds), found, pilot);
        return ((JsonObject?)found?.DeepClone(), pilot);
    }

    /// <summary>A peer's Friend ID beside a profile: a JSON integer in 1..uint.MaxValue, else 0 (missing, older peer, or malformed).</summary>
    private static uint PeerPilotId(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<long>(out var l)) return l > 0 && l <= uint.MaxValue ? (uint)l : 0;
        if (v.TryGetValue<ulong>(out var u)) return u > 0 && u <= uint.MaxValue ? (uint)u : 0;
        if (v.TryGetValue<int>(out var i)) return i > 0 ? (uint)i : 0;
        if (v.TryGetValue<uint>(out var x)) return x;
        return 0;
    }

    private JsonObject OnStatus(FedPeer p, JsonObject o)
    {
        var offer = (string?)o["offerId"] ?? "";
        var (state, prop) = _mm.HostDecision(offer);
        if (prop != null && !prop.Homes.ContainsKey(p.ServerId)) return new JsonObject { ["state"] = "unknown" };
        var r = new JsonObject { ["state"] = state };
        if (state == "committed" && prop != null) { r["roomId"] = prop.RoomId; r["clients"] = Roster(prop.Clients); r["seats"] = SeatsTo(_mm.ProposalSeats(offer, _clock())); }
        return r;
    }

    private static JsonArray Roster(IEnumerable<Matchmaker.RoomClient> clients)
    {
        var a = new JsonArray();
        foreach (var rc in clients)
        {
            using var ms = new MemoryStream();
            ProtoBuf.Serializer.Serialize(ms, rc.Client);
            a.Add(new JsonObject { ["g"] = rc.GroupId, ["c"] = FedB64.Url(ms.ToArray()) });
        }
        return a;
    }

    private static List<Matchmaker.RoomClient>? ParseRoster(JsonArray? a)
    {
        if (a is null || a.Count is 0 or > 4) return null;
        var list = new List<Matchmaker.RoomClient>();
        foreach (var x in a)
        {
            var b = FedB64.FromUrl((string?)x?["c"]);
            var g = (uint?)x?["g"] ?? 9;
            if (b is null || g > 1) return null;
            list.Add(new Matchmaker.RoomClient(g, ProtoBuf.Serializer.Deserialize<Client>(new MemoryStream(b))));
        }
        return list.Select(c => c.Client.NodeId).Distinct().Count() == list.Count ? list : null;
    }

    private JsonObject BuildRecord(CrossProposal pr)
    {
        var sides = new JsonArray();
        foreach (var g in pr.Sides.GroupBy(s => s.Team).OrderBy(g => g.Key))
            sides.Add(new JsonObject { ["team"] = g.Key, ["gids"] = new JsonArray(g.Select(x => (JsonNode)JsonValue.Create(x.Gid)!).ToArray()) });
        var rec = new JsonObject
        {
            ["type"] = "exvs2.match-record", ["v"] = 1, ["matchId"] = $"{SelfId}/{pr.RoomId}/{pr.OfferId}", ["host"] = SelfId,
            ["roomId"] = pr.RoomId, ["world"] = pr.World, ["mode"] = pr.WorldName, ["committedAt"] = _utc().ToUnixTimeSeconds(), ["sides"] = sides,
        };
        rec["sig"] = _key.Sign(FedCanonical.Bytes(rec));
        return rec;
    }

    private static bool VerifyRecord(FedPeer host, JsonObject rec, uint roomId) =>
        (string?)rec["type"] == "exvs2.match-record" && (string?)rec["host"] == host.ServerId && (uint?)rec["roomId"] == roomId &&
        host.Descriptor != null && FedKey.Verify(host.Descriptor.PublicSpki, FedCanonical.Bytes(rec), (string?)rec["sig"]);

    // ===================== [2026-11-23 federation trust T0] claims and the log, peer side =====================

    /// <summary>Host side: a peer home's signed claim for one of ITS players in a room WE hosted. Watch only.</summary>
    private JsonObject OnClaim(FedPeer p, JsonObject o)
    {
        if (_watch is null) return new JsonObject { ["error"] = "match log off" };
        if (o["claim"] is not JsonObject c) return new JsonObject { ["error"] = "bad claim" };
        var gid = (string?)c["gid"] ?? "";
        var roomId = (uint?)c["roomId"] ?? 0;
        var at = (long?)c["at"] ?? 0;
        var now = _utc().ToUnixTimeSeconds();
        string? why =
            (string?)c["type"] != "exvs2.result-claim" ? "type"
            : (string?)c["by"] != p.ServerId ? "not from its sender"
            : (string?)c["host"] != SelfId ? "not our room"
            : !gid.StartsWith(p.ServerId + "/", StringComparison.Ordinal) || gid.Length > 120 ? "not its own player"
            : !Matchmaker.IsFedRoomId(roomId) || HostOfRoom(roomId) != SelfId ? "not our room id"
            : !FedOutcome.Valid((string?)c["outcome"]) ? "outcome"
            : at > now + _cfg.MaxClockSkewSeconds || now - at > _watch.WindowSeconds + 3600 ? "too old / future"
            : FedCanonical.Bytes(c, null).Length > 2048 ? "too large"
            : p.Descriptor is null || !FedKey.Verify(p.Descriptor.PublicSpki, FedCanonical.Bytes(c), (string?)c["sig"]) ? "signature"
            // [fed-release] a player who isn't in our record of the room: refused here, never part of the verdict
            : _watch.CheckClaim(roomId, gid, asHost: true) is not null ? "player not in the match"
            : null;
        if (why != null)
        {
            Interlocked.Increment(ref _watch.ClaimsRejected);
            _log?.Invoke($"matchlog: claim from {Short(p.ServerId)} refused ({why})");
            return new JsonObject { ["error"] = "claim refused: " + why };
        }
        _watch.OnPeerClaim(c);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>[confirmed leaderboard] Home side: the host's signed verdict for a room it hosted with our players in it.</summary>
    private JsonObject OnVerdict(FedPeer p, JsonObject o)
    {
        if (_watch is null) return new JsonObject { ["error"] = "match log off" };
        if (o["verdict"] is not JsonObject v) return new JsonObject { ["error"] = "bad verdict" };
        var matchId = (string?)v["matchId"] ?? "";
        var gids = v["gids"] as JsonArray;
        uint roomId;
        try { roomId = (uint?)v["roomId"] ?? 0; } catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException) { roomId = 0; }
        string? why =
            (string?)v["type"] != "exvs2.verdict" ? "type"
            : (string?)v["host"] != p.ServerId ? "not from its host"
            : !matchId.StartsWith(p.ServerId + "/", StringComparison.Ordinal) || matchId.Length > 200 ? "not its match"
            // [2026-11-23 fed-release] only the room's own host decides it: a cross-server room id names its host (wire block),
            // and a room this matchmaker made itself (local scope) is never decided by a peer
            : (string?)v["scope"] == LeaderboardScope.Local ? "local room"
            : !Matchmaker.IsFedRoomId(roomId) || HostOfRoom(roomId) != p.ServerId ? "not its room"
            : gids is null || gids.Count is 0 or > 8 ? "players"
            : !gids.Any(g => ((string?)g ?? "").StartsWith(SelfId + "/", StringComparison.Ordinal)) ? "none of our players"
            : FedCanonical.Bytes(v, null).Length > 4096 ? "too large"
            : p.Descriptor is null || !FedKey.Verify(p.Descriptor.PublicSpki, FedCanonical.Bytes(v), (string?)v["sig"]) ? "signature"
            : null;
        if (why != null)
        {
            Interlocked.Increment(ref _watch.VerdictsRefused);
            _log?.Invoke($"matchlog: verdict from {Short(p.ServerId)} refused ({why})");
            return new JsonObject { ["error"] = "verdict refused: " + why };
        }
        var result = _watch.OnPeerVerdict(v);
        if (result == FedResultWatch.PeerVerdictNoRecord)
        {
            Interlocked.Increment(ref _watch.VerdictsRefused);
            _log?.Invoke($"matchlog: verdict from {Short(p.ServerId)} refused (no matching record here)");
            return new JsonObject { ["error"] = "verdict refused: no matching record" };
        }
        return new JsonObject { ["ok"] = true, ["result"] = result };
    }

    private JsonObject OnLogHead() =>
        _watch is null || !_watch.Options.ServeToPeers ? new JsonObject { ["error"] = "match log off" } : new JsonObject { ["head"] = _watch.Log.SignedHead() };

    private JsonObject OnLogEntries(JsonObject o)
    {
        if (_watch is null || !_watch.Options.ServeToPeers) return new JsonObject { ["error"] = "match log off" };
        var from = Math.Max(1, (long?)o["from"] ?? 1);
        var max = Math.Clamp((int?)o["max"] ?? 200, 1, 500);
        var list = _watch.Log.Read(from, max, 200_000);
        return new JsonObject
        {
            ["entries"] = new JsonArray(list.Select(e => (JsonNode)e).ToArray()), ["head"] = _watch.Log.SignedHead(),
        };
    }

    /// <summary>[T0] A signed call to a configured peer (operator tools and tests; the reply must be signed by the peer).</summary>
    public async Task<(bool Ok, JsonNode? Body, string? Error)> CallPeerAsync(string peerId, string path, JsonObject body, CancellationToken ct = default)
    {
        var p = Peer(peerId);
        if (p is null) return (false, null, "not a peer");
        return await CallAsync(p, path, body, _cfg.RequestTimeoutMs, ct);
    }

    /// <summary>[T0] Pull a page of a peer's match log (read-only). T1 will mirror and compare heads with this.</summary>
    public Task<(bool Ok, JsonNode? Body, string? Error)> FetchPeerLogAsync(string peerId, long from, int max, CancellationToken ct = default) =>
        CallPeerAsync(peerId, "/log/entries", new JsonObject { ["from"] = from, ["max"] = max }, ct);

    /// <summary>Home side: send our players' claims for rooms a peer hosted (retried with backoff until the claim window ends).</summary>
    private async Task ForwardClaimsAsync(CancellationToken ct)
    {
        var w = _watch;
        if (w is null) return;
        foreach (var f in w.DueForwards())
        {
            var p = Peer(f.Host);
            if (p is null || !p.Enabled) { w.ForwardDone(f, ok: false, unsupported: true); continue; }
            var (ok, body, _) = f.IsVerdict
                ? await CallAsync(p, "/verdict", new JsonObject { ["verdict"] = f.Claim.DeepClone() }, _cfg.RequestTimeoutMs, ct)
                : await CallAsync(p, "/claim", new JsonObject { ["claim"] = f.Claim.DeepClone() }, _cfg.RequestTimeoutMs, ct);
            var err = Str(body?["error"]) ?? "";
            w.ForwardDone(f, ok, unsupported: !ok && (err == "not found" || err == "match log off"
                || err.StartsWith("claim refused", StringComparison.Ordinal) || err.StartsWith("verdict refused", StringComparison.Ordinal)));
        }
    }

    // ===================== the loop =====================

    /// <summary>Exchange master-scope bans with every peer that can sign, including while shared queues are off.
    /// An older peer that answers "not found" is left alone for a while.</summary>
    private async Task BansAsync(CancellationToken ct)
    {
        if (BanOffer is null || _clock() < _nextBanAt) return;
        _nextBanAt = _clock() + 20;
        var peers = Peers.Where(p => p.Enabled && p.Descriptor is not null && p.Url.Length > 0 && _clock() >= p.BanOffUntil).ToList();
        if (peers.Count == 0) return;
        await Task.WhenAll(peers.Select(async p =>
        {
            var body = BanOffer(p.ServerId);
            if (body is null) return;
            var (ok, reply, _) = await CallAsync(p, "/bans", body, _cfg.RequestTimeoutMs, ct);
            if (!ok)
            {
                if (Str(reply?["error"]) == "not found") p.BanOffUntil = _clock() + 600;
                return;
            }
            if (reply is JsonObject o && BanAnswer is not null) BanAnswer(p.ServerId, o);
        }));
    }

    /// <summary>One round: descriptors, ticket exchange with every peer, new proposals, stuck reservations.
    /// Each step (and each peer's ticket exchange) runs on its own, so one peer's bad reply can't stop the round for everyone.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        if (!_cfg.Enabled) return;
        await RefreshDescriptorsAsync(ct);
        if (_watch != null)
        {
            _watch.Pump();
            await Isolated("claims", () => ForwardClaimsAsync(ct), ct);
        }
        await Isolated("bans", () => BansAsync(ct), ct);
        if (!SharedQueues) return;
        var now = _clock();
        _mm.FlushStarts(now);
        // [2026-12-08 refusing peer] a peer in push backoff is skipped, so one that refuses us (403) or hangs until the
        // request timeout no longer holds up every round for the peers that answer
        var pushes = Peers.Where(p => p.Enabled && p.Compatible && now >= p.NextPushAt)
            .Select(p => Isolated($"tickets {NameOf(p.ServerId)}", () => PushAsync(p, ct), ct)).ToList();
        await Task.WhenAll(pushes);
        StartProposals(ct);
        await Isolated("reservations", () => ResolveReservationsAsync(ct), ct);
        await Isolated("partners", () => PartnersAsync(ct), ct);
        await Isolated("drops", () => DropsAsync(ct), ct);
        await Isolated("room data", () => RoomDataAsync(ct), ct);
        LogRoomDataRate();
        await Isolated("issues", () => IssuesAsync(ct), ct);
    }

    /// <summary>Run one step of the round; a fault is logged and the round goes on (cancellation still ends it).</summary>
    private async Task Isolated(string what, Func<Task> step, CancellationToken ct)
    {
        try { await step(); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log?.Invoke($"federation: {what} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ===================== [2026-11-22 batch] team partners from another server, and drops =====================

    /// <summary>Ask each card's home about peer cards in teams here (profile + connection) and tell it their room.</summary>
    private async Task PartnersAsync(CancellationToken ct)
    {
        var now = _clock();
        var byBlock = _mm.PartnerQueries(now).GroupBy(q => q.Block).ToList();
        if (byBlock.Count == 0) return;
        await Task.WhenAll(byBlock.Select(async g =>
        {
            var p = Peers.FirstOrDefault(x => x.Enabled && x.Compatible && x.Descriptor?.WireBlock == g.Key);
            if (p is null || p.PartnersOffUntil > now) return;
            var items = new JsonArray();
            foreach (var q in g.Take(16))
                items.Add(new JsonObject { ["pilot"] = q.Pilot, ["room"] = q.Room is null ? null : PartnerRoomTo(q.Room) });
            var (ok, reply, _) = await CallAsync(p, "/partners", new JsonObject { ["items"] = items }, _cfg.RequestTimeoutMs, ct);
            if (!ok) { if (Str(reply?["error"]) == "not found") p.PartnersOffUntil = _clock() + 600; return; }
            foreach (var x in (reply?["cards"] as JsonArray ?? new JsonArray()).Take(16))
            {
                if (x is not JsonObject o) continue;
                uint pilot; try { pilot = (uint?)o["pilot"] ?? 0; } catch (Exception) { continue; }
                _mm.NotePartnerProfile(g.Key, pilot, PubFrom(o["pub"]), ConnFrom(o["c"]), _clock());
            }
        }));
    }

    /// <summary>Home side: a peer holds teams with our cards. Answer with their profile; remember the room they're in.</summary>
    private JsonObject OnPartners(FedPeer p, JsonObject o)
    {
        var now = _clock();
        var cards = new JsonArray();
        foreach (var x in (o["items"] as JsonArray ?? new JsonArray()).Take(16))
        {
            if (x is not JsonObject it) continue;
            uint pilot; try { pilot = (uint?)it["pilot"] ?? 0; } catch (Exception) { continue; }
            if (!_mm.IsOwnCard(pilot)) continue;
            _mm.NotePartnerRoom(p.ServerId, pilot, PartnerRoomFrom(it["room"]), now);
            if (_mm.OwnCardForPeer(pilot, now) is { } c)
                cards.Add(new JsonObject { ["pilot"] = pilot, ["pub"] = PubTo(c.Pub), ["c"] = ConnTo(c.Conn) });
        }
        return new JsonObject { ["cards"] = cards };
    }

    private async Task DropsAsync(CancellationToken ct)
    {
        var notes = _mm.TakeDropNotices();
        if (notes.Count == 0) return;
        await Task.WhenAll(notes.Select(async n =>
        {
            var p = Peer(n.To);
            if (p is null || !p.Enabled || p.PartnersOffUntil > _clock()) return;
            var body = new JsonObject { ["roomId"] = n.RoomId, ["pks"] = new JsonArray(n.PilotKeys.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()) };
            if (n.FirstDropPk is { Length: 16 } fp) body["firstPk"] = fp;
            if (n.Cause != null) body["cause"] = n.Cause;
            for (var i = 0; i < 2; i++)
            {
                var (ok, reply, _) = await CallAsync(p, "/drop", body, _cfg.RequestTimeoutMs, ct);
                if (ok) return;
                if (Str(reply?["error"]) == "not found") return;   // an older peer: its room view just won't say
                try { await Task.Delay(300, ct); } catch (OperationCanceledException) { return; }
            }
        }));
    }

    /// <summary>[2026-12-11 room issues] The host of a cross-server room tells the other servers of it which seats had trouble
    /// (per-room pilot keys and plain codes, router words included; never an address, port number or id). Another server of the room
    /// uses the same call to tell the host its own seats' router words.</summary>
    private async Task IssuesAsync(CancellationToken ct)
    {
        var notes = _mm.TakeIssueNotices();
        if (notes.Count == 0) return;
        await Task.WhenAll(notes.Select(async n =>
        {
            var p = Peer(n.To);
            if (p is null || !p.Enabled || p.IssuesOffUntil > _clock()) return;
            var seats = new JsonArray();
            foreach (var s in n.Seats.Take(8))
            {
                var codes = new JsonArray(s.Codes.Take(6).Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
                var o = new JsonObject { ["pk"] = s.Pk, ["codes"] = codes };
                if (s.DeadKind is { } dk) o["dead"] = dk;
                if (s.With is { } pw) o["with"] = pw;
                seats.Add(o);
            }
            var body = new JsonObject { ["roomId"] = n.RoomId, ["seats"] = seats };
            for (var i = 0; i < 2; i++)
            {
                var (ok, reply, _) = await CallAsync(p, "/issues", body, _cfg.RequestTimeoutMs, ct);
                if (ok) return;
                if (Str(reply?["error"]) == "not found") { p.IssuesOffUntil = _clock() + 600; return; }   // an older peer: its room view just won't say
                try { await Task.Delay(300, ct); } catch (OperationCanceledException) { return; }
            }
        }));
    }

    private JsonObject OnIssues(FedPeer p, JsonObject o)
    {
        uint roomId; try { roomId = (uint?)o["roomId"] ?? 0; } catch (Exception) { roomId = 0; }
        var seats = new List<SeatIssueWire>();
        foreach (var x in (o["seats"] as JsonArray ?? new JsonArray()).Take(8).OfType<JsonObject>())
        {
            string? pk = null, dead = null, with = null;
            try { pk = (string?)x["pk"]; dead = (string?)x["dead"]; with = (string?)x["with"]; } catch (Exception) { continue; }
            var codes = new List<string>();
            foreach (var c in (x["codes"] as JsonArray ?? new JsonArray()).Take(6))
            {
                try { if ((string?)c is { } cs) codes.Add(cs); } catch (Exception) { }
            }
            if (pk is not null) seats.Add(new SeatIssueWire(pk, codes, dead, with));
        }
        return new JsonObject { ["ok"] = roomId != 0 && _mm.ApplyPeerIssues(p.ServerId, p.Descriptor?.WireBlock ?? 0, roomId, seats, _clock()) };
    }

    private JsonObject OnDrop(FedPeer p, JsonObject o)
    {
        uint roomId; try { roomId = (uint?)o["roomId"] ?? 0; } catch (Exception) { roomId = 0; }
        var pks = (o["pks"] as JsonArray ?? new JsonArray()).Take(8).Select(x => { try { return (string?)x ?? ""; } catch (Exception) { return ""; } }).ToList();
        string? firstPk = null;
        try { firstPk = (string?)o["firstPk"]; } catch (Exception) { firstPk = null; }
        return new JsonObject { ["ok"] = roomId != 0 && _mm.ApplyPeerDrop(p.ServerId, p.Descriptor?.WireBlock ?? 0, roomId, pks, _clock(), firstPk, Str(o["cause"])) };
    }

    /// <summary>[2026-12-06 room data] Shared post-match reports and live numbers to the other servers of each room.</summary>
    private async Task RoomDataAsync(CancellationToken ct)
    {
        var notes = CoalesceRoomData(_mm.TakeRoomData(_clock()));
        if (notes.Count == 0) return;
        var now = _clock();
        var send = new List<(FedPeer P, RoomDataNotice N)>();
        // reports first: they are sent once, live numbers come again every second
        foreach (var n in notes.OrderByDescending(n => n.Reports.Count > 0))
        {
            var p = Peer(n.To);
            if (p is null || !p.Enabled || p.RoomDataOffUntil > now) continue;
            if (!TakeRoomDataToken(p, now)) { Interlocked.Increment(ref p.RoomDataDropped); Interlocked.Increment(ref _rdDropped); continue; }
            send.Add((p, n));
        }
        using var gate = new SemaphoreSlim(Math.Clamp(_cfg.RoomDataMaxConcurrent, 1, 32));
        await Task.WhenAll(send.Select(async x =>
        {
            var (p, n) = x;
            var body = new JsonObject
            {
                ["roomId"] = n.RoomId,
                ["pks"] = new JsonArray(n.RoomPks.Take(8).Select(k => (JsonNode)JsonValue.Create(k)!).ToArray()),
                ["reports"] = new JsonArray(n.Reports.Take(8).Select(r => (JsonNode)r.DeepClone()).ToArray()),
                ["live"] = new JsonArray(n.Live.Take(16).Select(r => (JsonNode)r.DeepClone()).ToArray()),
            };
            if (n.Forwarded) body["fwd"] = true;   // [2026-12-13] passed on by the host: the receiver must not pass it on again
            try { await gate.WaitAsync(ct); } catch (OperationCanceledException) { return; }
            try
            {
                for (var i = 0; i < (n.Reports.Count > 0 ? 2 : 1); i++)
                {
                    Interlocked.Increment(ref p.RoomDataOut); Interlocked.Increment(ref _rdOut);
                    var (ok, reply, _) = await CallAsync(p, "/roomdata", body, Math.Min(_cfg.RequestTimeoutMs, 2500), ct);
                    if (ok) return;
                    if (Str(reply?["error"]) == "not found") { p.RoomDataOffUntil = _clock() + 600; return; }   // an older peer
                    Interlocked.Increment(ref p.RoomDataFailed);
                    try { await Task.Delay(300, ct); } catch (OperationCanceledException) { return; }
                }
            }
            finally { gate.Release(); }
        }));
    }

    /// <summary>[2026-12-13 room data flood] One message per peer, room and kind per round: the newest live entry per seat
    /// and kind, every new report.</summary>
    internal static List<RoomDataNotice> CoalesceRoomData(List<RoomDataNotice> notes)
    {
        if (notes.Count < 2) return notes;
        var list = new List<RoomDataNotice>();
        foreach (var g in notes.GroupBy(n => (n.To, n.RoomId, n.Forwarded)))
        {
            if (g.Count() == 1) { list.Add(g.First()); continue; }
            var reports = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var live = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var n in g)
            {
                foreach (var r in n.Reports) reports[(string?)r["pk"] ?? ""] = r;
                foreach (var l in n.Live) live[((string?)l["sk"] ?? "") + "|" + ((string?)l["kind"] ?? "")] = l;
            }
            var last = g.Last();
            list.Add(new RoomDataNotice(last.To, last.RoomId, last.RoomPks, reports.Values.Take(8).ToList(), live.Values.Take(16).ToList(), last.Forwarded));
        }
        return list;
    }

    private bool TakeRoomDataToken(FedPeer p, double now)
    {
        lock (p)
        {
            var rate = Math.Max(1, _cfg.RoomDataPerSecondPerPeer);
            if (p.RoomDataTokens < 0) p.RoomDataTokens = rate * 2;
            else p.RoomDataTokens = Math.Min(rate * 2, p.RoomDataTokens + (now - p.RoomDataTokensAt) * rate);
            p.RoomDataTokensAt = now;
            if (p.RoomDataTokens < 1) return false;
            p.RoomDataTokens -= 1;
            return true;
        }
    }

    private long _rdOut, _rdIn, _rdDropped;
    private double _rdLoggedAt = double.NaN;
    private long _rdLastOut, _rdLastIn, _rdLastDropped, _rdLastEchoes, _rdLastFwd;

    /// <summary>[2026-12-13 room data flood] One summary line a minute instead of a log line per request.</summary>
    private void LogRoomDataRate()
    {
        var now = _clock();
        if (double.IsNaN(_rdLoggedAt)) { _rdLoggedAt = now; return; }
        if (now - _rdLoggedAt < 60) return;
        long o = Interlocked.Read(ref _rdOut), i = Interlocked.Read(ref _rdIn), d = Interlocked.Read(ref _rdDropped), e = _mm.RoomDataEchoes, f = _mm.RoomDataForwarded;
        if (o != _rdLastOut || i != _rdLastIn || d != _rdLastDropped || e != _rdLastEchoes)
            _log?.Invoke($"federation: room data in the last {now - _rdLoggedAt:0}s: out {o - _rdLastOut}, in {i - _rdLastIn}, dropped (rate cap) {d - _rdLastDropped}, echoes ignored {e - _rdLastEchoes}, passed on as host {f - _rdLastFwd}");
        _rdLoggedAt = now; _rdLastOut = o; _rdLastIn = i; _rdLastDropped = d; _rdLastEchoes = e; _rdLastFwd = f;
    }

    private JsonObject OnRoomData(FedPeer p, JsonObject o)
    {
        uint roomId; try { roomId = (uint?)o["roomId"] ?? 0; } catch (Exception) { roomId = 0; }
        var pks = (o["pks"] as JsonArray ?? new JsonArray()).Take(8).Select(x => { try { return (string?)x ?? ""; } catch (Exception) { return ""; } }).ToList();
        var reports = (o["reports"] as JsonArray ?? new JsonArray()).Take(8).OfType<JsonObject>().ToList();
        var live = (o["live"] as JsonArray ?? new JsonArray()).Take(16).OfType<JsonObject>().ToList();
        bool fwd; try { fwd = o["fwd"] is JsonValue fv && fv.TryGetValue<bool>(out var fb) && fb; } catch (Exception) { fwd = false; }
        Interlocked.Increment(ref p.RoomDataIn); Interlocked.Increment(ref _rdIn);
        return new JsonObject { ["ok"] = roomId != 0 && _mm.ApplyPeerRoomData(p.ServerId, p.Descriptor?.WireBlock ?? 0, roomId, pks, reports, live, _clock(), fwd) };
    }

    internal static JsonObject PartnerRoomTo(PartnerRoom r) => new()
    {
        ["roomId"] = r.RoomId, ["world"] = r.World, ["mode"] = r.Mode, ["age"] = r.AgeSeconds, ["cross"] = r.Cross, ["host"] = r.Host,
        ["ended"] = r.Ended, ["endedAgo"] = r.EndedAgoSeconds, ["firstPk"] = r.FirstDropPk,
        ["seats"] = new JsonArray(r.Seats.Take(8).Select(s => (JsonNode)new JsonObject
        {
            ["g"] = s.Group, ["cpu"] = s.Cpu, ["h"] = s.Home, ["pk"] = s.PilotKey, ["sk"] = s.SerialKey, ["pub"] = PubTo(s.Pub),
            ["c"] = ConnTo(s.Conn), ["dr"] = s.Dropped, ["gp"] = s.GamePingMs, ["gpx"] = s.GamePingMaxMs,
        }).ToArray()),
    };

    internal static PartnerRoom? PartnerRoomFrom(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        try
        {
            var roomId = (uint?)o["roomId"] ?? 0;
            if (roomId == 0) return null;
            static string? Key(JsonNode? x) => (string?)x is { Length: 16 } k && k.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? k : null;
            static string? Srv(JsonNode? x) => (string?)x is { Length: > 0 and <= 80 } h && h.StartsWith("srv1-", StringComparison.Ordinal) ? h : null;
            static int? Ms(JsonNode? x) => (int?)x is int v && v is >= 0 and <= 5000 ? v : null;
            var seats = new List<PartnerSeat>();
            foreach (var x in (o["seats"] as JsonArray ?? new JsonArray()).Take(8))
            {
                if (x is not JsonObject s) continue;
                var cpu = (bool?)s["cpu"] ?? false;
                seats.Add(new PartnerSeat(Math.Min((uint?)s["g"] ?? 0, 7), cpu, cpu ? null : Srv(s["h"]), cpu ? null : Key(s["pk"]), cpu ? null : Key(s["sk"]),
                    cpu ? null : PubFrom(s["pub"]), cpu ? PlayerConn.Default : ConnFrom(s["c"]), !cpu && ((bool?)s["dr"] ?? false), Ms(s["gp"]), Ms(s["gpx"])));
            }
            var mode = (string?)o["mode"] ?? "";
            if (mode.Length > 40 || !mode.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) mode = "";
            var ended = (string?)o["ended"] == "drop" ? "drop" : null;
            double? endedAgo = (double?)o["endedAgo"] is double ea && ea is >= 0 and < 86400 ? ea : null;
            var firstPk = Key(o["firstPk"]);
            if (firstPk is null && ended is not null)
            {
                var dropped = seats.Where(s => s.Dropped && s.PilotKey is not null).Select(s => s.PilotKey!).Distinct().ToList();
                if (dropped.Count == 1) firstPk = dropped[0];
            }
            return new PartnerRoom(roomId, Math.Min((uint?)o["world"] ?? 0, 1000), mode, Math.Clamp((double?)o["age"] ?? 0, 0, 86400),
                (bool?)o["cross"] ?? true, Srv(o["host"]), seats, ended, ended is null ? null : endedAgo, firstPk);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>Start offers for new proposals and send aborts for yielded / timed-out ones (each runs on its own).</summary>
    public void StartProposals(CancellationToken ct)
    {
        var (fresh, yielded) = _mm.TakeProposals();
        foreach (var y in yielded) _ = SendAbortsAsync(y, ct);
        foreach (var pr in fresh)
        {
            var t = RunProposalAsync(pr, ct);
            _running[pr.OfferId] = t;
            _ = t.ContinueWith(_ => _running.TryRemove(pr.OfferId, out var _), TaskScheduler.Default);
        }
    }

    public Task WhenIdle() => Task.WhenAll(_running.Values.ToArray());

    private async Task PushAsync(FedPeer p, CancellationToken ct)
    {
        var (ok, body, err) = await CallAsync(p, "/tickets", BuildBatch(p), _cfg.RequestTimeoutMs, ct);
        if (!ok)
        {
            NotePushFail(p, err);
            return;
        }
        if (p.PushFails >= 3) _log?.Invoke($"federation: {NameOf(p.ServerId)} answers again after {p.PushFails} failed rounds");
        p.PushFails = 0;
        p.NextPushAt = 0;
        try
        {
            IngestBatch(p, body);
            if (body?["roomGone"] is JsonArray gone && gone.Count > 0)
                _mm.FedRoomsGone(p.ServerId, gone.Select(x => Str(x) ?? "").Where(x => x.Length is > 0 and <= 64).Take(400));
        }
        catch (Exception ex) when (IsMalformed(ex))
        {
            p.LastError = $"/tickets: malformed reply ({ex.GetType().Name})";
        }
    }

    /// <summary>[2026-12-08 refusing peer] Misses while the peer answered in the last PeerDownAfterSeconds don't count. Two
    /// more misses in a row are retried at once (a lost packet, a restart); from the third
    /// the peer is asked after 5 s, 10 s, 20 s ... capped at <see cref="RefusingPeerRetrySeconds"/>. It is up again on the
    /// first signed answer, or as soon as it makes a signed call to us (it has added us).</summary>
    private void NotePushFail(FedPeer p, string? err)
    {
        var now = _clock();
        // a signed answer lately (even a signed 4xx) means the peer is up and has us: no backoff
        if (now - p.LastOutOk <= _cfg.PeerDownAfterSeconds) { p.PushFails = 0; return; }
        p.PushFails++;
        if (p.PushFails < 3) return;
        var wait = Math.Min(RefusingPeerRetrySeconds, 5 * Math.Pow(2, Math.Min(6, p.PushFails - 3)));
        p.NextPushAt = now + wait;
        if (p.PushFails == 3 || wait >= RefusingPeerRetrySeconds && p.PushFails % 30 == 0)
            _log?.Invoke($"federation: {NameOf(p.ServerId)} does not take our tickets ({err ?? "no answer"}); next try in {wait:0}s, then at most every {RefusingPeerRetrySeconds:0}s until it answers");
    }

    private async Task RunProposalAsync(CrossProposal pr, CancellationToken ct)
    {
        try { await RunProposalCoreAsync(pr, ct); }
        catch (Exception ex) when (IsMalformed(ex))
        {
            // a home's signed but malformed offer / commit answer: abort like a refusal, never leave the proposal hanging
            await AbortAsync(pr, $"malformed reply ({ex.GetType().Name})", ct);
        }
    }

    private async Task RunProposalCoreAsync(CrossProposal pr, CancellationToken ct)
    {
        var homes = pr.Homes.Keys.Select(Peer).ToList();
        if (homes.Any(h => h is null)) { _mm.HostAbort(pr.OfferId, _clock(), "unknown home"); return; }
        // phase 1: offer -> every home reserves its tickets
        var offers = homes.Select(async h =>
        {
            h!.Offers++;
            var body = new JsonObject
            {
                ["offerId"] = pr.OfferId, ["roomId"] = pr.RoomId, ["host"] = SelfId, ["world"] = pr.World,
                ["tickets"] = new JsonArray(pr.Homes[h.ServerId].Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            };
            var (ok, reply, err) = await CallAsync(h, "/offer", body, _cfg.OfferTimeoutMs, ct);
            var all = ok && pr.Homes[h.ServerId].All(t => (string?)reply?["answers"]?[t] == "ack");
            if (all) h.OffersAcked++;
            var stale = ok ? pr.Homes[h.ServerId].Where(t => (string?)reply?["answers"]?[t] is "gone" or "matched").ToList() : new List<string>();
            return (h, all, why: ok ? string.Join(",", pr.Homes[h.ServerId].Select(t => (string?)reply?["answers"]?[t] ?? "?")) : err, stale, lan: ok ? reply?["lan"] as JsonObject : null);
        }).ToList();
        var res = await Task.WhenAll(offers);
        if (res.Any(r => !r.all))
        {
            // forget tickets the home says are gone / matched first, so the abort's re-match doesn't offer them again
            foreach (var r in res) foreach (var t in r.stale) _mm.ForgetRemote(r.h!.ServerId, t, pr.OfferId);
            await AbortAsync(pr, "offer refused: " + string.Join("; ", res.Where(r => !r.all).Select(r => $"{Short(r.h!.ServerId)} {r.why}")), ct);
            return;
        }
        foreach (var r in res)
            if (r.lan is { } lan)
                _mm.HostFillLan(pr.OfferId, r.h!.ServerId, ParseLan(lan, pr.Homes[r.h.ServerId]));
        if (!_mm.HostPrepareCommit(pr.OfferId, _clock()))
        {
            await AbortAsync(pr, "a local search left during the offer", ct);
            return;
        }
        // phase 2: commit (retried until CommitTimeoutMs) -> every home hands the room to its cabinet
        var record = BuildRecord(pr);
        lock (_records) { _records.Add(record); if (_records.Count > 500) _records.RemoveAt(0); }
        var seats = SeatsTo(_mm.ProposalSeats(pr.OfferId, _clock()));   // [2026-11-20 current room] older homes ignore it
        // [2026-12-09 relay fallback] only when every home supports it; older homes get no relay part (direct play)
        var relay = _mm.RelayForCommit(pr, id => Peer(id)?.Descriptor?.Caps.Contains(FedCaps2.Relay) == true, _clock());
        var start = _mm.StartFor(pr.RoomId);
        var deadline = _clock() + _cfg.CommitTimeoutMs / 1000.0;
        var pending = homes.ToList();
        var failed = new List<string>();
        while (pending.Count > 0 && _clock() < deadline && !ct.IsCancellationRequested)
        {
            var round = await Task.WhenAll(pending.Select(async h =>
            {
                var body = new JsonObject
                {
                    ["offerId"] = pr.OfferId, ["roomId"] = pr.RoomId, ["host"] = SelfId, ["clients"] = Roster(pr.Clients),
                    ["tickets"] = new JsonArray(pr.Homes[h!.ServerId].Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
                    ["record"] = record.DeepClone(),
                    ["seats"] = seats.DeepClone(),
                };
                if (relay != null && relay.TryGetValue(h!.ServerId, out var rp)) body["relay"] = rp.DeepClone();
                if (start != null) { body["startRelay"] = start.RelayStatus; body["startMode"] = start.Mode; }
                var left = Math.Max(200, (int)((deadline - _clock()) * 1000));
                var (ok, reply, err) = await CallAsync(h, "/commit", body, Math.Min(_cfg.RequestTimeoutMs, left), ct);
                var all = ok && pr.Homes[h.ServerId].All(t => (bool?)reply?["answers"]?[t] == true);
                if (all && start != null)
                {
                    var grant = Str(reply?["startGrant"]);
                    start.Adoption(grant is "adopted" or "absent" or "disabled" or "invalid-header" or "expired" or "invalid-seat" or
                        "invalid-key" or "host-conflict" or "no-seat-key" or "invalid-fields" ? grant : "unknown", _clock());
                }
                var refused = ok ? pr.Homes[h.ServerId].Where(t => (bool?)reply?["answers"]?[t] != true).ToList() : new List<string>();
                return (h, ok, all, err, refused);
            }));
            foreach (var r in round.Where(r => r.ok && !r.all))
            {
                failed.Add($"{Short(r.h!.ServerId)} refused the commit");
                foreach (var t in r.refused) _mm.ForgetRemote(r.h.ServerId, t, pr.OfferId);
            }
            pending = round.Where(r => !r.ok).Select(r => r.h).ToList();
            if (failed.Count > 0) break;
            if (pending.Count > 0) await Task.Delay(300, ct);
        }
        if (failed.Count > 0 || pending.Count > 0)
        {
            await AbortAsync(pr, failed.Count > 0 ? string.Join("; ", failed) : $"no commit answer from {string.Join(",", pending.Select(h => Short(h!.ServerId)))}", ct);
            return;
        }
        // [T0] only rooms every home took (an aborted offer is not a match). [2026-11-23 fed-release] on disk before the
        // room starts here (crash safety), not on the next tick.
        _watch?.RecordNow(record);
        _mm.HostCommit(pr.OfferId, _clock());
    }

    private async Task AbortAsync(CrossProposal pr, string reason, CancellationToken ct)
    {
        _mm.HostAbort(pr.OfferId, _clock(), reason);
        await SendAbortsAsync(pr, ct);
    }

    private async Task SendAbortsAsync(CrossProposal pr, CancellationToken ct)
    {
        await Task.WhenAll(pr.Homes.Select(async kv =>
        {
            var h = Peer(kv.Key);
            if (h is null) return;
            var supportsRetry = h.Descriptor?.Caps.Contains("fed-failed-room-retry-v1") == true;
            if (pr.RetryFailure && !pr.RoomDead && !supportsRetry) return;
            var body = new JsonObject
            {
                ["offerId"] = pr.OfferId, ["host"] = SelfId,
                ["tickets"] = new JsonArray(kv.Value.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            };
            if (pr.RoomDead)
            {
                // [2026-12-10 no-show seat] the room was dropped after the commit; older homes ignore both fields
                body["dead"] = pr.RoomId;
                body["noshow"] = new JsonArray(kv.Value.Where(pr.NoShowTickets.Contains).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                var nr = pr.NoRelaySeats.Where(x => kv.Value.Any(t => x.StartsWith(t + "/", StringComparison.Ordinal))).ToList();
                if (nr.Count > 0) body["norelay"] = new JsonArray(nr.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                var ns = pr.NoShowSeats.Where(x => kv.Value.Any(t => x.StartsWith(t + "/", StringComparison.Ordinal))).ToList();
                if (ns.Count > 0) body["noshowseats"] = new JsonArray(ns.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
            }
            if (pr.RetryFailure && supportsRetry)
            {
                body["retry"] = pr.RoomId;
                body["retryRelease"] = pr.RetryRelease;
                body["retryExcluded"] = new JsonArray(kv.Value.Where(pr.RetryExcludedTickets.Contains).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                body["retryPairs"] = new JsonArray(pr.RetryPairs.Select(x => (JsonNode)new JsonObject
                    { ["a"] = x.A, ["b"] = x.B, ["keyA"] = x.KeyA, ["keyB"] = x.KeyB }).ToArray());
            }
            for (var i = 0; i < 3; i++)
            {
                var (ok, _, _) = await CallAsync(h, "/abort", body, _cfg.RequestTimeoutMs, ct);
                if (ok) return;
                try { await Task.Delay(300, ct); } catch (OperationCanceledException) { return; }
            }
        }));
    }

    /// <summary>Home side: a reservation outlived its time (the host went quiet). Ask the host: committed -> take the
    /// room; still deciding -> wait a little more (max 3 times); aborted / unknown / unreachable -> search again.</summary>
    private async Task ResolveReservationsAsync(CancellationToken ct)
    {
        foreach (var (ticket, offer, host) in _mm.ExpiredReservations(_clock()))
        {
            var p = Peer(host);
            var tries = _resolveTries.AddOrUpdate(offer, 1, (_, n) => n + 1);
            if (p is null) { _mm.AbortTicket(ticket, offer, host, _clock()); continue; }
            var (ok, reply, _) = await CallAsync(p, "/status", new JsonObject { ["offerId"] = offer }, _cfg.RequestTimeoutMs, ct);
            var state = ok ? Str(reply?["state"]) : null;
            List<Matchmaker.RoomClient>? roster = null;
            uint roomId = 0;
            List<SeatExport>? seats = null;
            if (state == "committed")
            {
                // a signed but malformed "committed" answer is as good as "unknown": release the reservation below
                try
                {
                    roster = ParseRoster(reply?["clients"] as JsonArray);
                    roomId = (uint?)reply?["roomId"] ?? 0;
                    seats = SeatsFrom(reply?["seats"] as JsonArray);
                }
                catch (Exception ex) when (IsMalformed(ex)) { roster = null; state = "malformed"; }
            }
            if (state == "committed" && roster is not null)
            {
                _mm.CommitTicket(ticket, offer, host, roomId, roster, _clock());
                _mm.CurSetSeats(roomId, host, seats);
                _resolveTries.TryRemove(offer, out _);
            }
            else if ((state is "offering" or "committing" || !ok) && tries < 3) _mm.ExtendReservation(ticket, offer, _clock() + 2);
            else
            {
                _mm.AbortTicket(ticket, offer, host, _clock());
                _resolveTries.TryRemove(offer, out _);
                _log?.Invoke($"federation: reservation {offer[..8]} for {Short(host)} released ({state ?? "host unreachable"})");
            }
        }
    }

    private static string Short(string id) => id.Length > 10 ? id[..10] : id;

    // ===================== [2026-12-13 master-list peers] =====================

    /// <summary>One server from a trusted master list: its federation id (pins its key), name, public matchmaker endpoint
    /// and the host its descriptor endpoint must be on (null = not checked).</summary>
    public sealed record MasterListEntry(string ServerId, string Name, string Endpoint, string? Host);

    private bool EndpointHostOk(FedPeer p, FedDescriptorInfo info)
    {
        if (!p.Auto || p.MasterListHost is not { Length: > 0 } host) return true;
        return Uri.TryCreate(info.Endpoint, UriKind.Absolute, out var u) && string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Apply one poll of the trusted master lists. Listed servers that are not peers yet become auto peers (live, no
    /// restart); static Federation.Peers are only marked as listed. With <paramref name="complete"/> (every master answered),
    /// listed peers that are missing count a missed poll, and an auto peer is dropped after DropAfterMissedPolls of them. A
    /// failed or partial poll never drops anyone. Returns the ids added and removed (transitions are logged once).</summary>
    public (List<string> Added, List<string> Removed) ApplyMasterList(IReadOnlyList<MasterListEntry> listed, bool complete, string source = "master list")
    {
        var o = _cfg.MasterListPeers;
        var added = new List<string>();
        var removed = new List<string>();
        var exclude = new HashSet<string>(o.ExcludeServerIds.Select(x => (x ?? "").Trim()), StringComparer.Ordinal);
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var l in listed)
            {
                if (l.ServerId == SelfId || exclude.Contains(l.ServerId) || !MasterListPeerSync.IsFedId(l.ServerId) || !seen.Add(l.ServerId)) continue;
                if (_peers.TryGetValue(l.ServerId, out var p))
                {
                    p.OnMasterList = true;
                    p.MissedPolls = 0;
                    p.MissingSince = null;
                    if (l.Endpoint.Length > 0) p.MasterListEndpoint = l.Endpoint;
                    if (!p.Auto) continue;
                    if (l.Name.Length > 0) p.Name = l.Name;
                    if (p.MasterListHost != l.Host)
                    {
                        p.MasterListHost = l.Host;
                        if (p.Descriptor is { } d && !EndpointHostOk(p, d)) { p.Descriptor = null; p.Compatible = false; p.Incompatible = null; }
                        p.RefetchDescriptor = true;
                        p.NextDescriptorAt = 0;
                    }
                    continue;
                }
                if (_peers.Values.Count(x => x.Auto) >= Math.Max(0, o.MaxPeers)) continue;
                _peers[l.ServerId] = new FedPeer
                {
                    ServerId = l.ServerId, Name = l.Name, Enabled = true, Auto = true, OnMasterList = true,
                    MasterListHost = l.Host, MasterListEndpoint = l.Endpoint, RefetchDescriptor = true,
                };
                added.Add(l.ServerId);
            }
            // an excluded server that was auto-added earlier goes at once
            foreach (var p in _peers.Values.Where(p => p.Auto && exclude.Contains(p.ServerId)).ToList())
            {
                _peers.Remove(p.ServerId);
                removed.Add(p.ServerId);
            }
            if (complete)
                foreach (var p in _peers.Values.Where(p => p.OnMasterList && !seen.Contains(p.ServerId)).ToList())
                {
                    var nowT = _clock();
                    p.MissingSince ??= nowT;
                    if (++p.MissedPolls < Math.Max(1, o.DropAfterMissedPolls)) continue;
                    if (nowT - p.MissingSince.Value < Math.Max(0, o.DropGraceSeconds)) continue;   // [2026-12-13 fed sim] a restart is a short absence
                    p.OnMasterList = false;
                    p.MissedPolls = 0;
                    p.MissingSince = null;
                    if (!p.Auto) continue;   // static peers stay: only their "listed" mark goes
                    _peers.Remove(p.ServerId);
                    removed.Add(p.ServerId);
                }
        }
        // [2026-12-13 fed sim] a removed peer's queued tickets go at once (as on a pause), not after the ticket TTL
        foreach (var id in removed) _mm.IngestTickets(id, Array.Empty<FedTicketIn>(), _clock(), 0);
        foreach (var id in added) _log?.Invoke($"federation: auto peer {Short(id)} added from the {source} (its descriptor is checked before use)");
        foreach (var id in removed) _log?.Invoke($"federation: auto peer {Short(id)} removed (no longer on the {source})");
        return (added, removed);
    }

    /// <summary>[2026-12-13 master-list peers] Is this peer allowed to use shared friends as a gateway: ShareFriends on, the
    /// peer listed on a trusted master list at the last good poll, and its key known from a verified descriptor.</summary>
    public bool IsFriendsGateway(string? id) =>
        _cfg.Enabled && _cfg.MasterListPeers.Enabled && _cfg.MasterListPeers.ShareFriends && id is { Length: > 0 } &&
        Peer(id) is { Enabled: true, OnMasterList: true, Descriptor: not null };

    /// <summary>The master-list peer whose listed (or descriptor) endpoint is on this host, when exactly one is.</summary>
    public string? MasterListPeerByHost(string host)
    {
        bool On(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && string.Equals(u.Host, host, StringComparison.OrdinalIgnoreCase);
        var hits = Peers.Where(p => p.OnMasterList && p.Descriptor is not null && (On(p.MasterListEndpoint) || On(p.Descriptor.Endpoint))).ToList();
        return hits.Count == 1 ? hits[0].ServerId : null;
    }

    /// <summary>Headers that sign one shared-friends call to <paramref name="audience"/> with this server's federation key
    /// (same scheme as peer calls: method, audience, path + query, time, nonce and body hash).</summary>
    public Dictionary<string, string> SignFriendsRequest(string audience, string method, string pathAndQuery, byte[] body)
    {
        var ts = _utc().ToUnixTimeSeconds();
        var nonce = FedSigning.NewNonce();
        return new Dictionary<string, string>
        {
            [FedSigning.HeaderServer] = SelfId, [FedSigning.HeaderAudience] = audience,
            [FedSigning.HeaderTimestamp] = ts.ToString(System.Globalization.CultureInfo.InvariantCulture), [FedSigning.HeaderNonce] = nonce,
            [FedSigning.HeaderSignature] = _key.Sign(FedSigning.RequestString(method, audience, pathAndQuery, ts, nonce, body)),
        };
    }

    /// <summary>Authority side: the master-list peer that signed this shared-friends call, or null (and why).</summary>
    public string? VerifyFriendsGateway(string method, string pathAndQuery, IReadOnlyDictionary<string, string> headers, byte[] body, out string error)
    {
        string H(string k) => headers.TryGetValue(k, out var v) ? v : "";
        var from = H(FedSigning.HeaderServer);
        error = "";
        if (!IsFriendsGateway(from)) { error = "not a master-list peer with shared friends"; return null; }
        var p = Peer(from)!;
        var nonce = H(FedSigning.HeaderNonce);
        if (H(FedSigning.HeaderAudience) != SelfId || !long.TryParse(H(FedSigning.HeaderTimestamp), out var ts) || !FedSigning.NonceOk(nonce))
        { error = "bad headers"; return null; }
        var now = _utc();
        if (Math.Abs(now.ToUnixTimeSeconds() - ts) > _cfg.MaxClockSkewSeconds) { error = "clock"; return null; }
        if (p.Descriptor is not { } d || !FedKey.Verify(d.PublicSpki, FedSigning.RequestString(method, SelfId, pathAndQuery, ts, nonce, body), H(FedSigning.HeaderSignature)))
        { Interlocked.Increment(ref AuthFailures); p.AuthFailures++; error = "bad signature"; return null; }
        if (!UseNonce(from, nonce, now)) { error = "replay"; return null; }
        return from;
    }

    /// <summary>Operator / status view (no addresses of players, no keys).</summary>
    public JsonObject StatusJson()
    {
        var c = _mm.FedCounters();
        var now = _clock();
        var peers = new JsonArray();
        foreach (var p in Peers)
            peers.Add(new JsonObject
            {
                ["serverId"] = p.ServerId, ["name"] = p.Descriptor?.Name ?? p.Name, ["enabled"] = p.Enabled, ["compatible"] = p.Compatible,
                ["incompatible"] = p.Incompatible, ["up"] = now - p.LastOutOk <= _cfg.PeerDownAfterSeconds,
                ["heardFrom"] = now - p.LastInOk <= _cfg.PeerDownAfterSeconds, ["hopRttMs"] = p.HopRttMs is double h ? Math.Round(h) : null,
                ["hosting"] = MayHostWith(p.ServerId), ["version"] = p.Descriptor?.Version, ["error"] = p.LastError,
                // [2026-12-13 auto-pause] paused = it runs another server version; reachable = its descriptor answered lately (the poll that ends the pause)
                ["paused"] = p.Paused, ["pauseReason"] = p.PauseReason, ["pausedSince"] = p.PausedSince?.ToString("o"),
                ["reachable"] = now - p.LastDescriptorOk <= Math.Max(_cfg.PausedPollSeconds * 3, 60),
                ["ticketsIn"] = p.TicketsIn, ["ticketsOut"] = p.TicketsOut, ["offers"] = p.Offers, ["offersAcked"] = p.OffersAcked,
                ["authFailures"] = p.AuthFailures, ["remoteTickets"] = _mm.RemoteTicketCount(p.ServerId),
                ["roomData"] = new JsonObject { ["out"] = p.RoomDataOut, ["in"] = p.RoomDataIn, ["dropped"] = p.RoomDataDropped, ["failed"] = p.RoomDataFailed },
                ["auto"] = p.Auto, ["onMasterList"] = p.OnMasterList,
            });
        return new JsonObject
        {
            ["serverId"] = SelfId, ["sharedQueues"] = SharedQueues, ["crossAfterSeconds"] = _cfg.CrossServerAfterSeconds,
            ["qualityFallbackRooms"] = _mm.QualityFallbackRooms,
            ["version"] = Version, ["requireMatchingVersion"] = _cfg.RequireMatchingVersion, ["requireSameBuild"] = _cfg.RequireSameBuild,
            ["pausedPeers"] = Peers.Count(p => p.Enabled && p.Paused),
            ["remoteTickets"] = c.Remote, ["pendingRooms"] = c.Pending, ["proposed"] = c.Proposed, ["committed"] = c.Committed,
            ["aborted"] = c.Aborted, ["homeCommits"] = c.HomeCommits, ["yields"] = c.Yields, ["peers"] = peers,
            ["rooms"] = new JsonObject   // [room federation]
            {
                ["enabled"] = SharedQueues && _cfg.SharedRooms, ["ticketsIn"] = _mm.FedRoomTicketsIn, ["ticketsOut"] = _mm.FedRoomTicketsOut,
                ["matches"] = _mm.FedRoomRooms, ["closedOnHome"] = _mm.FedRoomGone, ["homeDownFallbacks"] = _mm.FedRoomFallbacks,
            },
            ["inStore"] = new JsonObject   // [2026-11-25 in-store federation]
            {
                ["enabled"] = _mm.FedInStore, ["ticketsIn"] = _mm.FedInStoreTicketsIn, ["matches"] = _mm.FedInStoreRooms,
                ["peers"] = Peers.Count(p => p.Descriptor?.Caps.Contains(FedCaps2.InStore) == true),
            },
            ["matchLog"] = _watch?.StatusJson() ?? new JsonObject { ["enabled"] = false },   // [T0]
            ["roomData"] = new JsonObject   // [2026-12-13 room data flood]
            {
                ["out"] = Interlocked.Read(ref _rdOut), ["in"] = Interlocked.Read(ref _rdIn), ["dropped"] = Interlocked.Read(ref _rdDropped),
                ["echoesIgnored"] = _mm.RoomDataEchoes, ["passedOnAsHost"] = _mm.RoomDataForwarded,
                ["perPeerPerSecond"] = Math.Max(1, _cfg.RoomDataPerSecondPerPeer),
            },
        };
    }
}
