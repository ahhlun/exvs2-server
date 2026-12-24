using System.Security.Cryptography;
using System.Text;
using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>[federation F2/F3] Another server's search ticket, as held by a queue host.</summary>
public sealed class RemoteTicket
{
    public string Home = "";
    public string TicketId = "";
    /// <summary>One per client of the entry (the home's view of each player's connection; unwidened).</summary>
    public PlayerConn[] Conns = Array.Empty<PlayerConn>();
    /// <summary>[2026-11-20 current room] The home's public profile of each player (name, flair), for the room view; empty from older homes.</summary>
    public SeatProfile?[] Pubs = Array.Empty<SeatProfile?>();
    /// <summary>[2026-12-05 hook lock] The home's hook / bngrw.dll / lmgrw.dll key per client ("" = unknown); null from homes that don't send it (all unknown).</summary>
    public string[]? HookKeys;
    public string[]? CardDllKeys;
    public string[]? LmDllKeys;
    /// <summary>[2026-12-13] The home's netcode settings fingerprint ("n1-" + 16 hex) per client ("" = unknown); null from peers that don't send it.</summary>
    public string[]? NetcodeProfiles;
    /// <summary>[2026-12-13] The home's reported Client version per client ("" = unknown); null from peers that don't send it.</summary>
    public string[]? ClientVersions;
    public double ExpiresAt;
}

/// <summary>[federation] One search ticket this server exports to its peers (no card data: the EntryMatching the
/// cabinet sent, its wait, and the home's connection view of each player).</summary>
public sealed record FedTicketOut(string TicketId, byte[] Entry, double Waited, PlayerConn[] Conns, string[] TagHashes, SeatProfile?[]? Pubs = null)
{
    public double? SearchAge { get; init; }
    public FailedPairAvoidance[] FailedPairs { get; init; } = Array.Empty<FailedPairAvoidance>();
    /// <summary>[2026-11-23 room federation] A search in another server's custom room: sent to that home only.</summary>
    public string? OnlyTo { get; init; }
    /// <summary>[in-store federation] An in-store search: the shop's tag (sent only to peers that share in-store queues).</summary>
    public string? ShopTag { get; init; }
    /// <summary>[2026-12-05 hook lock] Hook / bngrw.dll / lmgrw.dll key per client ("" = unknown), sent only while the hook lock is on here.</summary>
    public string[]? HookKeys { get; init; }
    public string[]? CardDllKeys { get; init; }
    public string[]? LmDllKeys { get; init; }
    /// <summary>[2026-12-13] Netcode settings fingerprint per client ("" = unknown). Always sent when this server can look it up; peers that predate it ignore it.</summary>
    public string[]? NetcodeProfiles { get; init; }
    /// <summary>[2026-12-13] Client version per client ("" = unknown), for the peer's NetcodeCheck.MinClientVersion.</summary>
    public string[]? ClientVersions { get; init; }
}

/// <summary>[federation] A ticket as received from a peer (already parsed).</summary>
public sealed record FedTicketIn(string TicketId, Request.EntryMatching Entry, double Waited, PlayerConn[] Conns, string[] TagHashes, SeatProfile?[]? Pubs = null)
{
    public double? SearchAge { get; init; }
    public FailedPairAvoidance[] FailedPairs { get; init; } = Array.Empty<FailedPairAvoidance>();
    /// <summary>[in-store federation] The home's shop tag for an in-store search (null from older peers).</summary>
    public string? ShopTag { get; init; }
    /// <summary>[2026-12-05 hook lock] The home's hook / bngrw.dll / lmgrw.dll key per client (null from older peers or a home with the lock off).</summary>
    public string[]? HookKeys { get; init; }
    public string[]? CardDllKeys { get; init; }
    public string[]? LmDllKeys { get; init; }
    /// <summary>[2026-12-13] The home's netcode fingerprint per client (null from older peers).</summary>
    public string[]? NetcodeProfiles { get; init; }
    /// <summary>[2026-12-13] The home's Client version per client (null from older peers).</summary>
    public string[]? ClientVersions { get; init; }
}

/// <summary>[federation] A cross-server room this server is hosting (two-phase: offer, commit / abort).</summary>
public sealed class CrossProposal
{
    public string OfferId = "";
    public uint RoomId;
    public uint World;
    public string WorldName = "";
    public double At;
    public List<Matchmaker.RoomClient> Clients = new();
    /// <summary>home server id -> its ticket ids in this room</summary>
    public Dictionary<string, List<string>> Homes = new();
    public List<Matchmaker.Unit> Local = new();
    public List<Matchmaker.Unit> Remote = new();
    /// <summary>offering, committing, committed, aborted</summary>
    public string State = "offering";
    public double DecidedAt;
    public string Reason = "";
    /// <summary>(team, gid) per human for the signed match record; gid = "{homeServerId}/{wire am_id}".</summary>
    public List<(uint Team, string Gid)> Sides = new();
    /// <summary>[room federation] Custom room this match is for (0 = a public-queue cross match).</summary>
    public long CustomRoomId;
    /// <summary>[2026-12-10 no-show seat] The host dropped this committed room: the abort that goes to the homes says so.</summary>
    public bool RoomDead;
    public bool RetryFailure;
    public bool RetryRelease;
    public HashSet<string> RetryExcludedTickets = new();
    public FailedPairNotice[] RetryPairs = Array.Empty<FailedPairNotice>();
    /// <summary>[2026-12-10 no-show seat] The tickets whose seat did not show up (the rest of the room's tickets showed up).</summary>
    public HashSet<string> NoShowTickets = new();
    /// <summary>[2026-12-10 relay support] "ticket/seat": the no-show seats (index among that ticket's clients) whose hook has no relay support.</summary>
    public HashSet<string> NoRelaySeats = new();
    /// <summary>[2026-12-10 team partner] "ticket/seat": the no-show seats (index among that ticket's clients), so a team's leader is not struck for its partner.</summary>
    public HashSet<string> NoShowSeats = new();
}

public enum ReserveAnswer { Ack, Gone, Matched, Reserved }

public sealed partial class Matchmaker
{
    // ---- configuration (set by FederationNode) ----
    public bool FedEnabled { get; set; }
    public string FedSelfId { get; set; } = "";
    /// <summary>Local first: a search is offered to peers (and a local search may take a peer's ticket) only after this wait.</summary>
    public double CrossAfterSeconds { get; set; } = 10;
    /// <summary>Room ids of hosted cross-server rooms: high bit + this block (12 bits) + a sequence, so they never meet
    /// a local room id on either server.</summary>
    public uint FedRoomBlock { get; set; }
    /// <summary>Wire blocks of the other peers (not the sender): a ticket may not carry their cards, or ours (FedRoomBlock).</summary>
    public Func<IReadOnlyCollection<int>>? FedPeerBlocks { get; set; }
    /// <summary>True when this server should host rooms with tickets from that home (lower server id hosts; the
    /// other side hosts when the lower one can't hear it).</summary>
    public Func<string, bool>? FedMayHostWith { get; set; }
    /// <summary>Server-to-server RTT (ms) to that peer; null = unknown.</summary>
    public Func<string, double?>? FedHopRttMs { get; set; }
    /// <summary>Estimated pair RTT cap for cross-server pairs (ms, 0 = off). Dropped at the last widening step.</summary>
    public double MaxCrossPairRttMs { get; set; }
    /// <summary>Pair-RTT thresholds (ms) for 5/4/3/2 "pair bars" of a cross-server pair: the per-player bar thresholds
    /// doubled (two players' RTTs add up).</summary>
    public double[] PairBarsRttMs { get; set; } = { 80, 160, 260, 400 };
    /// <summary>Widening steps used for cross pairs when this server has no connection filter of its own.</summary>
    public double[] FedDefaultWidenSteps { get; set; } = { 60, 120 };
    public double FedReserveSeconds { get; set; } = 8;
    public double FedTicketTtl { get; set; } = 6;
    public double FedProposalTimeout { get; set; } = 15;
    public int FedMaxRemotePerHome { get; set; } = 400;

    // ---- [2026-11-23 room federation] custom rooms across servers ----
    /// <summary>Custom rooms work across peers: a search in a room is matched on the room's home server (the server
    /// whose wire block is in the room id), with the normal cross-server offer / commit. Needs <see cref="FedEnabled"/>.</summary>
    public bool FedRooms { get; set; } = true;
    /// <summary>Room id -> the peer that keeps that room, when it is another server's room and that peer can be reached
    /// now (null = our own room, an older single-server id, an unknown block, or the home is down).</summary>
    public Func<long, string?>? FedRoomHome { get; set; }
    /// <summary>Home side: is this one of our rooms and open now? (null = any id with our block counts as open)</summary>
    public Func<long, bool>? FedRoomOpenHere { get; set; }
    /// <summary>True when this server can reach that peer now (room tickets: the room's home always hosts).</summary>
    public Func<string, bool>? FedReach { get; set; }
    public int FedRoomTicketsIn, FedRoomTicketsOut, FedRoomRooms, FedRoomGone, FedRoomFallbacks;

    public int FedProposed, FedCommitted, FedAborted, FedHomeCommits, FedYields;

    // ---- [2026-12-11 offer race] two servers that want the same players back off for a moment ----
    /// <summary>After an offer from here was given up because another server wanted the same players (this server yielded to a
    /// lower-id host, or a home answered "reserved"), the other servers' tickets of that offer are not offered from here again for
    /// a random time between these two values (seconds). 0 = off (default here; the config defaults are 1 and 3). Taipei, Dec 11
    /// (CrossServerAfterSeconds 0): 5 offers for the same players in 6 s, each one yielded to a lower-id host.</summary>
    public double OfferRaceBackoffMinSeconds { get; set; }
    public double OfferRaceBackoffMaxSeconds { get; set; }
    /// <summary>Random value in [0, 1) for the backoff (tests set a fixed one).</summary>
    public Func<double>? OfferRaceRandom { get; set; }
    /// <summary>Offers given up for a race since start (diagnostics / tests).</summary>
    public int OfferRaceBackoffs { get; private set; }
    /// <summary>(home, ticket) of another server's search -> not offered from here until then.</summary>
    private readonly Dictionary<(string Home, string Ticket), double> _offerBackoff = new();

    /// <summary>True for "yielded to lower-id host .." and for "offer refused: .. reserved ..".</summary>
    internal static bool IsOfferRace(string reason) =>
        reason.StartsWith("yielded to lower-id host", StringComparison.Ordinal) ||
        (reason.StartsWith("offer refused", StringComparison.Ordinal) && reason.Contains("reserved", StringComparison.Ordinal));

    /// <summary>Under _gate: the offer lost a race; its remote tickets wait a short random time before this server offers them again.</summary>
    private void NoteOfferRace(CrossProposal p, double now)
    {
        if (OfferRaceBackoffMaxSeconds <= 0 || p.Remote.Count == 0) return;
        var lo = Math.Max(0, Math.Min(OfferRaceBackoffMinSeconds, OfferRaceBackoffMaxSeconds));
        var r = Math.Clamp(OfferRaceRandom?.Invoke() ?? Random.Shared.NextDouble(), 0, 1);
        var wait = lo + (OfferRaceBackoffMaxSeconds - lo) * r;
        foreach (var u in p.Remote.Where(x => x.Remote != null))
        {
            var k = (u.Remote!.Home, u.Remote.TicketId);
            _offerBackoff[k] = Math.Max(_offerBackoff.GetValueOrDefault(k), now + wait);
        }
        if (_offerBackoff.Count > 4096)
            foreach (var k in _offerBackoff.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _offerBackoff.Remove(k);
        OfferRaceBackoffs++;
        Log?.Invoke($"XMATCH-BACKOFF offer={p.OfferId[..8]} room={p.RoomId} tickets={p.Remote.Count} wait={wait:0.0#}s: another server wanted " +
                    "the same players; not offered from here again until then");
    }

    private bool InOfferBackoff(Unit u, double now) =>
        _offerBackoff.Count > 0 && u.Remote != null && _offerBackoff.TryGetValue((u.Remote.Home, u.Remote.TicketId), out var until) && now < until;

    // ---- [2026-11-25 in-store federation] one shop's cabinets on different matchmakers ----
    /// <summary>
    /// Off by default (Federation.SharedInStore). In-store searches (worlds 15 / 16) of a shop known by its public IP or a
    /// configured shop key go to peers that also share in-store queues, at once (no local-first wait), with the shop's
    /// tag. The normal cross-server offer / commit (lower server id hosts) then puts one shop's cabinets in one room
    /// whichever matchmaker each cab uses. Only the same shop meets (the tag is in the key); full 4-human rooms only.
    /// </summary>
    public bool FedInStore { get; set; }
    public int FedInStoreTicketsIn, FedInStoreRooms;

    /// <summary>[in-store federation] Local pass (under _gate): this in-store bucket has peers' searches of the same shop
    /// and together they are at least 4 humans, so the cross pass (not a short-handed local room) should place them.</summary>
    private bool InStoreCrossHold(List<Unit> bucket, double now)
    {
        if (!FedInStore || bucket.Count == 0 || bucket[0].ShopTag == null || !InStoreWorlds.Contains(bucket[0].World)) return false;
        var key = BucketKey(bucket[0]);
        var remote = _remote.Values.Where(r => r.Remote!.ExpiresAt > now && r.Reserved == null && BucketKey(r) == key).ToList();
        if (remote.Count == 0) return false;
        var humans = bucket.Where(u => u.Reserved == null).Sum(u => u.Humans.Count()) + remote.Sum(u => u.Humans.Count());
        if (humans < 4) return false;
        foreach (var u in bucket.Where(u => !u.InStoreHoldLogged))
        {
            u.InStoreHoldLogged = true;
            Log?.Invoke($"INSTORE-FED hold {u.WorldName} nodes=[{string.Join(",", u.NodeIds)}] shop={u.ShopTag![..8]}: {humans} humans of this shop " +
                        $"searching here and on {remote.Select(r => r.Remote!.Home).Distinct().Count()} peer(s); no short-handed room, waiting for the cross-server room");
        }
        return true;
    }

    private bool FedInStoreUnit(Unit u) =>
        FedInStore && InStoreWorlds.Contains(u.World) && u.ShopTag != null && u.CustomRoomId == 0 && !u.Pair && !u.OneOnOne;

    private readonly Dictionary<(string Home, string Ticket), Unit> _remote = new();
    private readonly Dictionary<string, Unit> _exported = new();
    private readonly Dictionary<string, CrossProposal> _proposals = new();
    private readonly Queue<CrossProposal> _newProposals = new();
    private readonly Queue<CrossProposal> _yieldAborts = new();
    // keyed by (offer, ticket): one offer can hold several of our tickets (two solos from here in one room)
    private readonly Dictionary<(string Offer, string Ticket), (uint RoomId, string Ticket, double At, Room Room, string Host)> _homeCommits = new();
    /// <summary>[2026-11-23 fed-lab S6] Cross-server room ids are block + a 19-bit sequence. Starting the sequence at 0 on
    /// every boot reused the previous boot's room ids right after a restart, so the match log (and the confirmed
    /// leaderboard), which match claims by room id, attached claims for the new room to the old match. Seeded from the
    /// clock in seconds instead: a later boot starts past every id the earlier one used unless that boot made more than
    /// one cross room per second on average; the sequence wraps after about 6 days, well past a claim window.</summary>
    internal static Func<uint> FedRoomSeqSeed { get; set; } = () => (uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() & 0x7FFFF);
    private uint _fedRoomSeq = FedRoomSeqSeed();

    public static string FedTagHash(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("exvs2-tag-v1|" + code.Trim().ToUpperInvariant()))).ToLowerInvariant();

    public static bool IsFedRoomId(uint roomId) => (roomId & 0x80000000u) != 0;

    private static bool IsCrossPair(Unit a, Unit b) => a.Remote != null || b.Remote != null;

    /// <summary>[room federation] One of this server's own federated rooms (our block in the id).</summary>
    public bool IsOwnFedRoom(long roomId) =>
        FedEnabled && FedRooms && FedRoomBlock > 0 && CustomRoomStore.BlockOfRoom(roomId) == (FedRoomBlock & 0xFFFu);

    /// <summary>[room federation] The peer to send this local search to (its custom room lives there), or null.</summary>
    private string? ForwardHome(Unit u, double now)
    {
        if (!FedEnabled || !FedRooms || u.Remote != null || u.CustomRoomId <= 0 || u.RoomGone || !IsCustomRoomWorld(u.World)) return null;
        var block = CustomRoomStore.BlockOfRoom(u.CustomRoomId);
        if (block == 0 || block == (FedRoomBlock & 0xFFFu)) return null;
        string? home = null;
        try { home = FedRoomHome?.Invoke(u.CustomRoomId); } catch (Exception) { }
        if (home == null)
        {
            if (!u.RoomHomeDownLogged)
            {
                u.RoomHomeDownLogged = true;
                FedRoomFallbacks++;
                Log?.Invoke($"ROOM-FED room={u.CustomRoomId} nodes=[{string.Join(",", u.NodeIds)}]: the room's home (block {block}) is not a " +
                            "reachable peer; searching on this server only");
            }
            return null;
        }
        if (u.RoomHomeDownLogged) { u.RoomHomeDownLogged = false; Log?.Invoke($"ROOM-FED room={u.CustomRoomId} nodes=[{string.Join(",", u.NodeIds)}]: home {Short(home)} reachable again"); }
        return home;
    }

    /// <summary>[room federation] A local search that waits for its room's home server (never matched here).</summary>
    private bool IsForwarded(Unit u, double now) => ForwardHome(u, now) != null;

    /// <summary>[room federation] The home said these tickets' room is closed (expired, reset, or closed by its owner):
    /// they stop going to the home and search on this server only, like a room before federation.</summary>
    public void FedRoomsGone(string home, IEnumerable<string> ticketIds)
    {
        lock (_gate)
            foreach (var t in ticketIds)
                if (_exported.TryGetValue(t, out var u) && !u.RoomGone && u.Room == null)
                {
                    u.RoomGone = true;
                    FedRoomGone++;
                    Log?.Invoke($"ROOM-FED room={u.CustomRoomId} nodes=[{string.Join(",", u.NodeIds)}]: closed on its home {Short(home)} " +
                                "(expired, daily reset or closed); searching on this server only");
                }
    }

    private static string HomeOf(Unit u, string self) => u.Remote?.Home ?? self;

    private IReadOnlyList<double> CrossWidenSteps => ConnFilterWidenSteps is { Length: > 0 } s ? s : FedDefaultWidenSteps;

    private double? HopBetween(Unit a, Unit b)
    {
        var ha = HomeOf(a, FedSelfId);
        var hb = HomeOf(b, FedSelfId);
        if (ha == hb) return 0;
        double? Hop(string h) => h == FedSelfId ? 0 : FedHopRttMs?.Invoke(h);
        var x = Hop(ha);
        var y = Hop(hb);
        return x is null || y is null ? null : x + y;
    }

    public int PairBars(double? pairRttMs)
    {
        if (pairRttMs is null) return 0;
        var r = pairRttMs.Value;
        var t = PairBarsRttMs;
        return r <= t[0] ? 5 : r <= t[1] ? 4 : r <= t[2] ? 3 : r <= t[3] ? 2 : 1;
    }

    /// <summary>
    /// Connection rules for a pair that involves another server's player. Always on (a peer's player keeps their filter
    /// even if this host has no filter of its own), same rules as the local filter: link kind both ways, minimum bars both
    /// ways, region, widening at the steps (60 s / 120 s by default) unless a player chose never to widen. Bars are also
    /// checked against the PAIR estimate: A's RTT to its home + server-to-server hop + B's RTT to its home (an upper
    /// bound of the direct path), converted with <see cref="PairBarsRttMs"/>. Unknown RTT fails any minimum.
    /// </summary>
    private bool CrossConnAllowed(Unit a, Unit b, double now)
    {
        // [in-store federation] one shop's cabinets share one LAN: the server hop says nothing about their link
        if (a.ShopTag != null && a.ShopTag == b.ShopTag && InStoreWorlds.Contains(a.World)) return true;
        if (a.Pair && b.Pair && a.World == OnlineTagWorld && b.World == OnlineTagWorld) return true;
        if (PlayerCreatedRoom(a, b)) return true;
        if (IgnoreQualityLimits(a, b, now)) return ExplicitPrefsAllowed(a, b, now, cross: true);
        var waited = now - Math.Min(a.Created, b.Created);
        if (ConnFilterEnabled && ConnFilterWidenAfter > 0 && waited >= ConnFilterWidenAfter) return ExplicitPrefsAllowed(a, b, now, cross: true);
        var steps = CrossWidenSteps;
        var ca = UnitConn(a, now, steps);
        var cb = UnitConn(b, now, steps);
        var nSteps = steps.Count(s => s > 0);
        var level = ConnectionFilter.WidenLevel(waited, steps);
        var hop = HopBetween(a, b);
        double? pair = ca.RttMs is null || cb.RttMs is null || hop is null ? null : ca.RttMs + cb.RttMs + hop;
        var need = Math.Max(ca.MinBars, cb.MinBars);
        var pairBarsOk = need <= 0 || PairBars(pair) >= need;
        var capOn = MaxCrossPairRttMs > 0 && (nSteps == 0 || level < nSteps);
        var capOk = !capOn || pair is null || pair <= MaxCrossPairRttMs;
        var localCapOn = ConnFilterMaxPairRttMs > 0 && (nSteps == 0 || level < nSteps);
        var localCapOk = !localCapOn || pair is null || pair <= ConnFilterMaxPairRttMs;
        var ok = ConnectionFilter.PairAllowed(ca, cb) && ConnectionFilter.BarsAllowed(ca, cb) && pairBarsOk &&
                 ConnectionFilter.RegionAllowed(ca, cb) && capOk && localCapOk;
        if (!ok)
        {
            ConnFilterBlocks++;
            var key = (Math.Min(a.LeaderNode, b.LeaderNode) | 0x80000000u, Math.Max(a.LeaderNode, b.LeaderNode));
            if (_connLogged.Count > 4096) _connLogged.Clear();
            if (_connLogged.Add(key))
                Log?.Invoke($"conn-filter (cross): node={a.LeaderNode}@{Short(HomeOf(a, FedSelfId))} ({ConnectionFilter.Name(ca.Kind)} {ca.Bars}b min{ca.MinBars}b) " +
                            $"and node={b.LeaderNode}@{Short(HomeOf(b, FedSelfId))} ({ConnectionFilter.Name(cb.Kind)} {cb.Bars}b min{cb.MinBars}b) kept apart, " +
                            $"pair~{(pair is null ? "?" : $"{pair:0}ms")} ({PairBars(pair)}b){(capOk && localCapOk ? "" : " cap")}");
        }
        return ok;
    }

    private static string Short(string id) => id.Length > 10 ? id[..10] : id;

    /// <summary>
    /// A 2-human team whose cards are not all this server's: the partner lives on a peer, so the ticket
    /// must be exported at once (no <see cref="CrossAfterSeconds"/> wait). Otherwise the partner's home
    /// never sees the search (11:30 PT 2026-11-25: class-team on Taipei, leftover XMATCH room on LA).
    /// </summary>
    private bool IsSplitHomeTeam(Unit u)
    {
        if (!IsLoneDuo(u) || FedRoomBlock == 0) return false;
        var peers = FedPeerBlocks?.Invoke();
        var ours = (int)FedRoomBlock;
        foreach (var am in u.AmIds)
        {
            var b = (int)(am / (uint)PilotId.Block);
            if (b > 0 && b != ours && peers?.Contains(b) == true) return true;
        }
        // Shared/public card-server ids are not in any peer FedRoomBlock (live 2026-11-25:
        // wire blocks 2383/3055/3677, cab AMs in 2078/2131/2133/2146). A Group partner
        // who never IssueNodeId'd or entered here as Myclient lives on another home —
        // export immediately so that home can close leftover rooms (results-screen team-up).
        foreach (var c in u.Clients)
        {
            if (!Unit.IsHuman(c) || c.NodeId == 0) continue;
            if (!_localCabinets.Contains(c.NodeId)) return true;
        }
        return false;
    }

    private bool FedEligibleLocal(Unit u, double now) =>
        u.Remote == null && u.Room == null && u.Reserved == null && u.Entry != null && HumanFirstEligible(u, now) &&
        (u.CustomRoomId > 0 || !IsQuarantinedUnit(u, now)) && !Lagging(u, now) && (MinimizeHumanWait || !TeamCrossHeld(u, now)) && !HeldForTeammate(u, now) && u.Clients.All(Unit.IsHuman) &&
        (FedRoomUnit(u, now) || FedInStoreUnit(u) ||
         ((MinimizeHumanWait || IsSplitHomeTeam(u) || now - QueueSince(u) >= CrossAfterSeconds) &&
          !IsCustomRoomWorld(u.World) && !InStoreWorlds.Contains(u.World) && u.World != 17 && u.CustomRoomId == 0 &&
          !(u.Pair && u.World == OnlineTagWorld && u.Attr2 == 0 && u.TagCodes.Length == 0) &&
          !(u.Pair && u.Slots > 1) && !(u.OneOnOne && u.Slots > 1)));

    /// <summary>[room federation] A search in a federated custom room: ours (matched here with peers' tickets for it) or
    /// a reachable peer's (sent there). No local-first wait: a room is one bucket wherever its players are.</summary>
    private bool FedRoomUnit(Unit u, double now) =>
        u.CustomRoomId > 0 && IsCustomRoomWorld(u.World) && !u.Pair && !(u.OneOnOne && u.Slots > 1) &&
        (IsOwnFedRoom(u.CustomRoomId) || IsForwarded(u, now));

    // ================= home side: export =================

    /// <summary>Local searches that may go cross-server now (waited at least <see cref="CrossAfterSeconds"/>).</summary>
    public List<FedTicketOut> ExportTickets(double now)
    {
        var list = new List<FedTicketOut>();
        lock (_gate)
        {
            RetryPrune(now);
            if (!FedEnabled) return list;
            foreach (var u in _queue)
            {
                if (!FedEligibleLocal(u, now)) continue;
                string? onlyTo = null;
                if (u.CustomRoomId > 0 && IsCustomRoomWorld(u.World))
                {
                    onlyTo = ForwardHome(u, now);
                    if (onlyTo == null) continue;   // our own room: matched here, never sent out
                }
                if (u.FedTicketId == null)
                {
                    u.FedTicketId = Guid.NewGuid().ToString("N");
                    _exported[u.FedTicketId] = u;
                }
                var conns = u.Clients.Zip(u.Players).Select(x =>
                {
                    if (ConnectionOf is null || x.Second.BanapassportAmId == 0) return PlayerConn.Default;
                    try { return ConnectionOf(x.Second.BanapassportAmId); } catch (Exception) { return PlayerConn.Default; }
                }).ToArray();
                using var ms = new MemoryStream();
                ProtoBuf.Serializer.Serialize(ms, u.Entry!);
                list.Add(new FedTicketOut(u.FedTicketId, ms.ToArray(), Math.Round(now - QueueSince(u), 1), conns,
                    u.TagCodes.Select(FedTagHash).ToArray(), UnitProfiles(u, now)) { OnlyTo = onlyTo, ShopTag = FedInStoreUnit(u) ? u.ShopTag : null,
                    SearchAge = Math.Round(now - u.Created, 1), FailedPairs = ExportFailedPairs(u, now),
                    HookKeys = HookLockEnabled ? ExportHookKeys(u) : null,
                    CardDllKeys = HookLockEnabled ? ExportCardDllKeys(u) : null,
                    LmDllKeys = HookLockEnabled ? ExportLmDllKeys(u) : null,
                    NetcodeProfiles = ExportNetcodeProfiles(u), ClientVersions = ExportClientVersions(u) });
            }
            foreach (var k in _exported.Where(kv => !_queue.Contains(kv.Value) && kv.Value.Room == null).Select(kv => kv.Key).ToList())
                _exported.Remove(k);
        }
        return list;
    }

    // ================= host side: tickets =================

    /// <summary>Replace the set of tickets from <paramref name="home"/> (tickets held by an offer stay until it ends).
    /// <paramref name="wireBlock"/> &gt; 0: every am_id must be in that server's block (no impersonating another
    /// server's players). Returns how many were accepted.</summary>
    public int IngestTickets(string home, IReadOnlyList<FedTicketIn> tickets, double now, int wireBlock, ICollection<string>? roomGone = null)
    {
        var accepted = 0;
        lock (_gate)
        {
            if (!FedEnabled || home == FedSelfId) return 0;
            var seen = new HashSet<string>();
            foreach (var t in tickets.Take(FedMaxRemotePerHome))
            {
                if (string.IsNullOrEmpty(t.TicketId) || t.TicketId.Length > 64 || !seen.Add(t.TicketId)) continue;
                if (_remote.TryGetValue((home, t.TicketId), out var have))
                {
                    FillLanAddresses(have, t.Entry);   // [2026-11-27 security] LAN address sent once both sides share a public IP
                    have.Remote!.ExpiresAt = now + FedTicketTtl;
                    have.Remote.Conns = t.Conns;
                    if (t.Pubs is { } pubs) have.Remote.Pubs = pubs;
                    have.Remote.HookKeys = t.HookKeys;
                    have.Remote.CardDllKeys = t.CardDllKeys;
                    have.Remote.LmDllKeys = t.LmDllKeys;
                    RefreshRemoteRetry(have, t, now);
                    have.LastSeen = now;
                    accepted++;
                    continue;
                }
                var e = t.Entry;
                if (e?.Myclient == null || e.Myclient.NodeId == 0) continue;
                Unit u;
                try { u = Unit.From(e, now); } catch (Exception) { continue; }
                u.OneOnOne = !u.Pair && OneOnOneWorlds.Contains(u.World);
                if (u.Pair && u.Slots > 1 || u.OneOnOne && u.Slots > 1) continue;
                if (IsCustomRoomWorld(u.World))
                {
                    // [room federation] a peer's search in one of OUR rooms (its id carries our block): matched here. Any
                    // other room id is refused (not ours to host). A room that closed tells the sender (roomGone).
                    if (u.CustomRoomId <= 0 || !IsOwnFedRoom(u.CustomRoomId) || u.Pair || !u.Clients.All(Unit.IsHuman)) continue;
                    var open = true;
                    try { open = FedRoomOpenHere?.Invoke(u.CustomRoomId) ?? true; } catch (Exception) { open = false; }
                    if (!open) { roomGone?.Add(t.TicketId); continue; }
                    if (!u.OneOnOne && CustomRoomFesRule != null)
                    {
                        uint? fes = null;
                        try { fes = CustomRoomFesRule(u.CustomRoomId); } catch (Exception) { }
                        if (fes is uint f && CustomRoomLimits.IsOneOnOneFes(f)) u.OneOnOne = true;
                    }
                    if (u.OneOnOne && u.Slots > 1) continue;
                    if (!_remote.ContainsKey((home, t.TicketId))) FedRoomTicketsIn++;
                }
                else if (InStoreWorlds.Contains(u.World))
                {
                    // [in-store federation] a peer's in-store search: only with the shop's tag, only when we share
                    // in-store queues and pool in-store searches per shop ourselves; same shop = same tag in the key
                    if (!FedInStore || !NetDiag.IsShopTag(t.ShopTag) || string.Equals(InStoreScope, "ShopCode", StringComparison.OrdinalIgnoreCase) ||
                        u.Pair || u.OneOnOne || !u.Clients.All(Unit.IsHuman)) continue;
                    u.ShopTag = t.ShopTag;
                    u.Key += "|fs:" + t.ShopTag;
                    u.MergeKey += "|fs:" + t.ShopTag;
                    if (!_remote.ContainsKey((home, t.TicketId)))
                    {
                        FedInStoreTicketsIn++;
                        // two servers gave cabinets of one shop the same node id: they can never share a room
                        var clash = _queue.Concat(_remote.Values).FirstOrDefault(o => o.ShopTag == t.ShopTag && o.World == u.World &&
                            HomeOf(o, FedSelfId) != home && o.NodeIds.Overlaps(u.NodeIds));
                        if (clash != null)
                            Warn?.Invoke($"INSTORE-FED shop={t.ShopTag![..8]}: node id(s) [{string.Join(",", clash.NodeIds.Intersect(u.NodeIds))}] issued by " +
                                         $"both {Short(home)} and {Short(HomeOf(clash, FedSelfId))}; those cabinets cannot meet (turn on Federation.NodeIdRanges)");
                    }
                }
                else if (u.World == 17 || !u.Clients.All(Unit.IsHuman)) continue;
                if (u.Clients.Count != u.Players.Count) continue;
                // Who may a peer speak for? Its own cards, and cards from card servers that are nobody's peer (a public
                // matchmaker serves cabs whose cards live on their own AIO server). A solo (or a team it leads) still
                // cannot carry our cards or another peer's — that would be impersonation. A 2-human class/free team
                // the sender leads may include partners from other federated servers, including ours (a cross-server
                // pair). In that case we end any leftover local room membership for our partner.
                if (u.Players.Any(p => p.BanapassportAmId == 0)) continue;
                var others = FedPeerBlocks?.Invoke();
                if (!FedTicketAmIdsOk(u, wireBlock, others, now, out var amWhy))
                {
                    Warn?.Invoke($"federation: ticket from {Short(home)} refused: {amWhy}");
                    continue;
                }
                // the same card searching here too (two cabs, one card, or a stale search): keep it local only,
                // unless this federated team is replacing our leftover room / stale wait for that partner.
                if (_queue.Any(l => l.Remote == null && l.Room == null && l.AmIds.Overlaps(u.AmIds))
                    && !FedTeamReplacesLocal(u, now)) continue;
                ReleaseLocalMembersOfFedTeam(u, home, now);
                RefreshRemoteRetry(u, t, now);
                u.Created = now - Math.Clamp(t.SearchAge is double searchAge && double.IsFinite(searchAge) ? searchAge :
                    double.IsFinite(t.Waited) ? t.Waited : 0, 0, 900);
                u.Timeout = Math.Max(u.Timeout, now - u.Created + FedTicketTtl);
                if (Realms != null)
                    u.Realms = u.Humans.Select(c => NetDiag.Realm(c.GlobalIpaddress, Realms)).Where(r => r != "unknown").ToHashSet();
                u.TagCodes = t.TagHashes.Where(h => h.Length == 64 && h.All(Uri.IsHexDigit)).Take(8).ToArray();
                u.Remote = new RemoteTicket { Home = home, TicketId = t.TicketId, Conns = t.Conns, Pubs = t.Pubs ?? Array.Empty<SeatProfile?>(), HookKeys = t.HookKeys, CardDllKeys = t.CardDllKeys, LmDllKeys = t.LmDllKeys, NetcodeProfiles = t.NetcodeProfiles, ClientVersions = t.ClientVersions, ExpiresAt = now + FedTicketTtl };
                _remote[(home, t.TicketId)] = u;
                accepted++;
            }
            foreach (var k in _remote.Where(kv => kv.Key.Home == home && !seen.Contains(kv.Key.Ticket) && kv.Value.Reserved == null)
                         .Select(kv => kv.Key).ToList())
                _remote.Remove(k);
            TryMatch(now);
        }
        return accepted;
    }

    /// <summary>[2026-11-27 security] Public addresses of the tickets <paramref name="home"/> sent us (normalized).</summary>
    public HashSet<string> RemoteGlobalIps(string home)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
            foreach (var kv in _remote)
                if (kv.Key.Home == home)
                    foreach (var c in kv.Value.Clients)
                        if (NetDiag.Norm(c.GlobalIpaddress) is { Length: > 0 } g && g != "0.0.0.0") set.Add(g);
        return set;
    }

    /// <summary>[2026-11-27 security] A peer that first sent a ticket without LAN addresses sends them once a player of
    /// ours shares the public IP: copy them into the ticket we hold (same node id; never overwrite a real address).</summary>
    internal static void FillLanAddresses(Unit have, Request.EntryMatching? fresh)
    {
        if (fresh is null) return;
        var incoming = new List<Client>();
        if (fresh.Myclient != null) incoming.Add(fresh.Myclient);
        incoming.AddRange(fresh.Groups.Where(g => g.Client != null).Select(g => g.Client!));
        foreach (var c in have.Clients)
        {
            if (c is null || !IsNoLan(c)) continue;
            var n = incoming.FirstOrDefault(x => x.NodeId == c.NodeId && x.NodeId != 0);
            if (n is null || IsNoLan(n)) continue;
            c.LocalIpaddress = n.LocalIpaddress;
            c.LocalPort = n.LocalPort;
        }
    }

    /// <summary>[2026-11-27 security] Home side of an offer: the LAN address of each of this ticket's players, so the host
    /// can put it in the room roster (only for an actual room; ticket batches carry no LAN address unless needed).</summary>
    public List<(uint Node, string Ip, uint Port)> LanOfExported(string ticketId)
    {
        lock (_gate)
            return _exported.TryGetValue(ticketId, out var u)
                ? u.Clients.Where(c => c != null && c.NodeId != 0 && !IsNoLan(c)).Select(c => (c.NodeId, c.LocalIpaddress, c.LocalPort)).ToList()
                : new();
    }

    /// <summary>[2026-11-27 security] Host side: a home's offer answer gave its players' LAN addresses. Only that home's
    /// own players (by node id) are filled, only where the ticket had none, only with an IP literal and a real port.</summary>
    public int HostFillLan(string offerId, string home, IEnumerable<(uint Node, string Ip, uint Port)> lan)
    {
        var filled = 0;
        lock (_gate)
        {
            if (!_proposals.TryGetValue(offerId, out var p)) return 0;
            var mine = p.Remote.Where(u => u.Remote?.Home == home).SelectMany(u => u.Clients).Where(c => c != null).ToList();
            foreach (var (node, ip, port) in lan.Take(4))
            {
                if (node == 0 || port is 0 or > 65535 || ip.Length > 45 || !System.Net.IPAddress.TryParse(ip, out var addr)
                    || System.Net.IPAddress.Any.Equals(addr)) continue;
                var targets = mine.Where(c => c.NodeId == node)
                    .Concat(p.Clients.Select(rc => rc.Client).Where(c => c != null && c.NodeId == node && mine.Any(m => m.NodeId == node)))
                    .Distinct(ReferenceEqualityComparer.Instance).Cast<Client>();
                foreach (var c in targets)
                {
                    if (!IsNoLan(c)) continue;
                    c.LocalIpaddress = addr.ToString(); c.LocalPort = port; filled++;
                }
            }
        }
        return filled;
    }

    internal static bool IsNoLan(Client c) => string.IsNullOrEmpty(c.LocalIpaddress) || c.LocalIpaddress == "0.0.0.0" || c.LocalPort == 0;

    /// <summary>A home said this ticket is gone or already matched: stop offering it (its next batch would drop it anyway).</summary>
    public void ForgetRemote(string home, string ticketId, string? offerId = null)
    {
        lock (_gate)
            if (_remote.TryGetValue((home, ticketId), out var u) && (u.Reserved == null || u.Reserved == offerId)) _remote.Remove((home, ticketId));
    }

    public int RemoteTicketCount(string? home = null)
    {
        lock (_gate) return home == null ? _remote.Count : _remote.Keys.Count(k => k.Home == home);
    }

    /// <summary>Cross pass (under _gate, after the local pass): rooms that need at least one ticket from a peer and at
    /// least one of this server's own searches. Same rules as local rooms (Compatible: keys, versions, class bands, soft
    /// flags, block lists, tag codes, connection filter); full rooms only (no CPU stand-ins on another server's ids).</summary>
    private void TryCrossMatch(double now)
    {
        if (_remote.Count == 0) return;
        var made = true;
        var guard = 0;
        while (made && guard++ < 64)
        {
            made = false;
            // [room federation] searches waiting for another server's room are never matched here
            var locals = _queue.Where(u => FedEligibleLocal(u, now) && !IsForwarded(u, now)).ToList();
            // a peer's ticket for one of OUR rooms: this server hosts it whatever the id order (the room's home hosts)
            bool Hostable(Unit u) => u.CustomRoomId > 0 && IsCustomRoomWorld(u.World)
                ? IsOwnFedRoom(u.CustomRoomId) && (FedReach?.Invoke(u.Remote!.Home) ?? true)
                : FedMayHostWith?.Invoke(u.Remote!.Home) ?? true;
            // [2026-12-08 remote bench] another server's cab that keeps breaking rooms hosted here is not offered from here
            // [2026-12-11 offer race] nor a ticket this server just lost a race for (another server is placing it)
            var remotes = _remote.Values.Where(u => HumanFirstEligible(u, now) && u.Reserved == null && u.Remote!.ExpiresAt > now && Hostable(u) && (u.CustomRoomId > 0 || !IsRemoteBenched(u, now)) &&
                                                   !InOfferBackoff(u, now)).ToList();
            if (remotes.Count == 0) return;
            if (locals.Count == 0 && !remotes.Any(u => u.CustomRoomId > 0)) return;
            foreach (var bucket in locals.Concat(remotes).GroupBy(BucketKey)
                         .Select(g => g.OrderBy(QueueSince).ThenBy(u => u.Remote == null ? 0 : 1).ToList()))
            {
                // a room of ours may be all peers' players (nobody from here): any member can anchor the room
                var roomBucket = bucket[0].CustomRoomId > 0 && IsOwnFedRoom(bucket[0].CustomRoomId);
                if (!bucket.Any(u => u.Remote != null) || (!roomBucket && !bucket.Any(u => u.Remote == null))) continue;
                var idx = bucket.Select((u, i) => (u, i)).ToDictionary(x => x.u, x => x.i);
                if (bucket[0].OneOnOne || bucket[0].Pair)
                {
                    foreach (var a in bucket.Where(u => u.Remote == null || roomBucket))
                    {
                        var b = PingPick(a, bucket.Where(u => !ReferenceEquals(u, a) && (u.Remote != null || a.Remote != null)), now, u => Compatible(a, u, now));
                        if (b == null) continue;
                        if (a.OneOnOne)
                        {
                            var ordered = new[] { a, b }.OrderBy(u => u.Created).ThenBy(u => u.LeaderNode).ToList();
                            Propose(ordered, new List<RoomClient> { new(0, ordered[0].Clients[0]), new(1, ordered[1].Clients[0]) }, now);
                        }
                        else
                        {
                            static long Am(Unit u) => u.Players.Count > 0 ? u.Players[0].BanapassportAmId : 0;
                            var ordered = a.World == OnlineTagWorld
                                ? new[] { a, b }.OrderBy(u => Am(u) == 0 ? long.MaxValue : Am(u)).ThenBy(u => u.LeaderNode).ToList()
                                : new[] { a, b }.OrderBy(u => u.LeaderNode).ToList();
                            Propose(ordered, ordered.Select(u => new RoomClient(0, u.Clients[0])).ToList(), now);
                        }
                        made = true;
                        break;
                    }
                }
                else
                {
                    foreach (var ignoreSoft in new[] { false, true })
                    {
                        foreach (var a in bucket.Where(u => u.Remote == null || roomBucket))
                        {
                            var pool = bucket.Where(u => !ReferenceEquals(u, a) && Compatible(a, u, now, ignoreSoft)).Take(PoolMax).ToList();
                            if (a.Remote == null && !pool.Any(u => u.Remote != null)) continue;
                            var sides = BestRoom(a, pool, idx, now, false, ignoreSoft);
                            if (sides == null) continue;
                            var all = sides.Value.Item1.Concat(sides.Value.Item2).ToList();
                            if (!all.Any(u => u.Remote != null)) continue;
                            var clients = sides.Value.Item1.SelectMany(u => u.Clients.Select(c => new RoomClient(0, c)))
                                .Concat(sides.Value.Item2.SelectMany(u => u.Clients.Select(c => new RoomClient(1, c)))).ToList();
                            Propose(all, clients, now);
                            made = true;
                            break;
                        }
                        if (made) break;
                    }
                }
                if (made) break;
            }
        }
    }

    private void Propose(List<Unit> units, List<RoomClient> clients, double now)
    {
        NoteHumanFirst(units);
        _fedRoomSeq = (_fedRoomSeq + 1) & 0x7FFFF;
        if (_fedRoomSeq == 0) _fedRoomSeq = 1;
        var p = new CrossProposal
        {
            OfferId = Guid.NewGuid().ToString("N"),
            RoomId = 0x80000000u | ((FedRoomBlock & 0xFFFu) << 19) | _fedRoomSeq,
            World = units[0].World, WorldName = units[0].WorldName, At = now, Clients = clients,
        };
        foreach (var u in units)
        {
            u.Reserved = p.OfferId;
            u.ReservedHost = FedSelfId;
            u.ReservedUntil = now + FedProposalTimeout;
            if (u.Remote != null)
            {
                p.Remote.Add(u);
                if (!p.Homes.TryGetValue(u.Remote.Home, out var l)) p.Homes[u.Remote.Home] = l = new List<string>();
                l.Add(u.Remote.TicketId);
            }
            else p.Local.Add(u);
        }
        foreach (var rc in clients)
        {
            var owner = units.First(u => u.Clients.Contains(rc.Client));
            var i = owner.Clients.IndexOf(rc.Client);
            var am = i < owner.Players.Count ? owner.Players[i].BanapassportAmId : 0;
            if (Unit.IsHuman(rc.Client)) p.Sides.Add((rc.GroupId, $"{HomeOf(owner, FedSelfId)}/{am}"));
        }
        _proposals[p.OfferId] = p;
        NoteQualityFallback(units, now);
        _newProposals.Enqueue(p);
        FedProposed++;
        if (units[0].CustomRoomId > 0 && IsCustomRoomWorld(units[0].World))
        {
            p.CustomRoomId = units[0].CustomRoomId;
            FedRoomRooms++;
        }
        string D(Unit u) => $"{(u.IsTeam ? "T" : "S")}[{string.Join(",", u.NodeIds)}]@{Short(HomeOf(u, FedSelfId))}";
        Log?.Invoke($"XMATCH-OFFER offer={p.OfferId[..8]} room={p.RoomId} {p.WorldName} {string.Join(" + ", units.Select(D))} " +
                    $"homes={string.Join(",", p.Homes.Keys.Select(Short))}{(p.CustomRoomId > 0 ? $" custom_room={p.CustomRoomId}" : "")}");
    }

    /// <summary>Proposals made since the last call (the federation node sends their offers) and own proposals that were
    /// given up because a lower-id host took one of their units (the node sends their aborts).</summary>
    public (List<CrossProposal> New, List<CrossProposal> Yielded) TakeProposals()
    {
        lock (_gate)
        {
            var n = _newProposals.ToList(); _newProposals.Clear();
            var y = _yieldAborts.ToList(); _yieldAborts.Clear();
            return (n, y);
        }
    }

    /// <summary>All homes acked: still have every local unit? Then the proposal is "committing".</summary>
    public bool HostPrepareCommit(string offerId, double now)
    {
        lock (_gate)
        {
            if (!_proposals.TryGetValue(offerId, out var p) || p.State != "offering") return false;
            if (p.Local.Any(u => u.Reserved != offerId || u.Room != null || !_queue.Contains(u))) return false;
            p.State = "committing";
            foreach (var u in p.Local.Concat(p.Remote)) u.ReservedUntil = now + FedProposalTimeout;
            return true;
        }
    }

    /// <summary>Every home committed: hand the room to this server's own cabinets (next CheckMatching).</summary>
    public Room? HostCommit(string offerId, double now)
    {
        lock (_gate)
        {
            if (!_proposals.TryGetValue(offerId, out var p) || p.State != "committing") return null;
            var foreign = new HashSet<Client>(p.Remote.SelectMany(u => u.Clients), ReferenceEqualityComparer.Instance);
            var homes = new Dictionary<Client, string>(ReferenceEqualityComparer.Instance);
            foreach (var u in p.Remote) foreach (var c in u.Clients) homes[c] = u.Remote!.Home;
            var room = new Room
            {
                RoomId = p.RoomId, Clients = p.Clients, At = now, World = p.World,
                Humans = p.Clients.Count(rc => Unit.IsHuman(rc.Client)), Foreign = foreign, FedOffer = offerId, ForeignHome = homes,
            };
            foreach (var u in p.Local)
            {
                if (u.Reserved != offerId || !_queue.Contains(u))
                {
                    Log?.Invoke($"XMATCH room={p.RoomId}: local nodes=[{string.Join(",", u.NodeIds)}] left before the commit (its seat stays empty)");
                    continue;
                }
                _queue.Remove(u);
                u.Reserved = null;
                u.Room = room;
                RememberRoom(u, room);
            }
            foreach (var u in p.Remote) { CurNoteRemote(u, room, p.WorldName); _remote.Remove((u.Remote!.Home, u.Remote.TicketId)); }
            p.State = "committed";
            StartFor(p.RoomId)?.Commit(now);
            p.DecidedAt = now;
            FedCommitted++;
            if (InStoreWorlds.Contains(p.World) && p.Local.Concat(p.Remote).FirstOrDefault()?.ShopTag is { } shop)
            {
                FedInStoreRooms++;
                Log?.Invoke($"INSTORE-FED room={p.RoomId} {p.WorldName} shop={shop[..8]}: one shop's cabinets from " +
                            $"{p.Homes.Count + (p.Local.Count > 0 ? 1 : 0)} server(s) in one room (hosted here)");
            }
            Log?.Invoke($"XMATCH room={p.RoomId} {p.WorldName} committed (host) offer={offerId[..8]} humans={room.Humans} " +
                        $"homes={string.Join(",", p.Homes.Keys.Select(Short))} +{now - p.At:0.###}s");
            return room;
        }
    }

    /// <summary>Give up a hosted proposal: local units search again, peers' tickets are free again.</summary>
    public void HostAbort(string offerId, double now, string reason)
    {
        lock (_gate)
        {
            if (!HostAbortCore(offerId, now, reason)) return;
            TryMatch(now);
        }
    }

    private bool HostAbortCore(string offerId, double now, string reason)
    {
        if (!_proposals.TryGetValue(offerId, out var p) || p.State is "committed" or "aborted") return false;
        p.State = "aborted";
        p.DecidedAt = now;
        p.Reason = reason;
        foreach (var u in p.Local.Concat(p.Remote))
            if (u.Reserved == offerId) { u.Reserved = null; u.ReservedHost = null; }
        FedAborted++;
        Log?.Invoke($"XMATCH-ABORT offer={offerId[..8]} room={p.RoomId}: {reason}");
        if (IsOfferRace(reason)) NoteOfferRace(p, now);   // [2026-12-11 offer race]
        return true;
    }

    /// <summary>Host's answer to a home that asks about an offer it holds a reservation for.</summary>
    public (string State, CrossProposal? P) HostDecision(string offerId)
    {
        lock (_gate) return _proposals.TryGetValue(offerId, out var p) ? (p.State, p) : ("unknown", null);
    }

    // ================= home side: offers from a host =================

    public ReserveAnswer ReserveTicket(string ticketId, string offerId, string hostId, double now)
    {
        lock (_gate)
        {
            if (!FedEnabled) return ReserveAnswer.Gone;
            if (_homeCommits.ContainsKey((offerId, ticketId))) return ReserveAnswer.Ack;
            if (!_exported.TryGetValue(ticketId, out var u) || !_queue.Contains(u)) return ReserveAnswer.Gone;
            if (u.Room != null) return ReserveAnswer.Matched;
            if (u.Reserved == offerId) return u.ReservedHost == hostId ? ReserveAnswer.Ack : ReserveAnswer.Reserved;
            if (u.Reserved != null)
            {
                // duplicate-match race: two hosts want the same search. The lower server id wins, so two peers that
                // each picked the other's ticket at the same moment never both give up (no livelock).
                if (u.ReservedHost == FedSelfId && string.CompareOrdinal(hostId, FedSelfId) < 0 &&
                    _proposals.TryGetValue(u.Reserved, out var mine) && mine.State == "offering")
                {
                    HostAbortCore(mine.OfferId, now, $"yielded to lower-id host {Short(hostId)}");
                    _yieldAborts.Enqueue(mine);
                    FedYields++;
                }
                else return ReserveAnswer.Reserved;
            }
            if (!FedEligibleLocal(u, now)) return ReserveAnswer.Gone;
            u.Reserved = offerId;
            u.ReservedHost = hostId;
            u.ReservedUntil = now + FedReserveSeconds;
            Log?.Invoke($"XMATCH-RESERVE offer={offerId[..8]} host={Short(hostId)} nodes=[{string.Join(",", u.NodeIds)}]");
            return ReserveAnswer.Ack;
        }
    }

    /// <summary>The host committed: give the room to this server's cabinet (same room id and client list as everyone).</summary>
    public bool CommitTicket(string ticketId, string offerId, string hostId, uint roomId, IReadOnlyList<RoomClient> clients, double now)
    {
        lock (_gate)
        {
            if (_homeCommits.TryGetValue((offerId, ticketId), out var done)) return done.RoomId == roomId;
            if (!IsFedRoomId(roomId)) return false;
            if (!_exported.TryGetValue(ticketId, out var u) || !_queue.Contains(u)) return false;
            if (u.Reserved != offerId || u.ReservedHost != hostId || u.Room != null) return false;
            // the roster must hold exactly this unit's cabinets (by node id + serial), once each
            foreach (var c in u.Clients)
                if (clients.Count(rc => rc.Client.NodeId == c.NodeId && rc.Client.PcbSerial == c.PcbSerial) != 1) return false;
            var mine = new HashSet<Client>(ReferenceEqualityComparer.Instance);
            var list = new List<RoomClient>();
            foreach (var rc in clients)
            {
                // use our own Client objects for our cabinets (so status / room tracking finds them)
                var own = u.Clients.FirstOrDefault(c => c.NodeId == rc.Client.NodeId && c.PcbSerial == rc.Client.PcbSerial);
                list.Add(own != null ? new RoomClient(rc.GroupId, own) : rc);
                if (own == null) mine.Add(rc.Client);
            }
            var room = new Room
            {
                RoomId = roomId, Clients = list, At = now, World = u.World,
                Humans = list.Count(rc => Unit.IsHuman(rc.Client)), Foreign = mine, FedOffer = offerId,
            };
            _queue.Remove(u);
            u.Reserved = null;
            u.Room = room;
            RememberRoom(u, room);
            _homeCommits[(offerId, ticketId)] = (roomId, ticketId, now, room, hostId);
            if (u.World == 20 && u.CustomRoomId == 0 && room.Humans == 2 && list.Count == 2)
                BeginStart(roomId, now, false, hostId, offerId)?.Commit(now);
            FedHomeCommits++;
            Log?.Invoke($"XMATCH room={roomId} {u.WorldName} committed (home) host={Short(hostId)} offer={offerId[..8]} nodes=[{string.Join(",", u.NodeIds)}]");
            return true;
        }
    }

    /// <summary>The host gave up: the search continues (also undoes a commit no cabinet has fetched yet).</summary>
    /// <param name="roomDead">[2026-12-10 no-show seat] the host dropped the committed room (a seat never showed up): release our seat
    /// even if our cab fetched the room.</param>
    /// <param name="noShow">this ticket's seat is the one that never showed up.</param>
    public void AbortTicket(string ticketId, string offerId, string hostId, double now, bool roomDead = false, bool noShow = false,
        IReadOnlyCollection<int>? noRelaySeats = null, IReadOnlyCollection<int>? noShowSeats = null)
    {
        lock (_gate)
        {
            if (_homeCommits.TryGetValue((offerId, ticketId), out var c))
            {
                var u2 = _exported.TryGetValue(c.Ticket, out var x) ? x : null;
                if (roomDead && u2 != null && HomeRoomDead(u2, c.Room, noShow, now, noRelaySeats, noShowSeats))
                {
                    _homeCommits.Remove((offerId, ticketId));
                    TryMatch(now);
                    return;
                }
                if (u2 != null && u2.Room == c.Room && !TicketFetchedRoom(u2, c.RoomId))
                {
                    u2.Room = null;
                    foreach (var n in u2.NodeIds) { _lastSideByNode.Remove(n); _lastRoomByNode.Remove(n); }
                    // [2026-12-11 multi-ticket rooms] whether THIS ticket fetched the room decides (a sibling ticket's fetch said nothing
                    // about it), and the room's shared state goes only with the last local ticket still attached to it: before, the
                    // first abort removed the tracked room and an unfetched sibling sat on the dead room for ~30 s.
                    var siblings = _byNode.Values.Any(o => !ReferenceEquals(o, u2) && o.Room?.RoomId == c.RoomId);
                    if (siblings)
                    {
                        var mine = u2.Humans.Select(StatusKey).ToHashSet();
                        foreach (var k in _statusInMatch.Where(kv => kv.Value.Room == c.RoomId && mine.Contains(kv.Key)).Select(kv => kv.Key).ToList()) _statusInMatch.Remove(k);
                        if (_rooms.TryGetValue(c.RoomId, out var tr))
                        {
                            var nodes = u2.NodeIds.ToHashSet();
                            tr.Humans.RemoveAll(h => nodes.Contains(h.NodeId) && !tr.Ended.ContainsKey(h.NodeId));
                            foreach (var n in nodes) { tr.Fetched.Remove(n); tr.AmByNode.Remove(n); tr.HeldReentries.Remove(n); }
                        }
                    }
                    else
                    {
                        foreach (var k in _statusInMatch.Where(kv => kv.Value.Room == c.RoomId).Select(kv => kv.Key).ToList()) _statusInMatch.Remove(k);
                        _pvpRoomIds.Remove(c.RoomId); _rooms.Remove(c.RoomId); _evRooms.Remove(c.RoomId); CurForget(c.RoomId);
                        _fetchedRooms.Remove(c.RoomId);
                    }
                    if (!_queue.Contains(u2)) _queue.Add(u2);
                    Log?.Invoke($"XMATCH-ABORT room={c.RoomId} (home): host aborted after commit, not fetched yet: back to search" +
                                (siblings ? " (another local seat of the room is still attached)" : ""));
                }
                else Log?.Invoke($"XMATCH-ABORT room={c.RoomId} (home): host aborted after commit but the room was already fetched");
                _homeCommits.Remove((offerId, ticketId));
                TryMatch(now);
                return;
            }
            if (!_exported.TryGetValue(ticketId, out var u) || u.Reserved != offerId || u.ReservedHost != hostId) return;
            u.Reserved = null;
            u.ReservedHost = null;
            Log?.Invoke($"XMATCH-RELEASE offer={offerId[..8]} nodes=[{string.Join(",", u.NodeIds)}] (host aborted)");
            TryMatch(now);
        }
    }

    /// <summary>[2026-12-11 multi-ticket rooms] Did one of this ticket's own cabs fetch the room? A room no longer tracked falls back to
    /// the room-wide flag (the old rule).</summary>
    private bool TicketFetchedRoom(Unit u, uint roomId) =>
        _rooms.TryGetValue(roomId, out var tr) ? u.NodeIds.Any(tr.Fetched.ContainsKey) : _fetchedRooms.Contains(roomId);

    /// <summary>Reservations held for another host past their time (the node asks that host what happened).</summary>
    public List<(string Ticket, string Offer, string Host)> ExpiredReservations(double now)
    {
        lock (_gate)
            return _queue.Where(u => u.Reserved != null && u.ReservedHost != FedSelfId && u.ReservedUntil < now && u.FedTicketId != null)
                .Select(u => (u.FedTicketId!, u.Reserved!, u.ReservedHost!)).ToList();
    }

    public void ExtendReservation(string ticketId, string offerId, double until)
    {
        lock (_gate)
            if (_exported.TryGetValue(ticketId, out var u) && u.Reserved == offerId) u.ReservedUntil = until;
    }

    private void FedSweep(double now)
    {
        foreach (var k in _remote.Where(kv => kv.Value.Reserved == null && kv.Value.Remote!.ExpiresAt < now).Select(kv => kv.Key).ToList())
            _remote.Remove(k);
        foreach (var p in _proposals.Values.Where(p => p.State is "offering" or "committing" && now - p.At > FedProposalTimeout).ToList())
        {
            HostAbortCore(p.OfferId, now, "timed out");
            _yieldAborts.Enqueue(p);
        }
        foreach (var k in _proposals.Where(kv => kv.Value.State is "committed" or "aborted" && now - kv.Value.DecidedAt > 300).Select(kv => kv.Key).ToList())
            _proposals.Remove(k);
        foreach (var k in _homeCommits.Where(kv => now - kv.Value.At > 300).Select(kv => kv.Key).ToList())
            _homeCommits.Remove(k);
        if (_offerBackoff.Count > 0)
            foreach (var k in _offerBackoff.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _offerBackoff.Remove(k);
        foreach (var k in _exported.Where(kv => kv.Value.Room != null && now - kv.Value.Room!.At > MatchedKeep * 2).Select(kv => kv.Key).ToList())
            _exported.Remove(k);
    }

    /// <summary>
    /// Solo tickets: sender's block or a card server that is nobody's peer. Team tickets the sender leads may also
    /// name partners from our block or another peer's (split-home class pair). The sender may not lead with our card.
    /// </summary>
    private bool FedTicketAmIdsOk(Unit u, int wireBlock, IReadOnlyCollection<int>? others, double now, out string why)
    {
        why = "";
        var ours = (int)FedRoomBlock;
        var leaderAm = u.Players.Count > 0 ? u.Players[0].BanapassportAmId : 0;
        var leaderBlock = leaderAm == 0 ? 0 : (int)(leaderAm / (uint)PilotId.Block);
        var splitTeam = IsLoneDuo(u) && leaderBlock == wireBlock;
        for (var i = 0; i < u.Players.Count; i++)
        {
            var am = u.Players[i].BanapassportAmId;
            var b = am == 0 ? 0 : (int)(am / (uint)PilotId.Block);
            if (b <= 0 || b == wireBlock) continue;
            var isPeer = b == ours || others?.Contains(b) == true;
            if (!isPeer) continue;   // unknown public card-server block: same as a solo foreign card
            if (!splitTeam || i == 0)
            {
                why = $"am_id of block {b} ({(b == ours ? "ours" : "another peer's")})";
                return false;
            }
            if (b == ours && !FedOurPartnerAllowed(u, now))
            {
                why = $"am_id of block {b} (ours)";
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Our card may appear as the partner on a peer's team ticket when we are not in the middle of a different
    /// search. A leftover XMATCH / local room, a just-ended membership, or no local search at all is fine.
    /// An active wait as a different team or a solo that does not share this ticket's nodes is not.
    /// </summary>
    private bool FedOurPartnerAllowed(Unit u, double now)
    {
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            if (!IsOurPartner(c, p)) continue;
            var local = _queue.FirstOrDefault(l => l.Remote == null && l.Room == null
                && (l.AmIds.Contains(p.BanapassportAmId) || l.NodeIds.Contains(c.NodeId)));
            if (local == null) continue;
            if (local.NodeIds.SetEquals(u.NodeIds) || local.NodeIds.Overlaps(u.NodeIds)) continue;
            return false;
        }
        return true;
    }

    private bool IsOurPartner(Client c, Player p)
    {
        if (p.BanapassportAmId != 0 && FedRoomBlock != 0 && p.BanapassportAmId / (uint)PilotId.Block == FedRoomBlock)
            return true;
        if (c.NodeId != 0 && _localCabinets.Contains(c.NodeId)) return true;
        if (c.NodeId != 0 && _byNode.TryGetValue(c.NodeId, out var have) && have.Remote == null) return true;
        return c.NodeId != 0 && _lastSideByNode.ContainsKey(c.NodeId);
    }

    private bool FedTeamReplacesLocal(Unit u, double now) =>
        IsLoneDuo(u) && u.Clients.Zip(u.Players).Any(x => IsOurPartner(x.First, x.Second))
        && FedOurPartnerAllowed(u, now);

    /// <summary>
    /// Call under _gate. When a peer's class-team ticket includes our player, end that player's leftover room
    /// on this server (including a hosted XMATCH room) and clear current-room so both homes agree they are searching.
    /// Does not tombstone the node (CheckMatching must not become MATCH_CANCELED).
    /// </summary>
    private void ReleaseLocalMembersOfFedTeam(Unit u, string home, double now)
    {
        if (!IsLoneDuo(u) || FedRoomBlock == 0) return;
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            if (!Unit.IsHuman(c) || p.BanapassportAmId == 0) continue;
            if (!IsOurPartner(c, p)) continue;
            var node = c.NodeId;
            var reason = $"reentry {u.WorldName} fed-team from {Short(home)} apply={u.ApplyId} team=[{string.Join(",", u.NodeIds)}]";
            uint? roomId = null;
            if (_byNode.TryGetValue(node, out var old) && old.Remote == null && old.Room != null)
                roomId = old.Room.RoomId;
            else if (_lastSideByNode.TryGetValue(node, out var last))
                roomId = last.Room;
            if (roomId is uint rid) RoomEnd(rid, node, now, reason);
            CurEndForSearch(new Unit { Clients = new List<Client> { c }, Players = new List<Player> { p } });
            if (_byNode.TryGetValue(node, out var have) && have.Remote == null &&
                (have.Room != null || have.NodeIds.Overlaps(u.NodeIds) || have.AmIds.Contains(p.BanapassportAmId)))
            {
                // unhook this node without Drop()'s tombstone (which would make the next Check MATCH_CANCELED)
                _byNode.Remove(node);
                _ended.Remove(node);
                if (!_byNode.Values.Contains(have)) _queue.Remove(have);
            }
            _ended.Remove(node);
            Log?.Invoke($"PAIR-SEARCH federated {u.WorldName} nodes=[{string.Join(",", u.NodeIds)}] " +
                        $"home={Short(home)} local={node} leftover-room={(roomId?.ToString() ?? "-")} " +
                        $"PairPracticeSearch={PairPracticeSearch}: partner's home now agrees this pair is searching");
        }
    }

    /// <summary>Counters for /status and the operator page.</summary>
    public (int Remote, int Exported, int Pending, int Proposed, int Committed, int Aborted, int HomeCommits, int Yields) FedCounters()
    {
        lock (_gate)
            return (_remote.Count, _exported.Count, _proposals.Values.Count(p => p.State is "offering" or "committing"),
                FedProposed, FedCommitted, FedAborted, FedHomeCommits, FedYields);
    }
}
