using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL, tested only with fake cabinets, never with the real game]
/// In-memory 2v2 matchmaker for nue.protocol.mms. C# port of server-sketch/python/mms_server.py.
///
/// * One EntryMatching = one <see cref="Unit"/>: a solo sortie (no groups, 1 slot, shuffle candidate) or a
///   team sortie (partner cabinet "Y" or CPU stand-in "N" in groups[0], 2 slots, never split).
/// * Buckets: (mucha_game_id, version, world_id, attr1 [, attr2 for "hard"/ranked worlds]).
/// * Rooms are 2 sides x 2 slots: 4 solos -> random shuffle (ranked: closest levels / even split),
///   team + 2 solos, team + team. Same-flag (veteran / win-rate) 4-human rooms are preferred; if none
///   is possible, a mixed 4-human room starts at once (SoftWait does not delay a complete room).
///   After FillAfter seconds a short-handed room (>= 2 humans) may form
///   (FillTimerMode=Rolling, default: the wait restarts on each new compatible joiner; FromFirst: wait
///   is measured from the oldest searcher). MaxFillWait (default 90s, 0 = no cap) is a hard cap from the
///   first searcher after which a partial room may start even if joiners keep arriving.
/// * Ranked (Class Match G) = worlds 13 (solo) / 14 (team); attr2 = class (hard key), attr4 = level,
///   level band widens with waiting time.
/// * group_id (team) is decided here; the cabinet only derives "same team as the first listed client".
/// * Pair worlds (analysis/partner-invites.md): 5 = online tag (attr2 = pair key = min(own pilot id, partner id)),
///   21 = casual partner recruit (first come), 22 = ranked partner recruit (attr2 = team class). Exactly two solo
///   cabinets form a 2-client room, both group 0; never short rooms, never CPU stand-ins. The two cabinets then pair
///   over P2P and the leader sends a normal team entry (groups=[partner]) that matches like any other team.
/// </summary>
public sealed partial class Matchmaker
{
    public const string NpcSerial = "PCB00000NPC";
    public const int TeamSlots = 2;
    private const int PoolMax = 12;
    private const double EndedKeep = 120;      // s a dropped unit's nodes still answer MATCH_CANCELED
    private const double MatchedKeep = 60;     // s to keep a finished room for late polls
    private const uint AGroup = 1, AExtra = 2, ALevel = 4;

    // (seconds waited, max |level diff|)
    private static readonly (double Waited, int MaxLevelDiff)[] RankedBands = { (0, 0), (15, 1), (35, 2), (60, 99) };

    private enum Policy { None, Hard, Soft, Class, Pair }

    /// <summary>Pair worlds: 5 online tag, 21 casual recruit, 22 ranked recruit (partner-invites.md section 2).</summary>
    public const uint OnlineTagWorld = 5, CasualRecruitWorld = 21, RankedRecruitWorld = 22;
    /// <summary>The cabinet's own timeouts for these modes (used only when the entry says 0).</summary>
    private const double OnlineTagTimeout = 90, RecruitTimeout = 150;

    // world_id -> (name, attr2 policy); source: analysis/casual-shuffle-matching.md + ranked-matching.md
    private static readonly Dictionary<uint, (string Name, Policy Policy)> Worlds = new()
    {
        [OnlineTagWorld] = ("online-tag", Policy.Pair),
        [13] = ("class-solo", Policy.Class), [14] = ("class-team", Policy.Class),
        [15] = ("instore-solo", Policy.Hard), [16] = ("instore-team", Policy.Hard),
        [17] = ("shop-setting", Policy.Hard),
        [18] = ("free-solo", Policy.Soft), [19] = ("free-team", Policy.Soft), [20] = ("fes-1on1", Policy.Soft),
        [25] = ("free-mixed", Policy.Soft), [23] = ("mix-match", Policy.Soft),
        [CasualRecruitWorld] = ("recruit-casual", Policy.Pair), [RankedRecruitWorld] = ("recruit-ranked", Policy.Pair),
        [6] = ("tag-solo", Policy.Hard), [7] = ("tag-team", Policy.Hard), [24] = ("tag-mixed", Policy.Hard),
        [26] = ("tag-solo-def", Policy.Hard), [27] = ("tag-team-def", Policy.Hard), [32] = ("tag-mixed-def", Policy.Hard),
        [33] = ("tag7", Policy.Hard), [8] = ("mode8", Policy.Hard), [9] = ("mode9", Policy.Hard),
    };

    public sealed record RoomClient(uint GroupId, Client Client);

    public sealed class Room
    {
        public uint RoomId { get; init; }
        public IReadOnlyList<RoomClient> Clients { get; init; } = Array.Empty<RoomClient>();
        public double At { get; init; }
        public uint World { get; init; }
        public int Humans { get; init; }
        /// <summary>[federation] Clients of this room that are another server's cabinets (null = all local).</summary>
        public HashSet<Client>? Foreign { get; init; }
        public bool IsForeign(Client c) => Foreign != null && Foreign.Contains(c);
        /// <summary>[federation] Offer id of a cross-server room (null = local room).</summary>
        public string? FedOffer { get; init; }
        /// <summary>[2026-12-08 remote bench] Host side only: the home server of each foreign client (null on a home's copy).</summary>
        public IReadOnlyDictionary<Client, string>? ForeignHome { get; init; }
    }

    public sealed class Unit
    {
        public uint ApplyId;
        public List<Client> Clients = new();
        public List<Player> Players = new();
        public int Slots => Clients.Count;
        public bool IsTeam => Slots > 1;
        public uint World;
        public string WorldName = "";
        public bool Ranked;
        /// <summary>Pair world (5/21/22): two solo cabinets become partners; see <see cref="Matchmaker"/>.</summary>
        public bool Pair;
        /// <summary>1on1 world (Fes 1on1, code 0x13 -> world 20): one human per side, 2-seat room, no CPU seats.</summary>
        public bool OneOnOne;
        /// <summary>attr2 as sent (world 5: the pair key; world 22: the team class).</summary>
        public long Attr2;
        /// <summary>Custom Match room id (attr2 in the custom / tag worlds), 0 = none.</summary>
        public long CustomRoomId;
        /// <summary>Key without attr2 (game|version|world|attr1). World 5 buckets use this so a shared
        /// tag code can still pair when the two cabinets' attr2 values disagree.</summary>
        public string BaseKey = "";
        public string Key = "";
        /// <summary>[class merge] <see cref="Key"/> without the class (attr2) of a Class Match entry; equal to Key for
        /// every other world. Used as the bucket key only when <see cref="ClassMergeWhenThin"/> is on.</summary>
        public string MergeKey = "";
        /// <summary>Shared cross-server tag codes registered for this cabinet's am_id; empty for same-server / legacy.</summary>
        public string[] TagCodes = Array.Empty<string>();
        public long? Soft;
        public long Level;
        public uint SeqNum, CreateRoom;
        public HashSet<uint> BlAm = new();
        public HashSet<string> BlLoc = new();
        public double Timeout, Created, LastSeen;
        internal double? RetrySince;
        internal double RetryUntil;
        internal uint RetryRoom;
        internal FailedPairAvoidance[] FailedPairAvoidances = Array.Empty<FailedPairAvoidance>();
        internal double FailedPairReceivedAt;
        /// <summary>
        /// When this class-team (or other team-world) search came from a Find-a-Partner 2-human pair room,
        /// the time leftover practice could start: first CheckMatching fetch of that 2-player room, else the
        /// 2-player room's start. 0 = not a leftover pair (4-human rooms may form immediately).
        /// </summary>
        public double PracticeFrom;
        /// <summary>PAIR-SEARCH practice-dwell hold line already logged for this unit.</summary>
        public bool PracticeDwellLogged;
        /// <summary>last CheckMatching per human node (only nodes that polled at least once)</summary>
        public Dictionary<uint, double> SeenByNode = new();
        /// <summary>HTTP source IP of each node's own EntryMatching (diagnostics only)</summary>
        public Dictionary<uint, string> SourceByNode = new();
        /// <summary>Network realms of the humans ("unknown" ignored); empty = matches any realm.</summary>
        public HashSet<string> Realms = new();
        public uint LeaderNode => Clients[0].NodeId;
        public Room? Room;
        /// <summary>NoCpuPartner: the "held, no short-handed room" line was logged for this unit.</summary>
        public bool NoCpuHoldLogged;
        public bool SoloPairWaitLogged;
        public bool SoloPairRegroupLogged;
        /// <summary>[2026-12-10 no-show seat] Its seat in a room never showed up; not matched again until one of its cabs polls.</summary>
        public bool NoShowHold;
        /// <summary>[2026-12-12 pair re-entry hold] 0 = not held, 1 = held for its teammate (logged), 2 = hold over (logged).</summary>
        public byte ReentryHold;
        /// <summary>continue-pair fix: a lone 2-human team entry that gets an answer before the cabinet gives up
        /// (scope AnyDuo: every all-human 2-slot team; scope Teammates: only teammates of a recent room).</summary>
        public bool ContinuePair;
        /// <summary>Both humans were on the same side of a recent room (log only under scope AnyDuo).</summary>
        public bool RecentTeammates;
        /// <summary>Both humans were the two humans of a recent humans-vs-CPU room (same side): the pair is re-entering
        /// after a CPU match (see <see cref="ContinuePairAfterCpuSeconds"/>).</summary>
        public bool AfterCpuRoom;
        /// <summary>Online tag: the "waiting for partner … not searching" line was logged for this search.</summary>
        public bool PartnerWaitLogged;
        /// <summary>PairNeverCpu: the "kept queued, no CPU room" line was logged for this duo.</summary>
        public bool PairHoldLogged;
        /// <summary>QUARANTINE hold line already logged for this unit.</summary>
        public bool QuarantineHoldLogged;
        /// <summary>[repeat-failure bench] BENCH hold line already logged for this unit.</summary>
        public bool BenchHoldLogged;
        /// <summary>
        /// TeamUpCancelGrace: an early CancelMatching was ignored; keep this unit queued (and accept a
        /// same-pair re-entry as a resume) until this time. 0 = not in grace.
        /// </summary>
        public double CancelGraceUntil;
        /// <summary>
        /// TeamUpWaitPracticeCpuBattle: stable practice room id in the 0x7F000000..0x7FFFFFFF
        /// range, assigned on the first WAIT CheckMatching. Not a committed Room (the pair stays
        /// queued). 0 = none.
        /// </summary>
        public uint PracticeRoomId;
        /// <summary>PAIR-SEARCH: CheckMatching polls from this duo (any of its cabinets).</summary>
        public int PairChecks;
        public double LastPairCheck;
        /// <summary>REMATCH-COOLDOWN: first time a room with this unit was held back by the rematch cooldown.</summary>
        public double? CooldownDeferredAt;
        /// <summary>[2026-12-11] REMATCH-COOLDOWN: when the latest cooldown that held this unit back ends (0 = never held).</summary>
        public double CooldownHeldUntil;
        /// <summary>A 2-slot entry whose partner is the game's CPU stand-in ("N").</summary>
        public bool HasCpuPartner => Clients.Any(c => !IsHuman(c));
        /// <summary>[federation F2/F3] The EntryMatching as received (a ticket carries it to peers verbatim).</summary>
        public Request.EntryMatching? Entry;
        /// <summary>[federation] Set on a unit that stands for another server's search ticket (never in _queue / _byNode).</summary>
        public RemoteTicket? Remote;
        /// <summary>[federation] Id of the cross-server room offer holding this unit (not matchable while set).</summary>
        public string? Reserved;
        public double ReservedUntil;
        public string? ReservedHost;
        /// <summary>[federation] Ticket id this unit is exported under (home side), assigned on first export.</summary>
        public string? FedTicketId;
        /// <summary>[2026-11-23 room federation] The room's home said the room is closed: search here only.</summary>
        public bool RoomGone;
        /// <summary>[room federation] "home not reachable, searching here" was logged (cleared when it is back).</summary>
        public bool RoomHomeDownLogged;
        /// <summary>[in-store federation] Hash of the shop this in-store search belongs to (null = not shared with peers).</summary>
        public string? ShopTag;
        /// <summary>[in-store federation] The "waiting for the shop's cabinets on peers" line was logged.</summary>
        public bool InStoreHoldLogged;

        public static Unit From(Request.EntryMatching e, double now)
        {
            var u = new Unit
            {
                ApplyId = e.ApplyId, Timeout = e.MatchingTimeout == 0 ? 150 : e.MatchingTimeout,
                Created = now, LastSeen = now, SeqNum = e.SeqNum, CreateRoom = e.CreateRoomFlag,
            };
            u.Entry = e;
            u.Clients.Add(e.Myclient);
            u.Players.Add(e.Myplayer ?? new Player());
            foreach (var g in e.Groups.Take(TeamSlots - 1))   // never more than one partner per side
            {
                if (g.Client == null) continue;
                u.Clients.Add(g.Client);
                u.Players.Add(g.Player ?? new Player());
            }
            var attrs = new Dictionary<uint, long>();
            foreach (var p in e.Myplayer?.Parameters ?? new List<Player.Parameter>())
                attrs[p.AttributeId] = p.parameter;
            u.World = e.World?.WorldId ?? 0;
            var (name, policy) = Worlds.TryGetValue(u.World, out var w) ? w : ($"world{u.World}", Policy.Hard);
            u.WorldName = name;
            u.Ranked = policy == Policy.Class;
            u.Pair = policy == Policy.Pair;
            u.Attr2 = attrs.GetValueOrDefault(AExtra);
            if (u.Pair && e.MatchingTimeout == 0) u.Timeout = u.World == OnlineTagWorld ? OnlineTagTimeout : RecruitTimeout;
            u.BaseKey = $"{e.World?.MuchaGameId}|{e.World?.Version}|{u.World}|{attrs.GetValueOrDefault(AGroup)}";
            u.Key = u.BaseKey;
            // world 5: only identical pair keys meet (unless a shared tag code is registered); world 22: same team class; world 21: one first-come pool
            if (IsCustomRoomWorld(u.World))
            {
                // Custom Match: the cabinet sends attr2 = PreLoadCard.matching_tag.id, the room id from the room
                // registry. One bucket per room, so two rooms in the same custom world never mix. Room ids are
                // unique per registry: card servers sharing the matchmaker's /tag/rooms (LocalStore = false) can
                // meet in a room; local-store rooms on different card servers may reuse an id.
                // [room federation] a cabinet that keeps the id as a signed 32-bit value never sends it negative (ids
                // stay below 2^31), but fold a sign-extended value back just in case.
                if (u.Attr2 is < 0 and >= int.MinValue) u.Attr2 &= 0xFFFFFFFFL;
                u.CustomRoomId = u.Attr2;
                u.Key += $"|room{u.Attr2}";
            }
            else if (policy is Policy.Class or Policy.Hard || (u.Pair && u.World != CasualRecruitWorld))
                u.Key += $"|{attrs.GetValueOrDefault(AExtra)}";
            u.MergeKey = policy == Policy.Class ? u.BaseKey : u.Key;
            u.Soft = policy == Policy.Soft ? attrs.GetValueOrDefault(AExtra) : null;
            u.Level = attrs.GetValueOrDefault(ALevel);
            if (e.BlBanapassportAmIds != null) u.BlAm.UnionWith(e.BlBanapassportAmIds);
            u.BlLoc.UnionWith(e.BlLocIds.Where(x => x != null));
            return u;
        }

        /// <summary>property[0] == "Y" marks a real cabinet; the CPU stand-in is "N" / PCB00000NPC.</summary>
        public static bool IsHuman(Client c) =>
            c.Properties.Count > 0 ? c.Properties[0].PropertyValue == "Y" : c.PcbSerial != NpcSerial;

        public IEnumerable<Client> Humans => Clients.Where(IsHuman);
        public HashSet<uint> NodeIds => Humans.Select(c => c.NodeId).ToHashSet();
        public HashSet<uint> AmIds => Clients.Zip(Players)
            .Where(x => IsHuman(x.First) && x.Second.BanapassportAmId != 0)
            .Select(x => x.Second.BanapassportAmId).ToHashSet();
        public HashSet<string> Locs => Humans.Select(c => c.LocId ?? "").ToHashSet();
    }

    private readonly object _gate = new();
    private readonly Dictionary<uint, Unit> _byNode = new();
    /// <summary>
    /// Node ids this process has issued, or that entered here as EntryMatching.Myclient.
    /// Used to spot a split-home team when cab cards are not in any peer's FedRoomBlock
    /// (shared public card server). A Group partner who never entered here is not local.
    /// </summary>
    private readonly HashSet<uint> _localCabinets = new();
    private const int LocalCabinetsMax = 8192;
    private readonly List<Unit> _queue = new();
    private readonly Dictionary<uint, string[]> _tagByAm = new();
    /// <summary>Optional persisted invite / am_id→code store (the shared matchmaker). When null, <see cref="RegisterTagSearch"/> uses an in-memory map.</summary>
    public TagInviteStore? Invites { get; init; }
    private readonly Dictionary<uint, double> _ended = new();   // node -> when its unit was dropped by the server
    private readonly Random _rng;
    private uint _nextRoom = 1;

    /// <summary>[2026-11-23 fed-release] First local room id of this process. Production seeds it from the clock
    /// (<see cref="LocalRoomSeed"/>) so a restart doesn't hand out room 1, 2, 3 again: the match log and the confirmed
    /// leaderboard key claims by room, and a reused id within the claim window could be mistaken for an older match.
    /// Local ids stay below 0x80000000 (the cross-server range).</summary>
    public uint FirstRoomId { set => _nextRoom = value is 0 or >= 0x7F000000 ? 1 : value; }

    public static uint LocalRoomSeed(long unixSeconds) => (uint)(unixSeconds % 0x7E000000L) + 1;
    // first node id of an IssueNodeId batch -> the other ids of that batch (the game uses ids[1] for its CPU)
    private readonly Dictionary<uint, uint[]> _siblings = new();
    private readonly Queue<uint> _siblingOrder = new();
    private const int SiblingsMax = 8192;

    public double FillAfter { get; set; }
    public bool AllowPartial { get; set; }
    /// <summary>
    /// Rolling (default): FillAfter is measured from the most recent compatible joiner, so a late
    /// searcher can still land in the same room. FromFirst: existing behaviour — FillAfter is
    /// measured from the oldest waiter (anchor).
    /// </summary>
    public FillTimerMode FillTimerMode { get; set; } = FillTimerMode.Rolling;
    /// <summary>
    /// Hard cap, in seconds, from the first searcher in the compatible pool after which a
    /// short-handed room may start even if the rolling timer keeps resetting. 0 = no cap.
    /// </summary>
    public double MaxFillWait { get; set; } = 90;
    /// <summary>
    /// In-store worlds (15/16) only: FillAfter override in seconds (0 = use <see cref="FillAfter"/>).
    /// In-store cabinets are all in one shop and usually set up one after another by the same people,
    /// so a longer wait for a full 2v2 costs little (2026-11-14 23:00: second pair joined 40-43s after
    /// the first, missing a 30s rolling window, and the two 1v1s both hung on results).
    /// </summary>
    public double InStoreFillAfter { get; set; } = 0;
    /// <summary>In-store worlds only: MaxFillWait override in seconds (0 = use <see cref="MaxFillWait"/>).</summary>
    public double InStoreMaxFillWait { get; set; } = 0;
    /// <summary>
    /// no-CPU 1v1 (2026-11-14): worlds whose rule is a real 1on1 (one human per side). Default {20} = Fes 1on1
    /// (mode code 0x13 "フェス 1on1" -> world 20, analysis/partner-invites.md section 2). Two compatible solo
    /// searches become a 2-client room at once (group 0 vs group 1), never a 2v2 shuffle, no fill timer, no CPU
    /// stand-ins. Empty set = treat those worlds like any other 2v2 world (pre-v9 behaviour).
    /// </summary>
    public HashSet<uint> OneOnOneWorlds { get; set; } = new() { 20 };

    /// <summary>
    /// Custom rooms 2026-11-17: room id (MMS attr2) -> the room's fes rule, from the room registry when this matchmaker
    /// hosts it (null = unknown room / no registry). A solo Custom Match entry whose room has a 1on1 fes rule
    /// (CustomRoomLimits.IsOneOnOneFes: 10-14, 20-24) is matched like a 1on1 world: two humans, one per side, no
    /// CPU seats and no NOCPU hold. Dual Select and the other fes rules stay 2v2.
    /// </summary>
    public Func<long, uint?>? CustomRoomFesRule { get; set; }

    /// <summary>Parse OnlineMatching.OneOnOneWorlds ("20", "20,30", "" = none).</summary>
    public static HashSet<uint> ParseWorlds(string? s) =>
        (s ?? "").Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => uint.TryParse(x, out var v) ? v : 0).Where(v => v != 0).ToHashSet();
    public double SoftWait { get; set; }
    /// <summary>s without CheckMatching (from any of the unit's cabinets) before a waiting unit is dropped.</summary>
    public double StaleAfter { get; set; } = 20;
    /// <summary>
    /// [2026-11-22 bug hunt] A waiting unit is only matched while every cabinet of it that polls has polled within this
    /// many seconds (0 = off). The disconnect probe found a pair whose partner had stopped polling 15 s earlier matched
    /// against CPUs at 18 s, just before StaleAfter (20 s) would have dropped it: a room with a ghost partner. A lagging
    /// unit is only held back, not dropped; it matches again on its next poll.
    /// </summary>
    public double MatchFresh { get; set; }

    private bool Lagging(Unit u, double now) =>
        u.Room == null && u.Remote == null &&
        (u.NoShowHold || (MatchFresh > 0 && u.SeenByNode.Values.Any(s => now - s > MatchFresh)));
    /// <summary>
    /// Online tag diagnostics (2026-11-15): after this many seconds without a partner, a world-5 search logs once
    /// "TAG-WAIT … waiting for partner &lt;wire id&gt;: partner not searching" (or why a searching partner does not fit).
    /// 0 = off. Logging only; matching is unchanged.
    /// </summary>
    public double PartnerWaitLogAfter { get; set; } = 20;
    /// <summary>
    /// results-hang test 2026-11-13: fill each short side of a short-handed room with a CPU stand-in client
    /// (pcb_serial PCB00000NPC, property "N", node_id = the human's unused 2nd IssueNodeId id, same group_id),
    /// i.e. the same entry the game itself builds for a CPU partner ([exe addr]), so every seat has an owner.
    /// Off by default: in the real game it did not fix the results-screen hang (which also happens without any matchmaker).
    /// </summary>
    public bool CpuStandIns { get; set; } = false;
    /// <summary>
    /// results-hang fix #1 (analysis/results-hang-fixes.md section 4.1), EXPERIMENTAL, off by default: a short-handed
    /// room with exactly two humans (two solos, or one 2-human team alone) puts both humans on side 0 and fills side 1
    /// with two CPU stand-ins (the humans' own 2nd IssueNodeId ids), instead of a 1v1 where each human has a CPU partner.
    /// Whether the game accepts a side with no human is untested.
    /// </summary>
    public bool HumansVsCpu { get; set; } = false;
    /// <summary>
    /// 2026-11-15: a 2-human team (Teamplay entry) that is still alone after the fill timer (FillAfter rolling,
    /// capped by MaxFillWait) gets a room by itself: CheckMatching lists just its two clients, both group 0, and the
    /// game fills the opposing side with CPUs. Off by default. Requires AllowPartial.
    /// </summary>
    public bool LoneTeamVsCpu { get; set; } = false;
    /// <summary>
    /// results-hang fix 2026-11-15 (NoCpuPartner): the results screen hangs on every cabinet whose partner is a CPU
    /// (3-cab test 02:18: Teamplay duo cleared results, the solo with a game-made CPU partner hung; Fes 1on1 and
    /// 4-human rooms clear). The game seats a CPU partner for any solo that has no human teammate, so in 2v2-rule
    /// worlds (everything except the 1on1 and pair worlds) only full 4-human rooms are formed: 4 solos, a duo + 2 solos
    /// or 2 duos. Short-handed rooms (1v1, 2v1, duo vs solo) are never made, whatever the fill timer says, and the
    /// experimental HumansVsCpu / LoneTeamVsCpu / CpuStandIns room shapes are off. A team entry whose partner is the
    /// game's CPU stand-in ("N") already has a CPU partner and is never placed. Waiting units keep waiting until 4
    /// humans gather or the cabinet's own matching timeout (MATCH_CANCELED). 1on1 worlds (OneOnOneWorlds) and pair
    /// worlds are unchanged. Off by default here; OnlineMatching.NoCpuPartner (config) defaults to true.
    /// </summary>
    public bool NoCpuPartner { get; set; } = false;
    public Action<string>? Log { get; set; }
    /// <summary>Warnings (address mismatch, missing STUN result). Falls back to <see cref="Log"/>.</summary>
    public Action<string>? Warn { get; set; }
    /// <summary>Also log every CheckMatching result (one line per poll; off by default).</summary>
    public bool Verbose { get; set; }
    /// <summary>
    /// post-match trace 2026-11-14: seconds after a room was made during which later MMS / STUN traffic from its
    /// cabinets (by node id, else by HTTP / UDP source IP) is tagged "post-match" in the log. 0 = off.
    /// </summary>
    public double PostMatchWindow { get; set; } = 1800;

    /// <summary>
    /// continue-pair fix 2026-11-15 (4-cab tests 12:45 / 13:19 PT): after a 4-human 2v2, two teammates that stay on the
    /// results screen (nobody presses anything) are auto-continued by the game as a pair (leader + member, the
    /// "temporary team" of the last room) and enter matching alone. Under <see cref="NoCpuPartner"/> a lone pair never
    /// gets a room; the leader's cabinet gives up after ~30 s (CancelMatching, CheckCommunication found_player=false,
    /// UDPHP_FAIL_CANCELED_MYSELF) and both cabinets then wait on each other forever on a black screen (until one
    /// cabinet leaves the pair, e.g. test menu, when the other re-enters solo with a CPU partner).
    /// <see cref="ContinuePairMode"/> answers such a "continue pair" before the cabinet gives up:
    /// Cancel = MATCH_CANCELED after <see cref="ContinuePairSeconds"/> (the server-timeout path, which pairs handle by
    /// re-entering); VsCpu = a lone-team-vs-CPU room (both humans group 0, the game adds CPU opponents; no human gets a
    /// CPU partner); Off = old behaviour (hold). A 4-human room still wins whenever one is possible.
    /// </summary>
    public ContinuePairPolicy ContinuePairMode { get; set; } = ContinuePairPolicy.Off;
    public double ContinuePairSeconds { get; set; } = 20;
    /// <summary>
    /// duo fix 2026-11-15 (retest 14:15 PT on 4d855a6): the duo that went black was two former OPPONENTS who teamed
    /// up on the results screen (friends / tag team), and the 14:07 duo came right after a matchmaker restart (no room
    /// history). Every lone 2-human team seen so far gave up by itself after 28-34 s and went black, so AnyDuo (default)
    /// applies <see cref="ContinuePairMode"/> to every all-human 2-slot team entry; Teammates = only teammates of a
    /// recent room (4d855a6 behaviour).
    /// </summary>
    public ContinuePairScopeKind ContinuePairScope { get; set; } = ContinuePairScopeKind.AnyDuo;
    public enum ContinuePairScopeKind { AnyDuo, Teammates }
    public static ContinuePairScopeKind ParseContinuePairScope(string? s) =>
        (s ?? "").Trim().ToLowerInvariant() is "teammates" or "recent" ? ContinuePairScopeKind.Teammates : ContinuePairScopeKind.AnyDuo;
    /// <summary>A pair counts as "continuing" when both nodes were on the same side of one room made at most this many
    /// seconds before the entry (a match + results is well under 15 min).</summary>
    public double ContinuePairWindow { get; set; } = 900;
    public enum ContinuePairPolicy { Off, Cancel, VsCpu }

    /// <summary>
    /// Class match test 2026-11-16 1:27-1:31 AM PT: a duo (PCB_03 node 1312 + PCB_14 node 1320) got the ContinuePair CPU
    /// room at 18 s (room 8, 1:27:49), lost to the CPUs, and re-entered as the same pair at 1:30:27 (apply=4). With the
    /// same WAIT replies that worked for its first search, the leader cancelled after only 11.7 s and both cabs showed the
    /// "continue with a CPU partner?" prompt, then the pair-split black screen. The card-server CheckCommunication shows
    /// the partner cab had started its search 10 s before the leader's entry (1:30:18 vs 1:30:28, found_player=false,
    /// UDPHP_FAIL_CANCELED_MYSELF), so after a CPU match the cabinet's give-up comes much sooner than the ~30 s of a
    /// first search. A lone all-human duo whose two humans were the humans of a recent humans-vs-CPU room therefore gets
    /// its VsCpu room after this many seconds instead of <see cref="ContinuePairSeconds"/> (the leader's first poll comes
    /// ~3 s after entry, so 2 = the room is on the first poll). A 4-human room still wins whenever one is possible.
    /// Negative = off (use ContinuePairSeconds).
    /// </summary>
    public double ContinuePairAfterCpuSeconds { get; set; } = -1;
    private readonly Dictionary<uint, double> _humansVsCpuRoomAt = new();   // room id -> made at (AfterCpuRoom)

    /// <summary>Seconds this unit waits before the ContinuePair VsCpu room.</summary>
    private double ContinuePairWait(Unit u) =>
        u.AfterCpuRoom && ContinuePairAfterCpuSeconds >= 0 ? Math.Min(ContinuePairAfterCpuSeconds, ContinuePairSeconds) : ContinuePairSeconds;

    /// <summary>
    /// 4-cab test 13:40-13:46 PT: with <see cref="NoCpuPartner"/> a 2v2 entry whose partner is the game's CPU
    /// stand-in ("N") is never placed, so it sat in the queue until the cabinet's own 150 s timeout (and kept the other
    /// humans from a room). When &gt; 0, such an entry gets MATCH_CANCELED after this many seconds so the cabinet falls
    /// back quickly (it re-enters, usually solo). 0 = off (wait for the cabinet's timeout).
    /// </summary>
    public double CpuPartnerCancelSeconds { get; set; } = 0;

    /// <summary>
    /// 4-cab retest 14:17-14:21 PT: after the "partner lost" popup a cabinet that answered "No" keeps a CPU wingman for
    /// the rest of its credit and re-enters as human + CPU partner ("N", 2 slots) after every MATCH_CANCELED (cab 1,
    /// node 1210, 20+ times), so with three other humans searching no room ever formed. NoCpuPartner exists so the
    /// server never INVENTS a CPU partner for a solo; this cabinet already has one. When true, such a team entry may
    /// be placed in a FULL room against two humans (a duo or two solos), or against another CPU-partner team; never
    /// in a short-handed room. All-human rooms are still preferred. The fast cancel is skipped while this is on.
    /// </summary>
    public bool PlaceCpuPartnerTeams { get; set; } = false;

    /// <summary>
    /// 4-cab retest 22:32-22:47Z (1f4de54): after each 4-human room the winners continue as a duo (~28-33 s after the
    /// results) and get the ContinuePair CPU room, while for the losers a loss ends the play even on free play
    /// (save_charge ConsectiveWin=0); they re-enter after an automatic card re-read (about +60 s after the results), as
    /// two solos 33-67 s after the duo, find only each
    /// other and sit in a NOCPU hold until the cabinet's 150 s timeout, repeatedly. With NoCpuPartner on, when the
    /// queue (this world, ignoring soft flags) holds exactly two all-human solos and nothing else, and BOTH have waited
    /// this many seconds, they are teamed (group 0) against two CPU stand-ins on their own 2nd node ids: the room shape
    /// the game played on 2026-11-15 01:23 PT (two solos 1350+1348, result saved 01:26). No human gets a CPU partner.
    /// A full 4-human room (e.g. a returning duo + the two solos) is always formed first. 0 = off.
    /// </summary>
    public double SoloPairVsCpuSeconds { get; set; } = 0;

    /// <summary>
    /// SoloPairVsCpu, option (d): while a humans-vs-CPU room of the same world (a continued duo, or another solo pair)
    /// started less than this many seconds ago, the two solos keep waiting instead of taking their own CPU room: those
    /// players come back (CPU battle ~100 s + ~28 s results; winners continue as a duo ~130 s after the room, losers
    /// re-enter as solos after an automatic card re-read ~235-250 s after it, 22:36:08 -> 22:40:02/22:40:14Z) and all four get a 4-human room. Waiting is cheap for solos (no partner timer; at the cabinet's
    /// 150 s matching timeout it re-enters within ~1 s, 22:39:33 -> 22:39:34Z), unlike a duo (~30 s). Rooms that
    /// contain one of the two solos do not count. 0 = never wait.
    /// </summary>
    public double SoloPairReturnWaitSeconds { get; set; } = 0;

    /// <summary>
    /// SoloPairVsCpu regroup guard (mix test 2026-11-15 15:53:51 PT): the winners of 4-human room 6 came back as two solos
    /// 27 s after results and were teamed vs CPU at 12 s, while the losers of that room came back 48-57 s later and then
    /// waited ~4 min. While one of the two solos' last room was a 4-human room whose other players are neither searching
    /// nor in a newer room, keep waiting until the earlier solo has searched this many seconds. 0 = no guard.
    /// </summary>
    public double SoloPairRegroupSeconds { get; set; } = 0;
    private const double RegroupRoomMaxAge = 900;           // a 4-human room older than this is history

    /// <summary>
    /// Class match test 2026-11-15 15:34-15:41 PT: solo entries use world 13 (class-solo) but the winners continue as a
    /// team entry in world 14 (class-team), so the duo's CPU room and the losers' solo queue were in different worlds:
    /// the SoloPairReturnWait check never saw it and the two can never share a bucket. Solo/team world pairs.
    /// </summary>
    private static readonly Dictionary<uint, uint> LinkedWorlds = new()
    {
        [13] = 14, [14] = 13, [18] = 19, [19] = 18, [15] = 16, [16] = 15, [6] = 7, [7] = 6, [26] = 27, [27] = 26,
    };
    /// <summary>Linked worlds where a cross-world room may be formed (no shop keys involved): class and free.</summary>
    private static readonly HashSet<uint> CrossWorldOk = new() { 13, 14, 18, 19 };

    private static bool SameOrLinkedWorld(uint a, uint b) => a == b || (LinkedWorlds.TryGetValue(a, out var l) && l == b);

    /// <summary>
    /// EXPERIMENTAL (untested with the game), off by default: with NoCpuPartner, a 2-human team entry in a team world
    /// (class-team 14 / free-team 19) that has no same-world opponents, and exactly two all-human solos waiting in the
    /// linked solo world (13 / 18) and nobody else there, get one 4-human room: the team on group 0, the two solos on
    /// group 1. This is how a winning duo that continued into class-team meets the two losers who came back via a new
    /// card read into class-solo. The CheckMatching reply carries no world id, but each cabinet still runs its own
    /// mode's rules, and whether the game accepts such a room is unknown.
    /// </summary>
    public bool CrossWorldTeamRooms { get; set; } = false;

    /// <summary>
    /// Official-cabinet test (2026-11-15): never answer a searching all-human duo (including a ContinuePair)
    /// with a CPU-partner or CPU room; keep them queued until real players arrive, so we can see whether the
    /// cabinet starts its own waiting practice (CAcSecPcbPracticeBattle) while still polling, or shows the
    /// partner-lost popup after the ~30 s in-game pair timer. Off by default (ContinuePairMode=VsCpu still
    /// answers at ContinuePairSeconds).
    /// </summary>
    public bool PairNeverCpu { get; set; } = false;

    /// <summary>
    /// After a pair forms (TEAM REQUEST / continue pair): never fill a CPU stand-in room. The duo stays in the
    /// queue and keeps polling, so the cabinets can sit in their waiting practice (CAcSecPcbPracticeBattle) with
    /// only the teammate until another human team arrives. 4-human rooms (team vs team) still form immediately.
    /// Solos are never placed with the pair (CrossWorldTeamRooms stays independent and should remain false).
    /// Off by default. When on, overrides ContinuePairMode=VsCpu / Cancel and ignores <see cref="PairHoldMaxSeconds"/>
    /// (that cap exists only to dodge the ~28 s partner-lost / black screen; turning this on accepts that risk until
    /// a hook keeps the in-game pair timer alive while CheckMatching still polls).
    /// </summary>
    public bool PairPracticeSearch { get; set; } = false;

    /// <summary>
    /// With <see cref="PairPracticeSearch"/>: do not commit a 4-human class-team room for leftover Find-a-Partner
    /// pairs until each pair has had this many seconds of leftover practice, measured from the 2-player room
    /// fetch (else the 2-player room start). CheckMatching answers WAIT until then. Default 30. 0 = off
    /// (4-human rooms form as soon as two leftover pairs are in the queue, which on 2026-11-26 10:37 PT
    /// committed a match while practice was still loading and ended in partner-lost / black screens).
    /// The same window is the "still loading" age under which a class-team re-entry out of a 4-human room
    /// is rejected (the pair stays in that room; no replacement room is created). Direct Team Up searches
    /// that never had a 2-player pair room are unchanged. Pairs never face solos and never get CPU fill.
    /// CrossWorldTeamRooms is unchanged (keep false).
    /// </summary>
    public double PairPracticeDwellSeconds { get; set; } = 30;

    /// <summary>
    /// [SamePublicIpUseLan] Off by default. In the CheckMatching room list sent to a cabinet, every other human behind
    /// the same public (STUN global) IP gets its LAN ip:port in the global fields (see
    /// <see cref="NetDiag.SamePublicIpUseLan"/>). Members behind other IPs are unchanged. 2026-11-25 test: the
    /// results-screen Team Up waiting practice dials the partner's global address; two cabs behind one router without
    /// NAT loopback never reach each other and the practice stalls at ~23 s.
    /// </summary>
    public bool SamePublicIpUseLan { get; set; } = false;
    private readonly HashSet<(uint Room, uint Node)> _lanLogged = new();

    /// <summary>The room's client list as cabinet <paramref name="nodeId"/> should receive it.</summary>
    public IReadOnlyList<(uint Group, Client Client)> ClientsFor(Room room, uint nodeId)
    {
        var all = room.Clients.Select(rc => (rc.GroupId, rc.Client)).ToList();
        if (!SamePublicIpUseLan) return all;
        var me = room.Clients.Select(rc => rc.Client).FirstOrDefault(c => c.NodeId == nodeId && Unit.IsHuman(c));
        var r = NetDiag.SamePublicIpUseLan(me, all, out var n);
        if (n > 0)
        {
            bool first;
            lock (_lanLogged)
            {
                if (_lanLogged.Count > 4096) _lanLogged.Clear();
                first = _lanLogged.Add((room.RoomId, nodeId));
            }
            if (first)
                Log?.Invoke($"SAME-IP room={room.RoomId} node={nodeId}: {n} member(s) behind the same public IP sent with their LAN address as global (" +
                            string.Join(", ", r.Zip(all).Where(x => !ReferenceEquals(x.First.Client, x.Second.Client))
                                               .Select(x => $"node {x.First.Client.NodeId} -> {x.First.Client.GlobalIpaddress}:{x.First.Client.GlobalPort}")) + ")");
        }
        return r;
    }

    /// <summary>
    /// The 2-client practice list a waiting Team Up pair should receive on CheckMatching WAIT, or
    /// null when the feature is off, the node is not in a waiting all-human 2-slot team, or a real
    /// room has already been committed. Does not create a room. Same-shop members are rewritten to
    /// LAN (the SamePublicIpUseLan algorithm), even when that flag is off, because the practice list
    /// is the path that has to reach a same-router partner.
    /// </summary>
    public IReadOnlyList<(uint Group, Client Client)>? PracticeRosterFor(uint nodeId, double now)
    {
        if (!TeamUpWaitPracticeRoster || nodeId == 0) return null;
        Unit? t;
        lock (_gate)
        {
            if (_byNode.TryGetValue(nodeId, out var local) && local.Room == null && local.Reserved == null)
                t = local;
            else
                t = FedEnabled
                    ? _remote.Values.FirstOrDefault(u =>
                        u.NodeIds.Contains(nodeId) && u.Room == null && u.Reserved == null &&
                        u.Remote is { } r && r.ExpiresAt > now)
                    : null;
            if (t == null || t.Room != null || t.Reserved != null || !IsLoneDuo(t)) return null;
            var me = t.Clients.FirstOrDefault(c => c.NodeId == nodeId && Unit.IsHuman(c));
            if (me == null) return null;
            var all = t.Clients.Select(c => (Group: 0u, Client: c)).ToList();
            var list = NetDiag.SamePublicIpUseLan(me, all, out var n);
            bool first;
            lock (_practiceLogged)
            {
                if (_practiceLogged.Count > 4096) _practiceLogged.Clear();
                first = _practiceLogged.Add((t.LeaderNode, nodeId));
            }
            if (first)
            {
                var lan = n > 0
                    ? " lan=" + string.Join(",", list.Zip(all).Where(x => !ReferenceEquals(x.First.Client, x.Second.Client))
                        .Select(x => $"node {x.First.Client.NodeId}"))
                    : "";
                Log?.Invoke($"PRACTICE-ROSTER nodes=[{string.Join(",", t.NodeIds.OrderBy(x => x))}] for={nodeId} clients={list.Count} rewritten={n}{lan}");
            }
            return list;
        }
    }

    /// <summary>Practice-only room ids: 0x7F000000..0x7FFFFFFF. Ordinary rooms stay below 0x7F000000;
    /// federated custom rooms have the 0x80000000 bit set.</summary>
    public const uint WaitingPracticeRoomBase = 0x7F000000u;

    public static bool IsWaitingPracticeRoomId(uint roomId) =>
        roomId >= WaitingPracticeRoomBase && (roomId & 0x80000000u) == 0;

    public bool IsWaitingPracticeRoom(uint roomId) => IsWaitingPracticeRoomId(roomId);

    /// <summary>Stable across homes: same human nodes + apply id always produce the same practice room id.</summary>
    public static uint WaitingPracticeRoomIdFor(IEnumerable<uint> humanNodes, uint applyId)
    {
        uint h = 2166136261u ^ applyId;
        foreach (var n in humanNodes.OrderBy(x => x))
        {
            h ^= n;
            h *= 16777619u;
        }
        var id = WaitingPracticeRoomBase | (h & 0x00FFFFFFu);
        return IsWaitingPracticeRoomId(id) ? id : WaitingPracticeRoomBase + 1;
    }

    public readonly record struct PracticeCpuBattle(
        uint RoomId, uint ApplyId, IReadOnlyList<(uint Group, Client Client)> Clients);

    /// <summary>
    /// The 4-client humans-vs-CPU practice list (plus a practice room id and apply id) a waiting
    /// Team Up pair should receive on CheckMatching WAIT, or null when the feature is off or the
    /// node is not in a waiting all-human 2-slot team. Does not create or assign a Room, so the
    /// pair stays queued. CPU stand-in node ids are deterministic (human node + 1, or the next
    /// unused id) so both homes of a split-home pair build the same list.
    /// </summary>
    public PracticeCpuBattle? PracticeCpuBattleFor(uint nodeId, double now)
    {
        if (!TeamUpWaitPracticeCpuBattle || nodeId == 0) return null;
        Unit? t;
        lock (_gate)
        {
            if (_byNode.TryGetValue(nodeId, out var local) && local.Room == null && local.Reserved == null)
                t = local;
            else
                t = FedEnabled
                    ? _remote.Values.FirstOrDefault(u =>
                        u.NodeIds.Contains(nodeId) && u.Room == null && u.Reserved == null &&
                        u.Remote is { } r && r.ExpiresAt > now)
                    : null;
            if (t == null || t.Room != null || t.Reserved != null || !IsLoneDuo(t)) return null;
            var me = t.Clients.FirstOrDefault(c => c.NodeId == nodeId && Unit.IsHuman(c));
            if (me == null) return null;
            var humans = t.Clients.Where(Unit.IsHuman).OrderBy(c => c.NodeId).ToList();
            if (humans.Count != 2) return null;
            var humanIds = humans.Select(c => c.NodeId).ToList();
            var npcs = new List<Client>();
            foreach (var h in humans)
            {
                var n = PracticeStandInNode(h.NodeId, humanIds);
                if (n == 0) return null;
                npcs.Add(StandIn(h, n));
            }
            var all = humans.Select(c => (Group: 0u, Client: c))
                .Concat(npcs.Select(c => (Group: 1u, Client: c)))
                .ToList();
            var list = NetDiag.SamePublicIpUseLan(me, all, out var rewritten);
            var roomId = t.PracticeRoomId != 0 ? t.PracticeRoomId : WaitingPracticeRoomIdFor(humanIds, t.ApplyId);
            t.PracticeRoomId = roomId;
            bool first;
            lock (_practiceLogged)
            {
                if (_practiceLogged.Count > 4096) _practiceLogged.Clear();
                first = _practiceLogged.Add((t.LeaderNode, 0xC0000000u)); // once per team, not per poller
            }
            if (first)
            {
                Log?.Invoke($"PRACTICE-CPU-BATTLE nodes=[{string.Join(",", humanIds)}] room={roomId} apply={t.ApplyId} " +
                            $"for={nodeId} humans=2 cpu=2 rewritten={rewritten}");
            }
            return new PracticeCpuBattle(roomId, t.ApplyId, list);
        }
    }

    /// <summary>Deterministic stand-in id so every home agrees: prefer human+1 if that is not a human in this pair.</summary>
    private static uint PracticeStandInNode(uint humanNode, IReadOnlyCollection<uint> humanNodes)
    {
        if (humanNode == uint.MaxValue) return 0;
        for (uint d = 1; d <= 8; d++)
        {
            var n = humanNode + d;
            if (n != 0 && !humanNodes.Contains(n)) return n;
        }
        return 0;
    }

    /// <summary>Called when a practice-room result arrives: log only; the pair stays queued until a
    /// real room forms or the cabinet leaves. Guess: the next CheckMatching after the practice result
    /// (or a re-entry) is how a later 4-human room is picked up, because CheckMatching has no
    /// "keep searching" flag and the game likely stops polling during the fight.</summary>
    public void NotePracticeResult(uint roomId, double now = 0)
    {
        if (!IsWaitingPracticeRoomId(roomId)) return;
        lock (_gate)
        {
            foreach (var t in _byNode.Values.Concat(_remote.Values).Distinct())
            {
                if (t.PracticeRoomId != roomId) continue;
                Log?.Invoke($"PRACTICE-RESULT-IGNORED room={roomId} nodes=[{string.Join(",", t.NodeIds.OrderBy(x => x))}] " +
                            $"(no stats; pair still queued, now={now:0.###})");
            }
        }
    }

    private static bool InPracticeBattle(Unit t) => t.PracticeRoomId != 0 && t.Room == null;

    /// <summary>
    /// Mix / free-mixed shuffle (worlds 23 / 25): never form a short 2-human room, even when
    /// <see cref="NoCpuPartner"/> is off. Two or three solos stay queued so a later 1v1 group can merge
    /// into one 4-human 2v2 before CheckMatching answers. Once a 2-human room has been answered the game
    /// starts a 1+CPU vs 1+CPU match that cannot be merged and hangs on the results screen
    /// (hang-0034 / hang-0057 / hang-0114, official LM). Off on the matchmaker object (tests opt in);
    /// OnlineMatching.ShuffleHoldForMerge defaults true. Not applied to Fes 1on1 (world 20).
    /// CrossWorldTeamRooms is unchanged (keep false).
    /// </summary>
    public bool ShuffleHoldForMerge { get; set; } = false;

    /// <summary>
    /// [class merge] Class Match (worlds 13 solo / 14 team) normally keeps each class (attr2: 1 Pilot, 2 Valiant,
    /// 3 Ace, 4 Over) in its own queue. With few players online a promoted card would then only ever meet CPUs. When
    /// on, a ranked searcher that has waited <see cref="ClassMergeAfterSeconds"/> without a same-class room may meet
    /// the adjacent class (distance 1); every further <see cref="ClassMergeWidenSeconds"/> widens by one class, up to
    /// <see cref="ClassMergeMaxDistance"/>. Same-class rooms are always preferred (room score), the level band still
    /// applies, and solo (13) and team (14) entries never mix (different worlds). Unknown class (0 / out of range)
    /// never merges. Off by default (matchmaker and config). CrossWorldTeamRooms is unchanged (keep false).
    /// </summary>
    public bool ClassMergeWhenThin { get; set; } = false;
    /// <summary>Seconds (longer waiter) before the adjacent class is allowed. Default 20.</summary>
    public double ClassMergeAfterSeconds { get; set; } = 20;
    /// <summary>Seconds per extra class of distance after the first. 0 = jump to <see cref="ClassMergeMaxDistance"/>. Default 30.</summary>
    public double ClassMergeWidenSeconds { get; set; } = 30;
    /// <summary>Largest class distance ever merged (1 = adjacent only). Default 1; 0 turns the merge off.</summary>
    public int ClassMergeMaxDistance { get; set; } = 1;
    /// <summary>[class merge] rooms formed with more than one class (status / tests).</summary>
    public long ClassMergeRooms { get; private set; }

    private static bool KnownClass(Unit u) => u.Attr2 is >= 1 and <= 4;

    /// <summary>Bucket key: the class-free key for ranked entries when <see cref="ClassMergeWhenThin"/> is on.</summary>
    private string BucketKey(Unit u) =>
        u.World == OnlineTagWorld ? u.BaseKey
        : ClassMergeWhenThin && u.Ranked && ClassMergeMaxDistance > 0 && KnownClass(u) && u.MergeKey.Length > 0 ? u.MergeKey
        : u.Key;

    /// <summary>Largest class distance allowed after waiting <paramref name="waited"/> seconds (0 = same class only).</summary>
    public int ClassMergeDistance(double waited)
    {
        if (_humanFirstRelax && ClassMergeWhenThin) return Math.Max(0, ClassMergeMaxDistance);
        if (!ClassMergeWhenThin || ClassMergeMaxDistance <= 0 || waited < ClassMergeAfterSeconds) return 0;
        if (ClassMergeWidenSeconds <= 0) return ClassMergeMaxDistance;
        var extra = (int)Math.Floor((waited - ClassMergeAfterSeconds) / ClassMergeWidenSeconds);
        return Math.Min(ClassMergeMaxDistance, 1 + Math.Max(0, extra));
    }

    /// <summary>[class merge] set while the same-class passes run on a merged bucket.</summary>
    private bool _classStrict;

    private bool ClassMergeAllowed(Unit a, Unit b, double now) =>
        !_classStrict && a.Ranked && b.Ranked && a.World == b.World && KnownClass(a) && KnownClass(b) &&
        a.MergeKey.Length > 0 && a.MergeKey == b.MergeKey &&
        Math.Abs(a.Attr2 - b.Attr2) <= ClassMergeDistance(now - Math.Min(a.Created, b.Created));

    /// <summary>Mix Match and free-mixed: the shuffle / solo-sortie pool.</summary>
    public static bool IsShuffleWorld(uint world) => world is 23 or 25;

    /// <summary>True when this unit must not get a short-handed or CPU-fill room.</summary>
    private bool HoldShortRooms(Unit a) =>
        !a.OneOnOne && !a.Pair && (NoCpuPartner || (ShuffleHoldForMerge && IsShuffleWorld(a.World)));

    /// <summary>Shuffle hold only (Mix / free-mixed), independent of the global NoCpuPartner switch.</summary>
    private bool ShuffleHold(Unit a) => ShuffleHoldForMerge && IsShuffleWorld(a.World) && !a.OneOnOne && !a.Pair;

    /// <summary>
    /// 0 = same as <see cref="PairNeverCpu"/> (never a CPU fallback for a searching duo).
    /// Negative (default -1) = leave <see cref="ContinuePairMode"/> alone. Only 0 changes behaviour.
    /// </summary>
    public double PairCpuFallbackSeconds { get; set; } = -1;

    /// <summary>True when a searching all-human duo must be kept queued with no CPU room.</summary>
    public bool HoldPairsWithoutCpu => PairNeverCpu || PairCpuFallbackSeconds == 0 || PairPracticeSearch;

    /// <summary>
    /// Black-screen fix (4-cab test 2026-11-23 12:10 PT): with <see cref="HoldPairsWithoutCpu"/> a lone all-human duo
    /// (pair [1146,2872], entry 12:10:02 PT) was held with no room; at about 28 s both cabs' waiting party practice
    /// stalled (12:10:30), the game showed ONLINE_BATTLE_ERROR_MESSAGE_PARTNER (12:10:40), disbanded the pair
    /// (CAcSeqPracticePostCheck 12:10:51) and both cabs sat on a black screen until the player backed out (12:12:58).
    /// The hold answers the 2026-11-15 question (does the cab practise while it polls?): it does not survive past the
    /// in-game pair timer. So a held duo now gets the team vs 2 CPU stand-ins room (the shape the game plays, 01:23 PT
    /// 2026-11-15; no human gets a CPU partner, and no solo is ever put with the pair) once it has waited this many
    /// seconds without a 4-human room. Must stay well under the ~28 s stall. 0 = hold until the cabinet's own timeout
    /// (the old experiment).
    /// </summary>
    public double PairHoldMaxSeconds { get; set; } = 0;

    /// <summary>
    /// Log every pair Entry / Check / Cancel / drop with timestamps, the answer, and poll gaps (PAIR-SEARCH
    /// lines). Auto-enabled in Program.cs when <see cref="HoldPairsWithoutCpu"/> is on.
    /// </summary>
    public bool PairSearchLog { get; set; } = false;

    /// <summary>
    /// After CancelMatching (or a stale / matching-timeout drop) of an all-human duo, keep those node ids
    /// and cabinet serials out of human rooms until the cab enters with a new node id (IssueNodeId after a
    /// clean restart) or this many seconds have passed. Default 180. 0 = off. Negative = no time expiry.
    /// </summary>
    public double PairCancelQuarantineSeconds { get; set; } = 180;

    /// <summary>
    /// When a results-screen Team Up pair (an all-human 2-slot team entry, not a pair-world or 1on1
    /// search) sends CancelMatching within this many seconds of the start of its search, keep the pair
    /// queued instead of dropping it. A re-entry of the same two nodes during the grace that follows
    /// (also this many seconds after the swallowed cancel) resumes that search: same wait clock, no
    /// new queue slot. Covers the cabinet's ~25-28 s team-leave / partner-lost cancel. Default 30.
    /// 0 = off. A cancel after the window, a stale or timeout drop after the grace, or a solo
    /// re-entry still ends the search. Never fills the pair with CPU and never places it with solos.
    /// Does not write match results.
    /// </summary>
    public double TeamUpCancelGraceSeconds { get; set; } = 30;

    /// <summary>
    /// [TeamUpWaitPracticeRoster] Default false. The 2026-11-26 7:00 PT test showed that a 2-client
    /// WAIT list with no room_id is treated as "match found" (the leader stops polling) but is not
    /// played, so the pair goes stale. Leave this off. See <see cref="TeamUpWaitPracticeCpuBattle"/>.
    /// </summary>
    public bool TeamUpWaitPracticeRoster { get; set; } = false;

    /// <summary>
    /// [TeamUpWaitPracticeCpuBattle] Default false. On CheckMatching WAIT for a waiting all-human
    /// 2-slot team, return the humans-vs-CPU practice shape the game has actually played: a practice
    /// room_id and apply_id, two humans in group 0, two CPU stand-ins in group 1 (dummy PCB serial,
    /// property 0 = "N", no address, deterministic second node id). The pair stays queued (no Room
    /// is committed). Practice room ids are in 0x7F000000..0x7FFFFFFF so they never collide with
    /// ordinary rooms or federated room ids, and result / stats / leaderboard writes for those ids
    /// are ignored. Same-shop humans get LAN addresses. Both homes of a split-home pair answer with
    /// the same room id and client list. Solo WAIT is unchanged. Never places the pair with solos.
    /// Does not use the ranked ContinuePair VsCpu path (that path ends the search and saves a result).
    /// CrossWorldTeamRooms is unchanged (keep false).
    /// </summary>
    public bool TeamUpWaitPracticeCpuBattle { get; set; } = false;

    private readonly HashSet<(uint Leader, uint Node)> _practiceLogged = new();

    /// <summary>In-game pair search / partner-lost timer (~30 s) used only in PAIR-SEARCH log wording.</summary>
    public const double PairTimerHintSeconds = 30;

    private readonly Dictionary<(uint Node, string Serial), (double At, string? Source, string Reason)> _quarantine = new();
    private const int QuarantineMax = 4096;

    private readonly List<Room> _cpuRooms = new();             // recent humans-vs-CPU rooms (SoloPairReturnWait)
    // recently ended duo searches, so PAIR-SEARCH can still tag a later Cancel / unhandled MMS method
    private readonly Dictionary<uint, (string Detail, double At)> _recentPairSearch = new();
    private const double PairSearchRemember = 180;

    public static ContinuePairPolicy ParseContinuePairMode(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "cancel" => ContinuePairPolicy.Cancel,
        "vscpu" or "vs-cpu" or "cpu" => ContinuePairPolicy.VsCpu,
        _ => ContinuePairPolicy.Off,
    };

    /// <summary>Last room side of each node (room id, group id, made at), kept even when PostMatchWindow is 0.</summary>
    private readonly Dictionary<uint, (uint Room, uint Group, double At)> _lastSideByNode = new();
    private readonly Dictionary<uint, (uint Room, double At)> _lastRoomByNode = new();
    private readonly Dictionary<string, (uint Room, double At)> _lastRoomByIp = new();
    private const int LastRoomMax = 4096;
    private readonly HashSet<(string, string)> _warned = new();
    /// <summary>First node id issued by this process (0 = unknown). An unknown node below it was issued before a
    /// server restart, so its wait was lost: answer MATCH_CANCELED instead of ERR_MATCH_NOENTRY.</summary>
    public uint FirstNodeThisRun { get; set; }
    /// <summary>
    /// security hardening 2026-11-15 (Security.BindMatchNodesToSourceIp): CheckMatching / CancelMatching for a node
    /// whose EntryMatching came from a recorded source IP are refused from any other source (ERR_MATCH_NOENTRY /
    /// ignored), so node ids (sequential, guessable) cannot be used to read another cabinet's room roster or
    /// cancel its search. Off by default here; the config default is on.
    /// </summary>
    public bool BindNodesToSource { get; set; } = false;
    private readonly HashSet<(uint, string)> _sourceWarned = new();
    /// <summary>Network realms (NetDiag.DefaultRealms by default). null = realm matching off: one pool per mode.</summary>
    public IReadOnlyList<(string Name, string Cidr)>? Realms { get; set; } = NetDiag.DefaultRealms;
    /// <summary>In-store worlds: only cabinets of one shop may meet (shop code + <see cref="NetDiag.ShopSite"/>).</summary>
    public static readonly HashSet<uint> InStoreWorlds = new() { 15, 16 };
    /// <summary>"Site" (default): in-store pool = shop code + shop site; "ShopCode": shop code only (upstream-like).</summary>
    public string InStoreScope { get; set; } = "Site";
    /// <summary>Shop overrides: a shop on several public IPs / a range (see OnlineMatching.ShopKeys).</summary>
    public IReadOnlyList<(string Name, System.Net.IPNetwork Net)> ShopKeys { get; set; } = Array.Empty<(string, System.Net.IPNetwork)>();

    /// <summary>
    /// rematch cooldown 2026-11-16 (LA, 4 cabs on one LAN): room 19 (mix) was an exact rematch of room 18 (same node ids
    /// 1406/1400/1404/1402, same teams) made the second the 4th cab re-entered, 27 s after room 18's results, and two cabs
    /// got 21-01 while loading; room 13 (class) was an exact rematch of room 12, ~46 s after, no result. Two human nodes
    /// whose last room is the same room are not placed in a room together again until this many seconds after that room's
    /// FIRST re-entry (the first EntryMatching of any of its nodes after it, i.e. about 27 s after its results).
    /// Only humans-vs-humans rooms count as the earlier room (not humans-vs-CPU, lone-team or pair-world rooms), and only
    /// rooms made of SOLO entries are held (2v2 4 solos / short-handed, 1on1, solo-pair CPU rooms): both failures
    /// were 4 solo entries, while rooms with a team entry (a continued duo regrouping with its former opponents: 09:01:59Z
    /// room 3 one second after all four re-entered, 10:17:28Z room 8) played, so continue-pair / after-CPU / cross-world
    /// rooms are unchanged. Pair-world rooms are exempt. Pure-solo exact rematches that played (08:16:38Z, 08:59:02Z,
    /// 00:25:21Z) had the first returner waiting 45-51 s; the two failures 0 s and 20 s. Rooms without such a pair still
    /// form at once, and the held group may meet again once the cooldown has passed. Logs REMATCH-COOLDOWN defer /
    /// placed. 0 = off (default here; the config default is 30).
    /// </summary>
    public double RematchCooldownSeconds { get; set; } = 0;
    /// <summary>ROOM-END / ROOM-SUMMARY lines (logging only). Off by default here; config default on.</summary>
    public bool RoomEndLog { get; set; } = false;
    /// <summary>ROOM-END: no re-entry / cancel this many seconds after the match = timeout.</summary>
    public double RoomEndTimeoutSeconds { get; set; } = 900;

    // node -> (room, at): the node's first EntryMatching after its last room (rematch cooldown + ROOM-END)
    private readonly Dictionary<uint, (uint Room, double At)> _reentryByNode = new();
    private readonly HashSet<uint> _pvpRoomIds = new();   // rooms with humans on both sides and no CPU stand-ins
    private readonly Dictionary<uint, double> _roomFirstReentry = new();   // room -> first EntryMatching of any of its nodes
    private readonly List<(List<Unit> Units, string Why, double Until)> _cooldownDefers = new();
    private readonly HashSet<string> _cooldownLogged = new();

    private sealed class RoomTrack
    {
        public required Room Room;
        public required string WorldName;
        public required List<Client> Humans;
        public readonly Dictionary<uint, double> Fetched = new();
        public readonly Dictionary<uint, (double At, string Reason)> Ended = new();
        /// <summary>[repeat-failure bench] node -> the card (am) id it entered with, for the ROOM-FAIL log only.</summary>
        public readonly Dictionary<uint, uint> AmByNode = new();
        /// <summary>[repeat-failure bench] re-entries within RoomFailSeconds; ROOM-FAIL logged; bench judgment done.</summary>
        public int ShortEnds;
        public bool FailLogged, FailJudged;
        /// <summary>[2026-12-08 remote bench] Host side: (home|cab key, client) of every other server's human in this room.</summary>
        public readonly List<(string Key, Client C)> Remotes = new();
        /// <summary>[2026-12-08 remote bench] The failed cross-server room was noted (remote runs, rematch cooldown).</summary>
        public bool CrossFailNoted;
        /// <summary>[2026-12-08 dead-room release] local node -> searches refused while this cross-server room was loading.</summary>
        public readonly Dictionary<uint, int> HeldReentries = new();
        /// <summary>[2026-12-08 dead-room release] every local cab gave up on it: it is no longer kept as loading.</summary>
        public bool Released;
        /// <summary>[2026-12-09 fast room fail] A DEAD report dropped this room.</summary>
        public bool DeadNoted;
        /// <summary>[2026-12-13 room disconnect v2] The room was already let go (a cab searched again) when its first DEAD report came:
        /// its reports are cabs giving up and name nobody.</summary>
        public bool ReleasedBeforeDead;
        /// <summary>[2026-12-10 no-show seat] The room was judged (dropped for an absent seat, or all seats showed up).</summary>
        public bool NoShowDone;
        /// <summary>[2026-12-10 cross-server rooms] Host side: this room's only local cab had its run counted (judged against the
        /// other servers' cabs).</summary>
        public bool LoneCounted;
    }
    private readonly Dictionary<uint, RoomTrack> _rooms = new();
    /// <summary>Room ids that have been returned by at least one CheckMatching (independent of RoomEndLog).</summary>
    private readonly HashSet<uint> _fetchedRooms = new();
    /// <summary>Rooms that have fully ended (every human left) or were dissolved; never returned again.</summary>
    private readonly HashSet<uint> _endedRooms = new();

    // [exvs2-lobbies 2026-11-16] public /status totals: per cabinet (pcb serial + public IP) last contact, and the
    // cabinets placed in a room (until they search again or the in-match window passes). Never exposed one by one.
    private readonly Dictionary<string, double> _statusSeen = new();
    private readonly Dictionary<string, (uint Room, double At)> _statusInMatch = new();
    // [exvs2-lobbies 2026-11-18] last known am_id / mode / class per cabinet key, for GET /players (never public as ids).
    private readonly Dictionary<string, (uint AmId, string World, uint ClassId)> _statusMeta = new();

    // ---- [exvs2-lobbies 2026-11-17] structured match events (Lobbies/StructuredEvents.cs, docs EVENTS.md) ----
    /// <summary>Structured event sink (null = off). Called under the matchmaker lock; must not block (EventLogWriter only enqueues).</summary>
    public Action<ServerInfinite.Lobbies.EventRecord>? Events { get; set; }
    /// <summary>This run's id, part of every match id ("m-&lt;boot&gt;-&lt;room&gt;"). Also served by GET /status.</summary>
    public string BootId { get; init; } = ServerInfinite.Lobbies.EventIds.NewBootId();
    /// <summary>gap_warning when a human cabinet has not fetched its new room after this many seconds (0 = off).</summary>
    public double RoomFetchWarnSeconds { get; set; } = 10;
    public string? MatchIdOf(uint room) => ServerInfinite.Lobbies.EventIds.MatchId(BootId, room);

    private sealed class EvRoom
    {
        public double At;
        public string World = "";
        public readonly Dictionary<uint, string?> CabByNode = new();
        public readonly HashSet<uint> Pending = new();
        public bool Warned;
    }
    private readonly Dictionary<uint, EvRoom> _evRooms = new();

    private ServerInfinite.Lobbies.EventRecord Ev(string name) => new("mm", name);

    private void Emit(ServerInfinite.Lobbies.EventRecord e)
    {
        try { Events?.Invoke(e); } catch (Exception) { /* logging only */ }
    }

    /// <summary>Custom Match / tag worlds where the cabinet sends attr2 = PreLoadCard.matching_tag.id (vsac29 table
    /// [exe addr]). They are Policy.Hard, so rooms never mix; the id is logged as custom_room.</summary>
    public static bool IsCustomRoomWorld(uint world) => world is 6 or 7 or 8 or 9 or 24 or (>= 26 and <= 33);

    private static string? CabOf(Client c) => ServerInfinite.Lobbies.EventIds.Cab(c.PcbSerial);

    private void EvQueueStart(Unit t, string? sourceIp)
    {
        if (Events == null) return;
        var leader = t.Clients[0];
        Emit(Ev(ServerInfinite.Lobbies.EventNames.QueueStart)
            .With("cab", CabOf(leader)).With("node", leader.NodeId).With("apply", t.ApplyId).With("world", t.WorldName)
            .With("slots", t.Slots).With("team", t.Humans.Count() > 1 ? t.Humans.Select(CabOf).OfType<string>().ToList() : null)
            .With("cpu_partner", t.HasCpuPartner ? true : null)
            .With("custom_room", t.CustomRoomId > 0 ? (object?)t.CustomRoomId : null)
            .With("ip", ServerInfinite.Lobbies.EventIds.Ip(sourceIp)));
    }

    private void EvQueueStop(Unit t, double? now, string reason)
    {
        if (Events == null || t.Room != null || t.Clients.Count == 0) return;
        var leader = t.Clients[0];
        Emit(Ev(ServerInfinite.Lobbies.EventNames.QueueStop)
            .With("cab", CabOf(leader)).With("node", leader.NodeId).With("apply", t.ApplyId).With("world", t.WorldName)
            .With("reason", reason).With("waited_s", now is double n ? Math.Round(n - t.Created, 1) : null));
    }

    private void EvRoomCreated(Unit u, Room room)
    {
        if (Events == null || _evRooms.ContainsKey(room.RoomId)) return;
        var ev = new EvRoom { At = room.At, World = u.WorldName };
        foreach (var rc in room.Clients)
            if (Unit.IsHuman(rc.Client))
            {
                ev.CabByNode[rc.Client.NodeId] = CabOf(rc.Client);
                ev.Pending.Add(rc.Client.NodeId);
            }
        _evRooms[room.RoomId] = ev;
        if (_evRooms.Count > 2048)
            foreach (var k in _evRooms.OrderBy(kv => kv.Value.At).Take(_evRooms.Count - 1024).Select(kv => kv.Key).ToList())
                _evRooms.Remove(k);
        var humans = room.Clients.Where(rc => Unit.IsHuman(rc.Client)).ToList();
        Emit(Ev(ServerInfinite.Lobbies.EventNames.RoomCreated)
            .With("match", MatchIdOf(room.RoomId)).With("room", room.RoomId).With("world", u.WorldName)
            .With("humans", humans.Count).With("seats", room.Clients.Count).With("cpu", room.Clients.Count - humans.Count)
            .With("cabs", humans.Select(rc => CabOf(rc.Client) ?? "-").ToList())
            .With("groups", humans.Select(rc => rc.GroupId).ToList())
            .With("nodes", humans.Select(rc => rc.Client.NodeId).ToList()));
    }

    private void EvFetch(Unit t, uint nodeId, double now)
    {
        if (Events == null || t.Room == null || !_evRooms.TryGetValue(t.Room.RoomId, out var ev) || !ev.Pending.Remove(nodeId)) return;
        var cab = ev.CabByNode.TryGetValue(nodeId, out var c) ? c : null;
        var match = MatchIdOf(t.Room.RoomId);
        Emit(Ev(ServerInfinite.Lobbies.EventNames.MatchFound)
            .With("match", match).With("room", t.Room.RoomId).With("cab", cab).With("node", nodeId).With("apply", t.ApplyId)
            .With("world", ev.World).With("wait_s", Math.Round(t.Room.At - t.Created, 1)).With("fetch_s", Math.Round(now - t.Room.At, 1)));
        Emit(Ev(ServerInfinite.Lobbies.EventNames.LoadStart)
            .With("match", match).With("room", t.Room.RoomId).With("cab", cab).With("node", nodeId));
    }

    private void EvRoomEnd(uint roomId, Client h, double sinceMatch, bool fetched, string reason)
    {
        if (Events == null) return;
        var kind = reason.Split(' ')[0];
        var match = MatchIdOf(roomId);
        Emit(Ev(ServerInfinite.Lobbies.EventNames.RoomEnded)
            .With("match", match).With("room", roomId).With("cab", CabOf(h)).With("node", h.NodeId)
            .With("reason", kind).With("since_s", Math.Round(sinceMatch, 1)).With("fetched", fetched));
        // a cancel right after the match, or no sign of life for RoomEndTimeoutSeconds, is how a drop looks from here
        if (kind is "cancel-after-match" or "timeout")
            Emit(Ev(ServerInfinite.Lobbies.EventNames.Disconnect)
                .With("match", match).With("room", roomId).With("cab", CabOf(h)).With("node", h.NodeId)
                .With("reason", kind).With("since_s", Math.Round(sinceMatch, 1)));
    }

    private void EvSweep(double now)
    {
        if (Events == null || RoomFetchWarnSeconds <= 0) return;
        foreach (var (roomId, ev) in _evRooms)
        {
            if (ev.Warned || ev.Pending.Count == 0 || now - ev.At < RoomFetchWarnSeconds) continue;
            ev.Warned = true;
            foreach (var n in ev.Pending)
                Emit(Ev(ServerInfinite.Lobbies.EventNames.GapWarning)
                    .With("match", MatchIdOf(roomId)).With("room", roomId).With("cab", ev.CabByNode.GetValueOrDefault(n)).With("node", n)
                    .With("stage", "fetch").With("after", ServerInfinite.Lobbies.EventNames.RoomCreated)
                    .With("waited_s", Math.Round(now - ev.At, 1)).With("limit_s", RoomFetchWarnSeconds));
        }
    }
    private const int StatusTrackMax = 8192;
    private const int RoomTrackMax = 1024;

    public Matchmaker(double fillAfter = 30, bool allowPartial = true, double softWait = 15, int seed = 0,
        FillTimerMode fillTimerMode = FillTimerMode.Rolling, double maxFillWait = 90)
    {
        FillAfter = fillAfter;
        AllowPartial = allowPartial;
        SoftWait = softWait;
        FillTimerMode = fillTimerMode;
        MaxFillWait = maxFillWait;
        _rng = seed == 0 ? new Random() : new Random(seed);
    }

    /// <summary>
    /// Bind the shared tag codes this am_id will search with on world 5. Called by the card server
    /// (LoadCard / /tag/register) before the cabinet's EntryMatching arrives. Empty codes clear the binding.
    /// </summary>
    public void RegisterTagSearch(uint amId, IEnumerable<string> codes)
    {
        if (amId == 0) return;
        if (Invites != null)
        {
            Invites.RegisterSearch(amId, codes);
            return;
        }
        var list = (codes ?? Array.Empty<string>())
            .Select(TagInviteStore.Normalize)
            .Where(c => c.Length == TagInviteStore.CodeLength)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        lock (_gate)
        {
            if (list.Length == 0) _tagByAm.Remove(amId);
            else _tagByAm[amId] = list;
        }
    }

    private string[] LookupTagCodes(uint amId)
    {
        if (amId == 0) return Array.Empty<string>();
        if (Invites != null) return Invites.CodesForAm(amId).ToArray();
        // Entry already holds _gate; RegisterTagSearch also takes _gate when Invites is null.
        return _tagByAm.TryGetValue(amId, out var list) ? list : Array.Empty<string>();
    }

    /// <summary>Wire pilot ids this online-tag search is waiting for (from its codes, else from the pair key).</summary>
    private List<uint> ExpectedPartners(Unit t, out bool openCode)
    {
        openCode = false;
        var own = t.Players.Count > 0 ? t.Players[0].BanapassportAmId : 0;
        var partners = new List<uint>();
        foreach (var code in t.TagCodes)
        {
            var inv = Invites?.Get(code);
            if (inv == null) continue;
            if (!inv.Joined) { openCode = true; continue; }
            var other = inv.CreatorPilotId == own ? inv.PartnerPilotId : inv.CreatorPilotId;
            if (other != 0 && other != own && !partners.Contains(other)) partners.Add(other);
        }
        // same-server / legacy search: attr2 = min(own, partner), so it names the partner only when the partner is lower
        if (t.TagCodes.Length == 0 && t.Attr2 > 0 && t.Attr2 != own && t.Attr2 <= uint.MaxValue)
            partners.Add((uint)t.Attr2);
        return partners;
    }

    /// <summary>[2026-12-10 team-up status] What a card's team-up search is waiting for, for the presence reply (words only; no ids, codes or
    /// addresses). Built from the same facts as <see cref="LogPartnerWait"/>: null = nothing to say (not in a team-up search, or no partner named).
    /// "partner_not_searching" (the partner is in no queue), "partner_in_team_up" (this card searches another mode, e.g. a custom room's tag
    /// search, while the partner is in Team Up), "partner_other_mode" (the partner is queued but cannot pair), "paired" (the pair room formed).</summary>
    public string? TeamUpState(uint pilotId, double now)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            // a unit that was put into a room has left the queue (it is still known by its nodes)
            var u = _queue.FirstOrDefault(x => x.AmIds.Contains(pilotId)) ?? _byNode.Values.FirstOrDefault(x => x.Room != null && x.AmIds.Contains(pilotId));
            if (u == null) return null;
            var inTeamUp = u.Pair && u.World == OnlineTagWorld;
            if (u.Room != null)
                return inTeamUp && !RoomIsTornDown(u.Room) && IsPairPracticeRoom(u.Room) ? "paired" : null;
            List<uint> partners;
            if (inTeamUp) partners = ExpectedPartners(u, out _);
            else
            {
                // a tag search in another mode: the partner comes from this card's own tag codes (never a pair key)
                var codes = LookupTagCodes(pilotId);
                if (codes.Length == 0) return null;
                var probe = new Unit { TagCodes = codes };
                probe.Players.Add(new Player { BanapassportAmId = pilotId });
                partners = ExpectedPartners(probe, out _);
            }
            string? best = null;
            int Rank(string? w) => w switch { "partner_in_team_up" => 3, "partner_other_mode" => 2, "partner_not_searching" => 1, _ => 0 };
            foreach (var p in partners)
            {
                var other = _queue.FirstOrDefault(x => !ReferenceEquals(x, u) && x.Room == null && x.AmIds.Contains(p));
                string? w;
                if (other == null) w = "partner_not_searching";
                else if (inTeamUp) w = "partner_other_mode";   // queued, but cannot pair (TAG-WAIT)
                else if (other.Pair && other.World == OnlineTagWorld) w = "partner_in_team_up";
                else if (other.World == u.World && other.Key == u.Key) w = null;   // the same search: they meet there
                else w = "partner_other_mode";
                if (Rank(w) > Rank(best)) best = w;
            }
            return best;
        }
    }

    /// <summary>One diagnostics line for a world-5 search that has waited <see cref="PartnerWaitLogAfter"/> s (holds _gate).</summary>
    private void LogPartnerWait(Unit t, double now)
    {
        var waited = $"{now - t.Created:0}s";
        var tag = t.TagCodes.Length > 0 ? $" tag={string.Join(",", t.TagCodes.Select(TagInviteStore.MaskCode))}" : $" key={t.Attr2}";
        var partners = ExpectedPartners(t, out var openCode);
        var line = $"TAG-WAIT node={t.LeaderNode} am={string.Join(",", t.AmIds)}";
        if (partners.Count == 0)
        {
            Log?.Invoke($"{line} waiting for partner (unknown{(openCode ? ": code not joined yet" : "")}): no partner searching after {waited}{tag}");
            return;
        }
        foreach (var p in partners)
        {
            var other = _queue.FirstOrDefault(u => !ReferenceEquals(u, t) && u.Room == null && u.AmIds.Contains(p));
            if (other == null)
                Log?.Invoke($"{line} waiting for partner {p}: partner not searching ({waited}{tag})");
            else
                Log?.Invoke($"{line} waiting for partner {p}: partner is in the queue as node={other.LeaderNode} " +
                            $"{other.WorldName} key={other.Key}" +
                            (other.TagCodes.Length > 0 ? $" tag={string.Join(",", other.TagCodes.Select(TagInviteStore.MaskCode))}" : "") +
                            $" but cannot pair ({waited}{tag})");
        }
    }

    private static bool TagCodeOverlap(Unit a, Unit b)
    {
        if ((a.Remote != null) != (b.Remote != null))
        {
            // [federation] tickets carry only hashes of the shared tag codes, never the codes
            var ha = a.Remote != null ? a.TagCodes : a.TagCodes.Select(FedTagHash).ToArray();
            var hb = b.Remote != null ? b.TagCodes : b.TagCodes.Select(FedTagHash).ToArray();
            return ha.Any(x => hb.Contains(x, StringComparer.Ordinal));
        }
        foreach (var c in a.TagCodes)
            if (b.TagCodes.Any(o => string.Equals(c, o, StringComparison.OrdinalIgnoreCase)))
                return true;
        return false;
    }

    /// <summary>Parse OnlineMatching.FillTimerMode. Unrecognized or empty values become Rolling.</summary>
    public static FillTimerMode ParseFillTimerMode(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return FillTimerMode.Rolling;
        if (s.Equals("FromFirst", StringComparison.OrdinalIgnoreCase)) return FillTimerMode.FromFirst;
        return FillTimerMode.Rolling;
    }

    /// <summary>
    /// Whether a short-handed room may form for this compatible set ({<paramref name="a"/>} + <paramref name="pool"/>).
    /// Rolling: FillAfter since the most recent join, or MaxFillWait since the first join (if MaxFillWait &gt; 0).
    /// FromFirst: FillAfter since the anchor <paramref name="a"/>, or the same MaxFillWait cap.
    /// </summary>
    private bool ReadyForPartial(Unit a, List<Unit> pool, double now)
    {
        if (!AllowPartial) return false;
        var first = a.Created;
        var last = a.Created;
        foreach (var u in pool)
        {
            if (u.Created < first) first = u.Created;
            if (u.Created > last) last = u.Created;
        }
        var inStore = InStoreWorlds.Contains(a.World);
        var fillAfter = inStore && InStoreFillAfter > 0 ? InStoreFillAfter : FillAfter;
        var maxFillWait = inStore && InStoreMaxFillWait > 0 ? InStoreMaxFillWait : MaxFillWait;
        if (maxFillWait > 0 && now - first >= maxFillWait) return true;
        if (FillTimerMode == FillTimerMode.FromFirst)
            return now - a.Created >= fillAfter;
        return now - last >= fillAfter;
    }

    public int QueueLength { get { lock (_gate) return _queue.Count; } }

    public ErrorCode Entry(Request.EntryMatching e, double now, string? sourceIp = null)
    {
        var t = Unit.From(e, now);
        t.OneOnOne = !t.Pair && OneOnOneWorlds.Contains(t.World);
        if (!t.Pair && !t.OneOnOne && t.CustomRoomId > 0 && CustomRoomFesRule != null)
        {
            uint? fes = null;
            try { fes = CustomRoomFesRule(t.CustomRoomId); }
            catch (Exception ex) { Warn?.Invoke($"custom room {t.CustomRoomId} fes lookup failed: {ex.Message}"); }
            if (fes is uint f && CustomRoomLimits.IsOneOnOneFes(f))
            {
                t.OneOnOne = true;
                Log?.Invoke($"entry node={e.Myclient?.NodeId} custom_room={t.CustomRoomId} fes={f}: 1on1 room (2 humans, no CPU seats)");
            }
        }
        lock (_gate)
        {
            t.RecentTeammates = IsContinuePair(t, now);
            t.AfterCpuRoom = t.RecentTeammates && IsAfterCpuRoom(t, now);
            t.ContinuePair = ContinuePairScope == ContinuePairScopeKind.AnyDuo ? IsLoneDuo(t) : t.RecentTeammates;
        }
        if (Realms != null)
            t.Realms = t.Humans.Select(c => NetDiag.Realm(c.GlobalIpaddress, Realms)).Where(r => r != "unknown").ToHashSet();
        if (InStoreWorlds.Contains(t.World) && !string.Equals(InStoreScope, "ShopCode", StringComparison.OrdinalIgnoreCase))
        {
            var shopSite = NetDiag.ShopSite(e.Myclient, sourceIp, Realms, ShopKeys);
            // [in-store federation] a shop known by its public IP or a configured shop key can meet its own cabinets
            // that search on a peer; the key then carries the shop's tag (a hash, the same on every server) instead.
            if (FedInStore && NetDiag.ShopSiteFederable(shopSite)) t.ShopTag = NetDiag.ShopTag(shopSite);
            var site = t.ShopTag != null ? "|fs:" + t.ShopTag : "|" + shopSite;   // different stores never meet
            t.Key += site;
            t.MergeKey += site;
        }
        if (!string.IsNullOrEmpty(sourceIp)) t.SourceByNode[e.Myclient.NodeId] = NetDiag.Norm(sourceIp);
        lock (_gate)
        {
            Sweep(now);
            DiagUnit("entry", "EntryMatching", "received", t, now, e.Myclient.NodeId);
            // load test 2026-11-13: a node id held by ANOTHER cabinet (different pcb_serial) must not replace or
            // merge into that cabinet's entry (node ids are sequential, so guessable).
            if (e.Myclient.NodeId == 0)
            {
                DiagUnit("entry-guard", "EntryMatching", "zero-node", t, now);
                return ErrorCode.ErrNodeid;   // never issued by IssueNodeId
            }
            // online tag 2026-11-13: pair worlds are solo searches for a partner (codes 0-2 never send groups, 
            // partner-invites.md section 2). A team entry there would make a 3-4 cabinet "pair": refuse it.
            if (t.Pair && t.Slots > 1)
            {
                DiagUnit("entry-guard", "EntryMatching", "pair-world-requires-solo", t, now, e.Myclient.NodeId);
                Log?.Invoke($"entry {t.WorldName} node={e.Myclient.NodeId} refused: pair worlds take solo entries only (groups={t.Slots - 1})");
                return ErrorCode.ErrMatchCondition;
            }
            if (t.OneOnOne && t.Slots > 1)
            {
                DiagUnit("entry-guard", "EntryMatching", "one-on-one-requires-solo", t, now, e.Myclient.NodeId);
                Log?.Invoke($"entry {t.WorldName} node={e.Myclient.NodeId} refused: 1on1 worlds take solo entries only (groups={t.Slots - 1})");
                return ErrorCode.ErrMatchCondition;
            }
            foreach (var c in t.Humans)
                if (_byNode.TryGetValue(c.NodeId, out var owner) &&
                    owner.Clients.Any(x => x.NodeId == c.NodeId && x.PcbSerial != c.PcbSerial))
                {
                    DiagUnit("entry-guard", "EntryMatching", "node-owned-by-other-cabinet", t, now, e.Myclient.NodeId);
                    return ErrorCode.ErrDuplicateEntry;
                }
            if (ResumeFixedRegroup(t, now)) return ErrorCode.Success;
            // load test 2026-11-13: a repeated EntryMatching (same node, same apply_id) that arrives after the
            // unit was matched used to queue a second unit -> the cabinet was put into two rooms.
            // online tag 2026-11-13: same world too, so a leader whose team entry re-uses the node (and apply_id) of its
            // finished world-5 pair search is not handed the old 2-cabinet pair room as its team match.
            if (_byNode.TryGetValue(e.Myclient.NodeId, out var done) && done.Room != null && done.ApplyId == e.ApplyId &&
                done.World == t.World && !RoomIsTornDown(done.Room))
            {
                done.LastSeen = now;
                DiagUnit("entry-guard", "EntryMatching", "retry-existing-room", done, now, e.Myclient.NodeId, once: true);
                return ErrorCode.Success;                              // next CheckMatching returns the same room
            }
            // 2026-11-26 10:37 PT: both leftover pairs re-entered class-team out of a still-loading 4-human
            // room (partners never CheckMatching; only the leaders had fetched). That ended the room and
            // immediately created a replacement. Keep them in the existing match until it is no longer loading.
            if (!IsFixedSplitRequest(t, now) && TryKeepInLoadingFourHumanRoom(e, t, now, sourceIp))
            {
                DiagUnit("entry-guard", "EntryMatching", "kept-loading-room", t, now, e.Myclient.NodeId);
                return ErrorCode.Success;
            }
            // [2026-12-06 netcode active] a cab running a modified exe, or whose netcode is off, never queues (ErrMatchCondition, like the
            // other entry refusals). Checked after the retry shortcuts above so a unit already in a room keeps its room.
            if (NetcodeGateOf(t) is var gate and not NetcodeRefusal.None)
            {
                DiagUnit("entry-guard", "EntryMatching", "netcode-refused", t, now, e.Myclient.NodeId);
                NoteNetcodeGate(t, gate, $"entry {t.WorldName} refused");
                return ErrorCode.ErrMatchCondition;
            }
            // [2026-12-17 maintenance] drain mode: searches already in a room keep it (retry shortcuts above); new searches wait.
            if (MaintenanceGate.Draining)
            {
                DiagUnit("entry-guard", "EntryMatching", "maintenance-drain", t, now, e.Myclient.NodeId);
                return ErrorCode.ErrMaintenance;
            }
            foreach (var c in t.Humans) StatusContact(c, now, searching: true, amId: AmOf(t, c), world: t.WorldName, classId: ClassOf(t));
            foreach (var c in t.Humans) NoteSearchSeen(c, now, AmOf(t, c), t.WorldName, ClassOf(t), RoomTagOf(t));   // [2026-12-08 presence]
            PairTransportValidateEntry(t);
            var pairTransport = PairTransportCapture(t, now);
            CurEndForSearch(t);   // [2026-11-20 current room] searching again: the last room is over
            foreach (var n in t.NodeIds)
            {
                _ended.Remove(n);
                if (!_byNode.TryGetValue(n, out var old) || old.Room != null) continue;
                // disconnect test 2026-11-13: the same leader re-entering with a NEW apply_id (e.g. it lost the
                // connection, came back and picked another mode) was merged into its old entry -> old mode kept.
                // Merge only the partner's own entry or a retry of the same entry.
                if (old.NodeIds.SetEquals(t.NodeIds) && old.Room == null &&
                    IsLoneDuo(old) && IsLoneDuo(t) && InTeamUpCancelGrace(old, now))
                {
                    // same Team Up pair re-entered during cancel grace: resume this search (keep Created)
                    var prevApply = old.ApplyId;
                    old.ApplyId = e.ApplyId;
                    old.LastSeen = now;
                    old.SeenByNode[e.Myclient.NodeId] = now;
                    if (!string.IsNullOrEmpty(sourceIp)) old.SourceByNode[e.Myclient.NodeId] = NetDiag.Norm(sourceIp);
                    old.CancelGraceUntil = 0;
                    if (WantPairSearchLog(old))
                        Log?.Invoke(PairSearchLine("resume", old, now, "WAIT",
                            extra: $"by={e.Myclient.NodeId} apply={e.ApplyId} was-apply={prevApply} " +
                                   $"waited={now - old.Created:0.#}s"));
                    NetEntry(e.Myclient, sourceIp, "resume");
                    PairTransportKeep(old, pairTransport);
                    DiagUnit("entry-guard", "EntryMatching", "cancel-grace-resumed", old, now, e.Myclient.NodeId);
                    return ErrorCode.Success;
                }
                if (old.NodeIds.SetEquals(t.NodeIds) &&
                    (e.Myclient.NodeId != old.LeaderNode || e.ApplyId == old.ApplyId))
                {
                    // the partner cabinet of a fixed pair sent its own entry: merge into the existing unit
                    old.LastSeen = now;
                    if (!string.IsNullOrEmpty(sourceIp)) old.SourceByNode[e.Myclient.NodeId] = NetDiag.Norm(sourceIp);
                    NetEntry(e.Myclient, sourceIp, "merge");
                    PairTransportKeep(old, pairTransport);
                    DiagUnit("entry-guard", "EntryMatching", "merged-existing-search", old, now, e.Myclient.NodeId);
                    return ErrorCode.Success;
                }
                // re-entry replaces a stale wait. disconnect test 2026-11-13: with a tombstone, so a pair leader
                // whose partner re-entered solo on the same node is told MATCH_CANCELED (was ERR_MATCH_NOENTRY).
                Drop(old, now, reason: "replaced by re-entry");
            }
            foreach (var n in t.NodeIds) _ended.Remove(n);
            NoteReentry(t, now);
            // load test 2026-11-13: one queue slot per cabinet. A new entry (new node ids) from a cabinet that still
            // has an older waiting unit (it left without CancelMatching) used to let both match -> two rooms at once.
            // lm-mix test 2026-11-13: same cabinet = same serial + same global IP (serials repeat across stores).
            foreach (var old in _queue.Where(u => u.Room == null &&
                         u.Humans.Any(c2 => t.Humans.Any(c => NetDiag.SameCabinet(c, c2)))).ToList())
                Drop(old, now, reason: "same cabinet entered again");
            foreach (var n in t.NodeIds) _byNode[n] = t;
            RememberLocalCabinet(e.Myclient.NodeId);
            if (ApplyNoShowPriority(t, now))   // [2026-12-10 no-show seat] released from a dead room: front of the queue, wait kept
            {
                _queue.Insert(0, t);
                Log?.Invoke($"NO-SHOW priority nodes=[{string.Join(",", t.NodeIds)}] apply={t.ApplyId}: searching again after a dropped room, waited {now - t.Created:0.#}s counts, front of the queue");
            }
            else _queue.Add(t);
            ObserveFixedEntry(t, now);
            PairTransportKeep(t, pairTransport);
            EvQueueStart(t, sourceIp);
            ReleaseQuarantineIfNewNode(t, now);
            NoteBenchedEntry(t, now);   // [2026-12-07 repeat-failure bench]
            if (IsQuarantinedUnit(t, now) && !t.QuarantineHoldLogged)
            {
                t.QuarantineHoldLogged = true;
                foreach (var c in t.Humans)
                    if (IsQuarantined(c.NodeId, c.PcbSerial ?? "", now))
                        Log?.Invoke($"QUARANTINE hold node={c.NodeId} serial={c.PcbSerial} apply={t.ApplyId} " +
                                    $"answer=WAIT {QuarantineUntilText(c.NodeId, c.PcbSerial ?? "", now)}");
            }
            if (t.Pair && t.World == OnlineTagWorld)
            {
                var am = t.Players.Count > 0 ? t.Players[0].BanapassportAmId : 0;
                t.TagCodes = LookupTagCodes(am);   // holds _gate; LookupTagCodes must not lock it
            }
            NetEntry(e.Myclient, sourceIp, "entry");
            if (NoCpuPartner && !t.OneOnOne && !t.Pair && t.HasCpuPartner)
                (Warn ?? Log)?.Invoke($"NOCPU-WARN node={e.Myclient.NodeId} {t.WorldName} entry has a CPU partner (\"N\"): " +
                                      "never placed while NoCpuPartner is on (its results screen would hang); " +
                                      (PlaceCpuPartnerTeams ? "placed only as a team in a full room vs 2 humans" :
                                       CpuPartnerCancelSeconds > 0 ? $"MATCH_CANCELED after {CpuPartnerCancelSeconds:0}s" : "it waits for its own timeout"));
            TryMatch(now);
            DiagUnit("entry-answer", "EntryMatching", t.Room == null ? "queued" : "room-assigned", t, now, e.Myclient.NodeId);
            Log?.Invoke($"entry {t.WorldName} nodes=[{string.Join(",", t.NodeIds)}] slots={t.Slots} key={t.Key}" +
                        (t.TagCodes.Length > 0 ? $" tag={string.Join(",", t.TagCodes.Select(TagInviteStore.MaskCode))}" : "") +
                        (t.Soft != null ? $" soft={t.Soft}" : "") + $" level={t.Level} queue={_queue.Count}");
            if (WantPairSearchLog(t))
                Log?.Invoke(PairSearchLine("entry", t, now, t.Room == null ? "WAIT" : PairAnswer(t.Room),
                    extra: $"timeout={t.Timeout:0}s continue={(t.ContinuePair ? 1 : 0)} recent={(t.RecentTeammates ? 1 : 0)} " +
                           $"after-cpu={(t.AfterCpuRoom ? 1 : 0)} cpu-wait={ContinuePairWait(t):0.#}s " +
                           $"hold-cpu={(HoldPairsWithoutCpu ? 1 : 0)} queue={_queue.Count}"));
            if (t.World == OnlineTagWorld && t.Attr2 == 0 && t.TagCodes.Length == 0 && t.Room == null)
                (Warn ?? Log)?.Invoke($"TAG-WARN node={e.Myclient.NodeId} online-tag entry with pair key 0 (no partner id from the card server?) - it will never pair");
        }
        return ErrorCode.Success;
    }

    /// <summary>Remember an IssueNodeId batch so a CPU stand-in can use the cabinet's own 2nd id.
    /// When <paramref name="sourceIp"/> is set, leftover room seats for cabinets on that public IP
    /// (no live unit still in the room) are closed so they are never handed out again. Other cabinets
    /// in the same room are left until they re-enter or time out.</summary>
    public void RegisterIssued(IReadOnlyList<uint> ids, string? sourceIp = null, double now = 0)
    {
        if (ids.Count < 2 && string.IsNullOrEmpty(sourceIp)) return;
        lock (_gate)
        {
            FixedRegroupRegistration(ids, sourceIp);
            PairTransportRegistration(ids, sourceIp);
            DiagIssued(ids, now);
            if (ids.Count >= 2)
            {
                _siblings[ids[0]] = ids.Skip(1).ToArray();
                _siblingOrder.Enqueue(ids[0]);
                while (_siblingOrder.Count > SiblingsMax) _siblings.Remove(_siblingOrder.Dequeue());
                foreach (var id in ids) RememberLocalCabinet(id);
            }
            if (!string.IsNullOrEmpty(sourceIp) && now > 0)
                CloseAbandonedRoomsForSource(sourceIp, now, ids);
        }
    }

    /// <summary>Call under _gate. Records a cabinet this matchmaker actually serves.</summary>
    private void RememberLocalCabinet(uint node)
    {
        if (node == 0) return;
        _localCabinets.Add(node);
        if (_localCabinets.Count > LocalCabinetsMax)
            _localCabinets.Clear();
    }

    /// <summary>Pilot ids on the search or room that owns this node, for a card ban checked on each poll.</summary>
    public uint[] AmIdsFor(uint nodeId)
    {
        lock (_gate)
        {
            if (_byNode.TryGetValue(nodeId, out var t)) return t.AmIds.ToArray();
            var remote = _remote.Values.FirstOrDefault(u => u.NodeIds.Contains(nodeId));
            return remote?.AmIds.ToArray() ?? Array.Empty<uint>();
        }
    }

    public (ErrorCode Code, Room? Room, uint ApplyId) Check(uint nodeId, double now, string? sourceIp = null)
    {
        if (ForeignSource(nodeId, sourceIp, "check", now)) return (ErrorCode.ErrMatchNoentry, null, 0);
        (ErrorCode Code, Room? Room, uint ApplyId) r;
        lock (_gate)
        {
            r = CheckCore(nodeId, now);
            DiagCheck(nodeId, now, r);
        }
        LogPairCheck(nodeId, now, r);
        if (Verbose) Log?.Invoke($"check node={nodeId} -> {r.Code} room={r.Room?.RoomId.ToString() ?? "-"}");
        return r;
    }

    private (ErrorCode Code, Room? Room, uint ApplyId) CheckCore(uint nodeId, double now)
    {
        lock (_gate)
        {
            if (_byNode.TryGetValue(nodeId, out var seen))
            {
                seen.LastSeen = now;                                        // before Sweep: the poller is alive
                seen.NoShowHold = false;                                    // [2026-12-10 no-show seat] its cab polls again
                if (seen.NodeIds.Contains(nodeId)) seen.SeenByNode[nodeId] = now;
                var me = seen.Humans.FirstOrDefault(c => c.NodeId == nodeId);
                if (me != null) StatusContact(me, now, searching: false, amId: AmOf(seen, me), world: seen.WorldName, classId: ClassOf(seen));
            }
            Sweep(now);
            if (!_byNode.TryGetValue(nodeId, out var t))
            {
                // partner of a split-home class-team: the ticket lives on the leader's server and is ingested here
                var remote = FedEnabled
                    ? _remote.Values.FirstOrDefault(u => u.NodeIds.Contains(nodeId) && u.Reserved == null
                                                         && u.Remote is { } r && r.ExpiresAt > now)
                    : null;
                if (remote != null)
                    return (ErrorCode.Success, remote.Room, remote.ApplyId);
                // the unit was ended by its timeout / partner's cancel / staleness / a server restart: tell the
                // cabinet, not "no entry"
                return (_ended.Remove(nodeId) || (nodeId != 0 && nodeId < FirstNodeThisRun)
                    ? ErrorCode.MatchCanceled : ErrorCode.ErrMatchNoentry, null, 0);
            }
            t.LastSeen = now;
            if (t.Room != null && RoomIsTornDown(t.Room))
                t.Room = null;
            // [2026-12-06 netcode active] presence changed while searching (the cab's check failed): stop the search, no CPU fill or room.
            // The cabinet re-enters and is refused at entry with the same reason.
            if (t.Room == null && NetcodeGateOf(t) is var gate and not NetcodeRefusal.None)
            {
                NoteNetcodeGate(t, gate, "search stopped");
                Drop(t, now, reason: $"netcode check: {NetcodeGate.Code(gate)}");
                return (ErrorCode.MatchCanceled, null, 0);
            }
            if (t.Room == null) TryMatch(now);           // bands widen / fill timer runs with time
            if (t.Room != null && RoomIsTornDown(t.Room))
                t.Room = null;
            if (t.Room != null)
            {
                MarkFetched(t.Room.RoomId);
                NoteFetch(t.Room.RoomId, nodeId, now);
                EvFetch(t, nodeId, now);
                return (ErrorCode.Success, t.Room, FixedApplyFor(t, nodeId));
            }
            if (!_byNode.ContainsKey(nodeId))            // TryMatch dropped it (continue pair, no stand-in id): say so now
                return (_ended.Remove(nodeId) ? ErrorCode.MatchCanceled : ErrorCode.ErrMatchNoentry, null, 0);
            if (PartnerWaitLogAfter > 0 && !t.PartnerWaitLogged && t.Pair && t.World == OnlineTagWorld &&
                now - t.Created >= PartnerWaitLogAfter)
            {
                t.PartnerWaitLogged = true;
                DiagUnit("partner-wait", "none", "partner-not-matched", t, now, once: true);
                LogPartnerWait(t, now);
            }
            if (!HoldPairsWithoutCpu && t.ContinuePair && NoCpuPartner && ContinuePairMode == ContinuePairPolicy.Cancel &&
                ContinuePairSeconds > 0 && now - t.Created >= ContinuePairWait(t))
            {
                Drop(t, now, reason: $"continue pair: no 4-human room within {ContinuePairWait(t):0.#}s " +
                                     "(the cabinet would cancel itself at ~30s and the pair would wait on each other)");
                return (ErrorCode.MatchCanceled, null, 0);
            }
            if (!FixedRegroupHeld(t, now, out _) && NoCpuPartner && !PlaceCpuPartnerTeams && CpuPartnerCancelSeconds > 0 && !t.OneOnOne && !t.Pair && t.HasCpuPartner &&
                now - t.Created >= CpuPartnerCancelSeconds)
            {
                Drop(t, now, reason: $"CPU-partner entry: never placed while NoCpuPartner is on, cancelled after " +
                                     $"{CpuPartnerCancelSeconds:0}s so the cabinet can re-enter solo");
                return (ErrorCode.MatchCanceled, null, 0);
            }
            if (now - t.Created > t.Timeout && !InPracticeBattle(t))
            {
                // disconnect test 2026-11-13: tombstone the polling node too, so a retried poll (response lost)
                // gets MATCH_CANCELED again instead of ERR_MATCH_NOENTRY
                Drop(t, now, reason: "matching timeout");
                return (ErrorCode.MatchCanceled, null, 0);
            }
            return (ErrorCode.Success, null, 0);         // empty = keep polling
        }
    }

    public void Cancel(uint nodeId, double now = 0, uint applyId = 0, string? sourceIp = null)
    {
        if (ForeignSource(nodeId, sourceIp, "cancel", now)) return;
        lock (_gate)
        {
            // disconnect test 2026-11-13: a late / reordered CancelMatching of an OLDER attempt (the leader already
            // re-entered with a new apply_id) cancelled the current entry. The partner's cancel carries its own
            // counter, so only the leader's apply_id (or a reconstructed fixed seat's) is checked. This runs before
            // any side effect, so a stale cancel can't dissolve or end the newer attempt's room either.
            if (_byNode.TryGetValue(nodeId, out var t) && applyId != 0 &&
                (nodeId == t.LeaderNode || _fixedPollApplies.TryGetValue(t, out _)) && applyId != FixedApplyFor(t, nodeId))
            {
                DiagUnit("cancel", "CancelMatching", "ignored-old-apply", t, now, nodeId);
                return;
            }
            if (t == null || t.Room != null)
            {
                InvalidateFixedPair(nodeId);
                if (t != null)
                    DiagUnit("cancel", "CancelMatching", _fetchedRooms.Contains(t.Room!.RoomId)
                        ? "fetched-room-seat-end" : "dissolve-unfetched-room", t, now, nodeId);
                else
                    DiagWrite(new()
                    {
                        ["event"] = "cancel", ["request"] = "CancelMatching", ["evidence"] = "incoming-request",
                        ["decision"] = "no-active-unit", ["cab"] = "unknown", ["session"] = DiagEpoch(nodeId),
                        ["role"] = "unknown",
                    }, now);
                // A cancel before any cabinet has fetched the room: dissolve it and put the others
                // back in the search queue, so teammates never load a match with a cab that already left.
                // Once anyone has CheckMatching'd the room, keep the existing cancel-after-match path.
                if (t?.Room != null && !_fetchedRooms.Contains(t.Room.RoomId))
                {
                    DissolveUnfetchedRoom(t, nodeId, now, applyId);
                    return;
                }
                if (t?.Room is { } canceledRoom && _rooms.TryGetValue(canceledRoom.RoomId, out var canceledTrack))
                {
                    var excluded = canceledRoom.Clients.Select((rc, i) => (rc, i))
                        .Where(x => t.NodeIds.Contains(x.rc.Client.NodeId)).Select(x => x.i).ToArray();
                    FailedRoomRetry(canceledTrack, excluded, excluded.SelectMany(i => Enumerable.Range(0, canceledRoom.Clients.Count)
                        .Where(j => !excluded.Contains(j)).Select(j => (i, j))).ToArray(), now);
                }
                // ROOM-END: a CancelMatching from a node that is (or just was) in a fetched room
                if (t?.Room != null) RoomEnd(t.Room.RoomId, nodeId, now, $"cancel-after-match apply={applyId}");
                // [2026-11-22 batch] the room view marks that seat as dropped (normal ends re-enter or card out, never cancel)
                if (t?.Room != null) CurNoteNodeDrop(t.Room.RoomId, nodeId, now);
                else if (_lastSideByNode.TryGetValue(nodeId, out var last)) RoomEnd(last.Room, nodeId, now, $"cancel apply={applyId}");
                return;
            }
            if (!_fixedPollApplies.TryGetValue(t, out _) && ShouldSwallowTeamUpCancel(t, now))
            {
                DiagUnit("cancel", "CancelMatching", "ignored-cancel-grace", t, now, nodeId, once: true);
                if (t.CancelGraceUntil <= 0)
                    t.CancelGraceUntil = now + TeamUpCancelGraceSeconds;
                t.LastSeen = now;
                if (WantPairSearchLog(t))
                    Log?.Invoke(PairSearchLine("cancel-grace", t, now, "WAIT",
                        extra: $"by={nodeId} apply={applyId} waited={now - t.Created:0.#}s " +
                               $"grace={t.CancelGraceUntil - now:0.#}s"));
                return;
            }
            if (WantPairSearchLog(t))
                Log?.Invoke(PairSearchLine("cancel", t, now, "CANCEL",
                    extra: $"by={nodeId} apply={applyId} waited={now - t.Created:0.#}s"));
            InvalidateFixedPair(nodeId);
            QuarantineDuo(t, now, $"cancelled by node {nodeId}");
            DiagUnit("cancel", "CancelMatching", "drop-search", t, now, nodeId);
            Drop(t, now, except: nodeId, reason: $"cancelled by node {nodeId}");
        }
    }

    /// <summary>
    /// True when <see cref="BindNodesToSource"/> is on and this node's entry was recorded from a different source IP.
    /// Nodes with no recorded source (e.g. a team partner that has not sent its own entry yet) are not refused.
    /// </summary>
    private bool ForeignSource(uint nodeId, string? sourceIp, string what, double now)
    {
        if (!BindNodesToSource || string.IsNullOrEmpty(sourceIp) || nodeId == 0) return false;
        var src = NetDiag.Norm(sourceIp);
        lock (_gate)
        {
            if (!_byNode.TryGetValue(nodeId, out var t)) return false;
            if (!t.SourceByNode.TryGetValue(nodeId, out var owner) || string.IsNullOrEmpty(owner) || owner == src) return false;
            DiagUnit("source-guard", what == "check" ? "CheckMatching" : "CancelMatching",
                "refused-source-mismatch", t, now, nodeId, once: true);
            if (_sourceWarned.Count > 4096) _sourceWarned.Clear();
            if (_sourceWarned.Add((nodeId, src)))
            {
                (Warn ?? Log)?.Invoke($"SRC-WARN {what} for node={nodeId} from a different source than its entry: refused");
            }
            return true;
        }
    }

    /// <summary>One NET line per entry; a warning once per (source, global) pair when STUN and HTTP disagree.</summary>
    private void NetEntry(Client c, string? sourceIp, string what)
    {
        Log?.Invoke($"NET {what} {NetDiag.Describe(c, sourceIp, Realms)}");
        var (cls, mismatch) = NetDiag.Classify(c, sourceIp);
        var key = (NetDiag.Norm(sourceIp), NetDiag.Norm(c.GlobalIpaddress));
        var warn = Warn ?? Log;
        if (mismatch && _warned.Add(key))
            warn?.Invoke($"NET-WARN node={c.NodeId} STUN global {key.Item2} != request source {key.Item1}: STUN and this " +
                         "server were reached by different paths (wrong adapter bound, VPN vs internet, or a proxy) - " +
                         "peers may not reach this cabinet");
        else if (cls == "stun-missing" && _warned.Add(("", key.Item1)))
            warn?.Invoke($"NET-WARN node={c.NodeId} has no STUN global address (STUN unreachable from its bound IP?)");
    }

    // ---- internals (lock held) ----

    /// <param name="ignoreSoft">
    /// True: skip the SoftWait veteran / win-rate gate (used when filling a complete 4-human room).
    /// SoftWait still keeps different flags apart for short-handed rooms, and same-flag full rooms are
    /// tried first in <see cref="TryMatch"/>.
    /// </param>
    // ---- [exvs2-lobbies 2026-11-20] connection filter (ONLINE_MATCHMAKING.md "Connection filter") ----

    /// <summary>Honor players' connection filters (ConnectionFilter.Enabled). Off = filters ignored.</summary>
    public bool ConnFilterEnabled { get; set; }

    /// <summary>Drop the filter for a pair once the longer waiter has searched this long (0 = never).</summary>
    public double ConnFilterWidenAfter { get; set; }

    /// <summary>[2026-11-20 quality] Widening steps in seconds of a unit's own search (ConnectionFilter.WidenSteps).</summary>
    public double[] ConnFilterWidenSteps { get; set; } = Array.Empty<double>();

    /// <summary>[2026-11-20 quality] Advanced: estimated pair RTT cap in ms (0 = off). Dropped at the last widening step.</summary>
    public double ConnFilterMaxPairRttMs { get; set; }

    /// <summary>Effective connection + filter per wire pilot id (presence + server probes). Called under the queue lock.</summary>
    public Func<uint, PlayerConn>? ConnectionOf { get; set; }

    /// <summary>Pairs kept apart by the connection filter (diagnostics / tests).</summary>
    public int ConnFilterBlocks { get; private set; }

    private readonly HashSet<(uint, uint)> _connLogged = new();

    /// <summary>A unit's connection: its worst human and its strictest human's filter (CPU stand-ins don't count).
    /// [2026-11-20 quality] Filters are loosened by the unit's widening level (members widen together).</summary>
    /// <param name="fullyWidened">Every widening step already passed: only the preferences that never widen are left
    /// (Wired only with no Wi-Fi ever, and a never-widen player's minimum bars and same region).</param>
    private PlayerConn UnitConn(Unit u, double now, IReadOnlyList<double>? stepsOverride = null, bool fullyWidened = false)
    {
        var widen = stepsOverride ?? ConnFilterWidenSteps;
        if (ConnectionOf is null && u.Remote is null) return PlayerConn.Default;
        var members = new List<PlayerConn>();
        var i = -1;
        foreach (var (c, p) in u.Clients.Zip(u.Players))
        {
            i++;
            if (!Unit.IsHuman(c)) continue;
            PlayerConn pc;
            if (u.Remote != null) { members.Add(i < u.Remote.Conns.Length ? u.Remote.Conns[i] : PlayerConn.Default); continue; }
            try { pc = p.BanapassportAmId == 0 ? PlayerConn.Default : ConnectionOf(p.BanapassportAmId); }
            catch (Exception) { pc = PlayerConn.Default; }
            members.Add(pc);
        }
        var steps = widen?.Count(s => s > 0) ?? 0;
        var level = fullyWidened ? FullyWidenedLevel : ConnectionFilter.WidenLevel(now - u.Created, widen);
        return ConnectionFilter.Combine(members, level, steps);
    }

    /// <summary>
    /// [2026-11-20 quality] A searching pilot's wait and widening level for the presence reply (null = not searching or
    /// already in a room).
    /// </summary>
    public (double Waited, int Level, int Steps)? SearchState(uint pilotId, double now)
    {
        if (pilotId == 0) return null;
        lock (_gate)
        {
            var u = _queue.FirstOrDefault(x => x.Room == null && x.AmIds.Contains(pilotId));
            if (u is null) return null;
            var waited = Math.Max(0, now - u.Created);
            return (Math.Round(waited, 1), ConnectionFilter.WidenLevel(waited, ConnFilterWidenSteps),
                ConnFilterWidenSteps?.Count(s => s > 0) ?? 0);
        }
    }

    /// <summary>[2026-12-06 netcode active] What a player with fresh presence reported about their cab (exe check, netcode on, exe hash).
    /// Null = no fresh presence. Set by Program.cs.</summary>
    public Func<uint, NetcodeStatus?>? NetcodeStatusOf { get; set; }

    /// <summary>[2026-12-06 netcode active] CardServerConfig.NetcodeCheck.RequireNetcodeActive: a card must report both checks true.
    /// Off (default): only a reported false is refused.</summary>
    public bool RequireNetcodeActive { get; set; }

    /// <summary>[2026-12-10 file checks] CardServerConfig.NetcodeCheck.RequireFileChecks: a card must also report <c>hookOk</c> and
    /// <c>readerOk</c> true. A reported false is refused whatever this says.</summary>
    public bool RequireFileChecks { get; set; }

    /// <summary>[2026-12-06 netcode active] Cards refused (at entry) or dropped (while searching) because of their cab's exe or netcode.</summary>
    public int NetcodeGateRefusals { get; private set; }

    private readonly HashSet<(uint, string)> _netGateLogged = new();

    /// <summary>[2026-12-06 netcode active] Why a unit can't search, or None. Without <see cref="NetcodeStatusOf"/> nothing is checked.
    /// A refused card refuses its whole team (a team is never split or filled with CPUs to get around it).</summary>
    private NetcodeRefusal NetcodeGateOf(Unit u)
    {
        // a federated unit's home server checks its own cards' files; here only what its ticket carries (Client version) is judged
        if (u.Remote != null) return RemoteGateOf(u);
        if (NetcodeStatusOf is null) return NetcodeRefusal.None;
        var all = new List<NetcodeRefusal>();
        foreach (var am in u.AmIds)
        {
            NetcodeStatus? st;
            try { st = NetcodeStatusOf(am); } catch (Exception) { st = null; }
            all.Add(NetcodeGate.Verdict(st, RequireNetcodeActive, RequireFileChecks, MinClientVersion));
        }
        return NetcodeGate.Worst(all);
    }

    /// <summary>[2026-12-13] NetcodeCheck.MinClientVersion: "" (default) = off.</summary>
    public string MinClientVersion { get; set; } = "";

    /// <summary>[2026-12-13] NetcodeCheck.RequireRemoteNetcode: a peer's ticket without a netcode fingerprint (and a Client version while
    /// <see cref="MinClientVersion"/> is set) is kept out of rooms here. Off by default so older peers keep working.</summary>
    public bool RequireRemoteNetcode { get; set; }

    private static string? RemoteAt(string[]? a, int i) => a is not null && i < a.Length && a[i].Length > 0 ? a[i] : null;

    /// <summary>[2026-12-13] A peer's unit: refused when one of its Clients is below the minimum version its ticket reports, or (opt-in)
    /// when its ticket reports nothing to judge. A ticket from an older peer carries neither and is let through by default.</summary>
    private NetcodeRefusal RemoteGateOf(Unit u)
    {
        var minOn = !string.IsNullOrWhiteSpace(MinClientVersion);
        if (u.Remote is not { } t || (!minOn && !RequireRemoteNetcode)) return NetcodeRefusal.None;
        var all = new List<NetcodeRefusal>();
        var idx = 0;
        foreach (var c in u.Clients)
        {
            var i = idx++;
            if (!Unit.IsHuman(c)) continue;
            var cv = RemoteAt(t.ClientVersions, i);
            if (ClientVersionGate.IsBelow(cv, MinClientVersion)) { all.Add(NetcodeRefusal.ClientOutdated); continue; }
            if (!RequireRemoteNetcode) continue;
            var noNet = NetcodeFingerprint.Clean(RemoteAt(t.NetcodeProfiles, i)) is null;
            var noVer = minOn && ClientVersionGate.Parse(cv, out var foreign) is null && !foreign;
            if (noNet || noVer) all.Add(NetcodeRefusal.NotReported);
        }
        return NetcodeGate.Worst(all);
    }

    /// <summary>[2026-12-06 netcode active] Counts and logs a refusal once per cabinet and reason: the cab (node) only, never an address or an id of a player.</summary>
    private void NoteNetcodeGate(Unit u, NetcodeRefusal why, string what)
    {
        NetcodeGateRefusals++;
        var code = NetcodeGate.Code(why);
        if (_netGateLogged.Count > 4096) _netGateLogged.Clear();
        if (_netGateLogged.Add((u.LeaderNode, code)))
            Log?.Invoke($"netcode-check: node={u.LeaderNode} {what}: {code}");
    }

    /// <summary>[2026-12-06] Netcode settings fingerprint of a player with fresh presence (null = none). Set by Program.cs.</summary>
    public Func<uint, string?>? NetcodeProfileOf { get; set; }

    /// <summary>[2026-12-06] Candidate pairings kept apart because their netcode settings fingerprints differ.</summary>
    public int NetcodeBlocks { get; private set; }

    private readonly HashSet<(uint, uint)> _netcodeLogged = new();

    /// <summary>[2026-12-06] Distinct fingerprints of a unit's human players (both members of a paired team count).</summary>
    private IReadOnlyCollection<string> UnitNetcode(Unit u)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (u.Remote is { } rt)
        {
            // [2026-12-13] a peer's players: the fingerprint their home sent with the ticket; a peer that sends none is unknown (never blocks)
            var idx = 0;
            foreach (var (c, p) in u.Clients.Zip(u.Players))
            {
                var i = idx++;
                if (!Unit.IsHuman(c)) continue;
                var raw = NetcodeFingerprint.Clean(RemoteAt(rt.NetcodeProfiles, i));
                if (raw is null && NetcodeProfileOf is { } look && p.BanapassportAmId != 0)
                    try { raw = NetcodeFingerprint.Clean(look(p.BanapassportAmId)); } catch (Exception) { raw = null; }
                if (NetcodeFingerprint.IgnoringExactMath(raw) is { } v) set.Add(v);
            }
            return set;
        }
        if (NetcodeProfileOf is null) return Array.Empty<string>();
        foreach (var am in u.AmIds)
        {
            string? v;
            try { v = NetcodeFingerprint.IgnoringExactMath(NetcodeFingerprint.Clean(NetcodeProfileOf(am))); } catch (Exception) { v = null; }   // [2026-12-07] ExactMath ignored
            if (v is not null) set.Add(v);
        }
        return set;
    }

    /// <summary>
    /// [2026-12-06] Never put two players whose cabs run different netcode settings in one match: they would stall or drift.
    /// A player without a fingerprint (older Clients) is compatible with everyone, so nobody is locked out.
    /// </summary>
    private bool NetcodeAllowed(Unit a, Unit b)
    {
        var pa = UnitNetcode(a);
        if (pa.Count == 0) return true;
        var pb = UnitNetcode(b);
        if (NetcodeFingerprint.Allowed(pa, pb)) return true;
        NetcodeBlocks++;
        var key = (Math.Min(a.LeaderNode, b.LeaderNode), Math.Max(a.LeaderNode, b.LeaderNode));
        if (_netcodeLogged.Count > 4096) _netcodeLogged.Clear();
        if (_netcodeLogged.Add(key))
            Log?.Invoke($"netcode-profile: node={a.LeaderNode} ({string.Join("/", pa)}) and node={b.LeaderNode} ({string.Join("/", pb)}) kept apart: different delay settings");
        return false;
    }

    private bool ConnAllowed(Unit a, Unit b, double now)
    {
        if (!ConnFilterEnabled || ConnectionOf is null) return true;
        // Online tag (world 5) partners chose each other (pair key or partner code): never keep them apart. The pair
        // then searches as one team, which the filter judges by its worst member and strictest filter.
        if (a.Pair && b.Pair && a.World == OnlineTagWorld && b.World == OnlineTagWorld) return true;
        // Wired only (including no Wi-Fi ever and never-widen), minimum bars, region, pair RTT, and a team's
        // weakest link / strictest filter are all decided below. Player-created rooms skip them all. The human-first
        // relaxed pass, the wait fallback and the legacy WidenAfterSeconds skip everything except the preferences a
        // player asked never to loosen (see ExplicitPrefsAllowed).
        if (PlayerCreatedRoom(a, b)) return true;
        if (IgnoreQualityLimits(a, b, now)) return ExplicitPrefsAllowed(a, b, now, cross: false);
        var waited = now - Math.Min(a.Created, b.Created);
        if (ConnFilterWidenAfter > 0 && waited >= ConnFilterWidenAfter) return ExplicitPrefsAllowed(a, b, now, cross: false);
        var ca = UnitConn(a, now);
        var cb = UnitConn(b, now);
        var steps = ConnFilterWidenSteps?.Count(s => s > 0) ?? 0;
        var rttCapOn = ConnFilterMaxPairRttMs > 0 &&
                       (steps == 0 || ConnectionFilter.WidenLevel(waited, ConnFilterWidenSteps) < steps);
        // Pair RTT estimate = A's RTT to this matchmaker + B's RTT to it: an upper bound of the direct A↔B path (triangle
        // inequality), so it only keeps apart pairs that are surely far; unknown RTT never blocks.
        var rttOk = !rttCapOn || ca.RttMs is null || cb.RttMs is null || ca.RttMs + cb.RttMs <= ConnFilterMaxPairRttMs;
        var regionOk = ConnectionFilter.RegionAllowed(ca, cb);   // [2026-11-20 player region]
        if (ConnectionFilter.PairAllowed(ca, cb) && ConnectionFilter.BarsAllowed(ca, cb) && rttOk && regionOk) return true;
        ConnFilterBlocks++;
        var key = (Math.Min(a.LeaderNode, b.LeaderNode), Math.Max(a.LeaderNode, b.LeaderNode));
        if (_connLogged.Count > 4096) _connLogged.Clear();
        if (_connLogged.Add(key))
            Log?.Invoke($"conn-filter: node={a.LeaderNode} ({ConnectionFilter.Name(ca.Kind)} {ca.Bars}b, {ConnectionFilter.Name(ca.Pref)} min{ca.MinBars}b) and node={b.LeaderNode} " +
                        $"({ConnectionFilter.Name(cb.Kind)} {cb.Bars}b, {ConnectionFilter.Name(cb.Pref)} min{cb.MinBars}b) kept apart" + (rttOk ? "" : " (pair RTT)") + (regionOk ? "" : $" (region {ca.Region ?? "-"}/{cb.Region ?? "-"})") +
                        (ConnFilterWidenAfter > 0 ? $" (widens after {ConnFilterWidenAfter:0}s)" : ""));
        return false;
    }

    private bool Compatible(Unit a, Unit b, double now, bool ignoreSoft = false)
    {
        if (a.World == OnlineTagWorld && b.World == OnlineTagWorld)
        {
            var aHas = a.TagCodes.Length > 0;
            var bHas = b.TagCodes.Length > 0;
            if (aHas || bHas)
            {
                // A registered code is the pair key: partners with the same code pair even if attr2
                // differs; an unrelated searcher (different or missing code) never joins, even if attr2 matches.
                if (!TagCodeOverlap(a, b)) return false;
                if (a.BaseKey != b.BaseKey) return false;
            }
            else
            {
                // Legacy / same-server path (neither side registered a code): attr2 must agree.
                if (a.Key != b.Key) return false;
            }
        }
        else if (a.Key != b.Key && !ClassMergeAllowed(a, b, now)) return false;
        if (a.Pair != b.Pair) return false;
        if (a.OneOnOne != b.OneOnOne) return false;
        if (a.Pair && a.World == OnlineTagWorld && a.Attr2 == 0 && a.TagCodes.Length == 0) return false;   // no pair key: never pair at random
        if (a.NodeIds.Overlaps(b.NodeIds)) return false;                 // same cabinet(s)
        if (a.Pair && a.Humans.Any(c => b.Humans.Any(c2 => NetDiag.SameCabinet(c, c2)))) return false;   // never with itself
        if (a.AmIds.Overlaps(b.AmIds)) return false;                     // same card twice
        if (a.BlAm.Overlaps(b.AmIds) || b.BlAm.Overlaps(a.AmIds)) return false;
        if (a.BlLoc.Overlaps(b.Locs) || b.BlLoc.Overlaps(a.Locs)) return false;
        if (!FailedPairAllowed(a, b, now)) return false;
        if (!PairSeparationAllowed(a, b, now)) return false;            // [2026-12-19] measured battle ping over the separation threshold
        if (NetcodeGateOf(a) != NetcodeRefusal.None || NetcodeGateOf(b) != NetcodeRefusal.None) return false;   // [2026-12-06 netcode active] exe / netcode check
        if (!NetcodeAllowed(a, b)) return false;                         // [2026-12-06] different delay settings
        if (a.Realms.Count > 0 && b.Realms.Count > 0 && !a.Realms.Overlaps(b.Realms) && !IgnoreQualityLimits(a, b, now)) return false;   // different network realm
        if (!HookLockAllowed(a, b)) return false;                        // [2026-12-05] different hook builds never share a room (off by default)
        if ((_humanFirstPass || !IgnoreQualityLimits(a, b, now)) && !RelayCapAllowed(a, b, now)) return false;   // [2026-12-10] NAT class that would need a relay
        if (IsCrossPair(a, b) ? !CrossConnAllowed(a, b, now) : !ConnAllowed(a, b, now)) return false;   // connection filter (both sides must allow)
        var waited = now - Math.Min(a.Created, b.Created);              // the longer waiter widens the search
        // SoftWait (default 15s): different mix veteran flags / free-battle win-rate buckets stay apart at first
        // so a same-flag 4-human room can still form if more players arrive. A complete 4-human room may ignore
        // this (2026-11-15 03:13: Teamplay duo + 2 solos, same mix-match key, waited 14s after the 4th joined
        // because SoftWait treated different veteran flags as incompatible; the room was already complete).
        if (!_humanFirstRelax && !ignoreSoft && a.Soft != null && b.Soft != null && a.Soft != b.Soft && waited < SoftWait) return false;
        if (a.Ranked && !_humanFirstRelax)
        {
            var maxDiff = 0;
            foreach (var (w, d) in RankedBands) if (waited >= w) maxDiff = d;
            if (Math.Abs(a.Level - b.Level) > maxDiff) return false;
        }
        return true;
    }

    private static IEnumerable<(List<Unit> S0, List<Unit> S1)> SideSplits(List<Unit> units)
    {
        var n = units.Count;
        for (var mask = 0; mask < 1 << (n - 1); mask++)
        {
            var s0 = new List<Unit> { units[0] };
            var s1 = new List<Unit>();
            for (var i = 1; i < n; i++) (((mask >> (i - 1)) & 1) == 0 ? s0 : s1).Add(units[i]);
            if (s1.Count == 0) continue;
            if (s0.Sum(u => u.Slots) > TeamSlots || s1.Sum(u => u.Slots) > TeamSlots) continue;
            yield return (s0, s1);
        }
    }

    private static IEnumerable<List<Unit>> Combinations(List<Unit> pool, int r, int start = 0)
    {
        if (r == 0) { yield return new List<Unit>(); yield break; }
        for (var i = start; i <= pool.Count - r; i++)
            foreach (var rest in Combinations(pool, r - 1, i + 1))
            {
                rest.Insert(0, pool[i]);
                yield return rest;
            }
    }

    /// <param name="ping">[2026-11-23 ping tiebreak] The room's ping bucket (<see cref="PingTerm"/>; 0 = off / neutral),
    /// ranked after all-human / same-flag (ranked: after level fairness) and before FIFO order.</param>
    private (double, double, double) Score((List<Unit> S0, List<Unit> S1) sides, Dictionary<Unit, int> idx, double ping = 0)
    {
        var units = sides.S0.Concat(sides.S1).ToList();
        double order = units.Sum(u => idx[u]);
        if (units[0].Ranked)
        {
            // most even split by level, then smallest level spread, then lower ping bucket, then FIFO
            double Avg(List<Unit> s) => s.Sum(u => (double)u.Level * u.Slots) / Math.Max(1, s.Sum(u => u.Slots));
            var spread = units.Max(u => u.Level) - units.Min(u => u.Level);
            var classSpread = units.Max(u => u.Attr2) - units.Min(u => u.Attr2);   // [class merge] same class first
            return (units.Count(u => u.HasCpuPartner) * 1e6 + classSpread * 1e5 + spread * 1000 + Math.Abs(Avg(sides.S0) - Avg(sides.S1)), ping, order);
        }
        var softs = units.Where(u => u.Soft != null).Select(u => u.Soft).Distinct().Count();
        var cpuTeams = units.Count(u => u.HasCpuPartner);                      // PlaceCpuPartnerTeams: all-human first
        // order is a whole number, so + rng/2 keeps FIFO between rooms and only shuffles one room's splits (random split)
        return (cpuTeams * 10000 + Math.Max(0, softs - 1) * 100, ping, order + _rng.NextDouble() * 0.5);
    }

    private (List<Unit>, List<Unit>)? BestRoom(Unit anchor, List<Unit> pool, Dictionary<Unit, int> idx, double now, bool shortHanded, bool ignoreSoft = false)
    {
        (double, (double, double, double))? bestScore = null;
        (List<Unit>, List<Unit>)? best = null;
        (double, (double, double, double))? fifoScore = null;   // [ping tiebreak] the pick without it (diagnostics)
        (List<Unit>, List<Unit>)? fifo = null;
        var rttCache = new Dictionary<Unit, double?>();
        for (var r = 1; r <= Math.Min(3, pool.Count); r++)
        {
            foreach (var combo in Combinations(pool, r))
            {
                var units = new List<Unit> { anchor };
                units.AddRange(combo);
                var slots = units.Sum(u => u.Slots);
                if (shortHanded)
                {
                    if (slots >= 2 * TeamSlots || units.Sum(u => u.Humans.Count()) < 2) continue;
                }
                else if (slots != 2 * TeamSlots) continue;
                // NoCpuPartner: every seat must be a human (a full room's two sides are 2 slots each, so every solo
                // gets a human partner); a team entry that brings its own CPU partner is placed only in a full room
                // when PlaceCpuPartnerTeams is on (no solo ever gets a CPU partner from the server)
                if (NoCpuPartner && units.Any(u => u.HasCpuPartner) &&
                    !(PlaceCpuPartnerTeams && !shortHanded && units.Where(u => u.HasCpuPartner).All(u => u.IsTeam && u.Slots == TeamSlots)))
                    continue;

                var ok = true;
                for (var i = 0; i < units.Count && ok; i++)
                    for (var j = i + 1; j < units.Count && ok; j++)
                        ok = Compatible(units[i], units[j], now, ignoreSoft);
                if (!ok) continue;
                if (CooldownBlocks(units, now, out var why, out var cdLeft))
                {
                    _cooldownDefers.Add((units, why, now + cdLeft));
                    continue;
                }
                if (!PingHardCapAllows(units, now)) continue;   // [2026-12-13 ping limit] a room the game would refuse to start
                if (!MaxP2pAllows(units, now)) continue;        // [2026-12-18 max P2P ping] a player's own limit
                if (!PingAwareAllows(units, now, rttCache)) continue;

                var ping = PingTerm(units, now, rttCache);
                foreach (var sides in SideSplits(units))
                {
                    var sc = Score(sides, idx, ping);
                    var s = ((double)(shortHanded ? -slots : 0), sc);
                    if (bestScore == null || s.CompareTo(bestScore.Value) < 0)
                    {
                        bestScore = s;
                        best = sides;
                    }
                    var f = ((double)(shortHanded ? -slots : 0), (sc.Item1, 0.0, sc.Item3));
                    if (fifoScore == null || f.CompareTo(fifoScore.Value) < 0)
                    {
                        fifoScore = f;
                        fifo = sides;
                    }
                }
            }
        }
        if (best is { } b && fifo is { } fb &&
            !b.Item1.Concat(b.Item2).ToHashSet().SetEquals(fb.Item1.Concat(fb.Item2)))
        {
            PingTiebreakPicks++;
            string D(IEnumerable<Unit> us) => string.Join(",", us.SelectMany(u => u.NodeIds));
            List<Unit> All((List<Unit>, List<Unit>) x) => x.Item1.Concat(x.Item2).ToList();
            Log?.Invoke($"ping-tiebreak: room [{D(All(b))}] (bucket {bestScore!.Value.Item2.Item2:0}) over FIFO [{D(All(fb))}] " +
                        $"(bucket {PingTerm(All(fb), now, rttCache):0}, {PingTiebreakBucketMs:0} ms buckets)");
        }
        return best;
    }

    private void TryMatch(double now)
    {
        TryFixedRegroup(now);
        RunHumanFirst(now);
        bool made;
        do
        {
            made = false;
            if (NoCpuPartner && CrossWorldTeamRooms && TryCrossWorldRoom(now))
            {
                made = true;
                continue;
            }
            // [room federation] a search in another server's room waits for that home (never a local room here)
            var orderedQueue = _queue.Any(u => u.RetrySince != null) ? _queue.OrderBy(QueueSince).ToList() : _queue;
            foreach (var bucket in orderedQueue.Where(u => HumanFirstEligible(u, now) && !PastFailureHeld(u, now) && u.Reserved == null && !Lagging(u, now) && !HeldForTeammate(u, now) &&
                                                     !(u.CustomRoomId > 0 && FedEnabled && IsForwarded(u, now)))
                         .GroupBy(BucketKey).Select(g => g.ToList()))
            {
                var idx = bucket.Select((u, i) => (u, i)).ToDictionary(x => x.u, x => x.i);
                if (bucket[0].OneOnOne)
                {
                    // 1on1 worlds: first come, first matched; exactly 2 cabinets, one per side; no fill timer / CPU seats
                    for (var i = 0; i < bucket.Count && !made; i++)
                    {
                        var b = PingPick(bucket[i], bucket.Skip(i + 1), now, u => Compatible(bucket[i], u, now) &&
                                                                       !CooldownDefer(new List<Unit> { bucket[i], u }, now));
                        if (b == null) continue;
                        MakeOneOnOneRoom(bucket[i], b, now);
                        made = true;
                    }
                    if (made) break;
                    continue;
                }
                if (bucket[0].Pair)
                {
                    // pair worlds: first come, first paired; exactly 2 cabinets; never short rooms / CPU fill
                    for (var i = 0; i < bucket.Count && !made; i++)
                    {
                        var b = PingPick(bucket[i], bucket.Skip(i + 1), now, u => Compatible(bucket[i], u, now));
                        if (b == null) continue;
                        MakePairRoom(bucket[i], b, now);
                        made = true;
                    }
                    if (made) break;
                    continue;
                }
                // [class merge] a merged class bucket first tries same-class full rooms (passes 1 and 2) so a merge never
                // takes players a same-class room could use; then the same passes again with merging allowed.
                var strictFirst = ClassMergeWhenThin && bucket[0].Ranked && bucket.Select(u => u.Attr2).Distinct().Count() > 1;
                foreach (var strict in strictFirst ? new[] { true, false } : new[] { false })
                {
                _classStrict = strict;
                // Pass 1: a complete 4-human room of the same soft flag (veteran / win-rate bucket).
                for (var i = 0; i < bucket.Count && !made; i++)
                {
                    var a = bucket[i];
                    var pool = bucket.Skip(i + 1).Where(u => Compatible(a, u, now)).Take(PoolMax).ToList();
                    var sides = BestRoom(a, pool, idx, now, false);
                    if (sides != null && TryMakeRoom(sides.Value, now))
                        made = true;
                }
                // Pass 2: if no same-flag 4 exists, start a mixed 4-human room immediately (do not wait SoftWait).
                // Same-flag rooms are still preferred: a leftover different-flag searcher must not steal a
                // same-flag 4 that is already waiting later in the queue.
                if (!made)
                {
                    for (var i = 0; i < bucket.Count && !made; i++)
                    {
                        var a = bucket[i];
                        var pool = bucket.Skip(i + 1).Where(u => Compatible(a, u, now, ignoreSoft: true)).Take(PoolMax).ToList();
                        var sides = BestRoom(a, pool, idx, now, false, ignoreSoft: true);
                        if (sides != null && TryMakeRoom(sides.Value, now))
                            made = true;
                    }
                }
                if (made) break;
                }
                _classStrict = false;
                // [room federation] peers' players are searching in this room of ours: no short-handed / CPU room here,
                // the cross pass below makes the full room with them.
                if (!made && bucket[0].CustomRoomId > 0 && FedEnabled && IsOwnFedRoom(bucket[0].CustomRoomId) &&
                    _remote.Values.Any(r => r.Key == bucket[0].Key && r.Remote!.ExpiresAt > now))
                    continue;
                // [in-store federation] the same shop's cabinets on peers make 4 humans with ours: no short-handed / CPU
                // room here, the cross pass makes the full room (fewer than 4 in the whole shop: local rules as before)
                if (!made && InStoreCrossHold(bucket, now)) continue;
                // The wait fallback only completes a full room. Short rooms and CPU fill stay on the first pass.
                if (_qualityFallbackPass || _humanFirstPass) continue;
                for (var i = 0; i < bucket.Count && !made; i++)
                {
                    var a = bucket[i];
                    var pool = bucket.Skip(i + 1).Where(u => Compatible(a, u, now)).Take(PoolMax).ToList();
                    // [2026-11-23 release] never consume a custom-room member, and prefer a cross-server human
                    // team (TryCrossMatch runs at the end of this pass) over CPU if one is already available.
                    if (HumanRoomPendingElsewhere(a, now)) continue;
                    if (HoldPairsWithoutCpu && IsLoneDuo(a) && PairHoldMaxSeconds > 0 && !PairPracticeSearch
                        && now - a.Created >= PairHoldMaxSeconds
                        && a.CustomRoomId <= 0 && !CrossHumanTeamAvailable(a, now))
                    {
                        Log?.Invoke(PairSearchLine("vs-cpu", a, now, "ROOM",
                            extra: $"no 4-human room within {PairHoldMaxSeconds:0.#}s; team vs 2 CPU stand-ins before the " +
                                   "in-game pair timer (a longer hold ends in partner-lost and a black screen)"));
                        if (!MakeHumansVsCpuRoom(new List<Unit> { a }, now))
                            Drop(a, now, reason: "held pair: no free 2nd node id for a CPU stand-in, MATCH_CANCELED " +
                                                 "instead of letting the pair time out into a black screen");
                        made = true;
                        continue;
                    }
                    if (HoldPairsWithoutCpu && IsLoneDuo(a))
                    {
                        if (!a.PairHoldLogged && now - a.Created >= Math.Min(Math.Max(1, ContinuePairSeconds), PairTimerHintSeconds))
                        {
                            a.PairHoldLogged = true;
                            DiagUnit("policy-guard", "none", "human-only-hold-overrides-cpu-fallback", a, now, once: true);
                            Log?.Invoke(PairSearchLine(PairPracticeSearch ? "practice-search" : "hold", a, now, "WAIT",
                                extra: PairPracticeSearch
                                    ? "PairPracticeSearch: no CPU fill; pair stays queued in waiting practice until a human team arrives or the cabinet stops / times out (the in-game pair timer can still partner-lost at ~28s without a hook)"
                                    : "no CPU room; keeping the pair queued until 4 humans arrive or the cabinet " +
                                      "stops / times out (polls past ~30s = waiting practice; stop or CancelMatching " +
                                      "= partner-lost)"));
                        }
                        // fall through to the NoCpuPartner hold (or keep waiting)
                    }
                    else if (NoCpuPartner && a.ContinuePair && ContinuePairMode == ContinuePairPolicy.VsCpu &&
                        now - a.Created >= ContinuePairWait(a))
                    {
                        DiagUnit("policy-guard", "none", "continue-pair-cpu-fallback", a, now, once: true);
                        // The bare lone-team room (both humans group 0, no other clients) is NOT played by the game:
                        // 2026-11-15 02:00 PT test, the pair got rooms 1-3 and re-entered ~26 s after each. Two CPU
                        // stand-in opponents in group 1 (the humans' own 2nd node ids) were played (01:23 PT room 1,
                        // result saved 01:26). No human gets a CPU partner.
                        Log?.Invoke($"continue pair: nodes=[{string.Join(",", a.NodeIds)}] " +
                                    $"({(a.AfterCpuRoom ? "back from a CPU room" : a.RecentTeammates ? "recent teammates" : "duo")}) " +
                                    $"alone after {now - a.Created:0.#}s, " +
                                    "team vs 2 CPU stand-ins (no human gets a CPU partner)");
                        if (!MakeHumansVsCpuRoom(new List<Unit> { a }, now))
                            Drop(a, now, reason: "continue pair: no free 2nd node id for a CPU stand-in, MATCH_CANCELED " +
                                                 "instead of a room the game would not play");
                        made = true;
                        continue;
                    }
                    if (NoCpuPartner && SoloPairVsCpuSeconds > 0 && !ShuffleHold(a) && TrySoloPairVsCpu(a, bucket, now))
                    {
                        made = true;
                        continue;
                    }
                    if (HoldShortRooms(a))
                    {
                        // never a short-handed room: a solo would get a CPU partner and hang on results
                        // (hang-0034 / 0057 / 0114). Keep waiting so later solos can merge into a 2v2.
                        if (!a.NoCpuHoldLogged && ReadyForPartial(a, pool, now))
                        {
                            a.NoCpuHoldLogged = true;
                            // everyone in this bucket who could join a full room, including earlier
                            // searchers and different soft flags (Skip(i+1) is only for room construction)
                            var humans = a.Humans.Count() +
                                         bucket.Where(u => !ReferenceEquals(u, a) &&
                                                           Compatible(a, u, now, ignoreSoft: true))
                                               .Sum(u => u.Humans.Count());
                            var tag = NoCpuPartner ? "NOCPU hold" : "SHUFFLE hold";
                            Log?.Invoke($"{tag} {a.WorldName} nodes=[{string.Join(",", a.NodeIds)}] slots={a.Slots} " +
                                        $"compatible-humans={humans}/4: no short-handed room (a solo would get a CPU partner); " +
                                        $"waiting for 4 humans or the cabinet's own timeout ({a.Timeout:0}s)");
                        }
                        continue;
                    }
                    if (ReadyForPartial(a, pool, now))
                    {
                        var sides = BestRoom(a, pool, idx, now, true);
                        // results-hang fix #1: two humans -> teammates vs two CPU stand-ins (3-human short rooms unchanged)
                        if (HumansVsCpu && !(HoldPairsWithoutCpu && IsLoneDuo(a)) &&
                            (sides == null || Humans(sides.Value) <= 2))
                        {
                            var together = HumansTogether(a, pool);
                            if (together != null && MakeHumansVsCpuRoom(together, now))
                            {
                                made = true;
                                continue;
                            }
                        }
                        if (sides != null && TryMakeRoom(sides.Value, now))
                        {
                            made = true;
                            continue;
                        }
                    }
                    if (LoneTeamVsCpu && !(HoldPairsWithoutCpu && IsLoneDuo(a)) && a.IsTeam && a.Slots == TeamSlots
                        && a.Clients.All(Unit.IsHuman) && ReadyForPartial(a, pool, now))
                    {
                        MakeLoneTeamRoom(a, now);
                        made = true;
                    }
                }
                if (made) break;
            }
        } while (made);
        if (FedEnabled) TryCrossMatch(now);   // [federation] after every local chance (local first)
        if (!_humanFirstPass && !_failedPairFallbackPass && _queue.Concat(_remote.Values).Any(u => now - u.Created >= Math.Clamp(FailedPairFallbackSeconds, 0, 300)) &&
            _failedPairHistory.Count + _queue.Sum(u => u.FailedPairAvoidances.Length) +
            _remote.Values.Sum(u => u.FailedPairAvoidances.Length) > 0)
        {
            _failedPairFallbackPass = true;
            try { TryMatch(now); }
            finally { _failedPairFallbackPass = false; }
        }
        if (!_humanFirstPass) RunQualityFallback(now);
        FlushCooldownDefers(now);
    }

    // ---- rematch cooldown + ROOM-END (lock held) ----

    /// <summary>The room's first re-entry (any of its human nodes); "now" if none yet.</summary>
    private double RoomReentryAt(uint room, double now) => _roomFirstReentry.TryGetValue(room, out var at) ? at : now;

    /// <summary>True when two different units of <paramref name="units"/> hold nodes whose last room is the same room and
    /// at least one of the two has re-entered less than <see cref="RematchCooldownSeconds"/> ago.</summary>
    private bool CooldownBlocks(IReadOnlyList<Unit> units, double now, out string why) => CooldownBlocks(units, now, out why, out _);

    /// <param name="left">[2026-12-11] Seconds until the blocking cooldown ends (0 when not blocked).</param>
    private bool CooldownBlocks(IReadOnlyList<Unit> units, double now, out string why, out double left)
    {
        why = "";
        left = 0;
        if (_humanFirstRelax) return false;
        if (RematchCooldownSeconds <= 0) return false;
        // solo rooms only: both LA failures (rooms 13 / 19) were 4 solo entries; a continued duo regrouping with its
        // former opponents (09:01:59Z room 3 within 1 s, 10:17:28Z room 8 within 5 s, both played) keeps forming at once,
        // so the continue-pair / after-CPU answers are unchanged
        if (units.Any(u => u.IsTeam)) return false;
        if (units.Any(u => u.Remote != null))
            // [federation] node ids of another server: no shared history, except a cross-server room hosted here that
            // failed (ROOM-FAIL) [2026-12-08]: its local and remote players are not put together again until the cooldown
            return CrossFailBlocks(units, now, out why, out left);
        double worst = 0; uint room = 0;
        var pairs = new List<string>();
        for (var i = 0; i < units.Count; i++)
            for (var j = i + 1; j < units.Count; j++)
                foreach (var a in units[i].NodeIds)
                    foreach (var b in units[j].NodeIds)
                    {
                        if (!_lastSideByNode.TryGetValue(a, out var la) || !_lastSideByNode.TryGetValue(b, out var lb) ||
                            la.Room != lb.Room || !_pvpRoomIds.Contains(la.Room)) continue;
                        var rest = RematchCooldownSeconds - (now - RoomReentryAt(la.Room, now));
                        if (rest <= 0) continue;
                        pairs.Add($"{a}+{b}");
                        if (rest > worst) { worst = rest; room = la.Room; }
                    }
        if (pairs.Count == 0) return false;
        why = $"room={room} pairs=[{string.Join(",", pairs)}] left={worst:0.#}s";
        left = worst;
        return true;
    }

    /// <summary>CooldownBlocks + remember the deferral for the REMATCH-COOLDOWN log.</summary>
    private bool CooldownDefer(List<Unit> units, double now)
    {
        if (!CooldownBlocks(units, now, out var why, out var left)) return false;
        _cooldownDefers.Add((units, why, now + left));
        return true;
    }

    /// <summary>One REMATCH-COOLDOWN defer line per held group (only groups still waiting after this TryMatch).</summary>
    private void FlushCooldownDefers(double now)
    {
        if (_cooldownDefers.Count == 0) return;
        foreach (var (units, why, until) in _cooldownDefers)
        {
            if (units.Any(u => u.Room != null || (u.Remote == null ? !_queue.Contains(u) : !_remote.ContainsValue(u)))) continue;
            foreach (var u in units)
            {
                u.CooldownDeferredAt ??= now;
                u.CooldownHeldUntil = Math.Max(u.CooldownHeldUntil, until);
            }
            var nodes = units.SelectMany(u => u.NodeIds).OrderBy(n => n).ToList();
            var key = $"{string.Join(",", nodes)}|{why.Split(' ')[0]}";
            if (_cooldownLogged.Count > 4096) _cooldownLogged.Clear();
            if (!_cooldownLogged.Add(key)) continue;
            Log?.Invoke($"REMATCH-COOLDOWN defer {units[0].WorldName} nodes=[{string.Join(",", nodes)}] {why}: these cabinets " +
                        $"were just in one room; not together again until {RematchCooldownSeconds:0.#}s after that room's first re-entry");
        }
        _cooldownDefers.Clear();
    }

    /// <summary>First EntryMatching of each node after its last room: cooldown anchor + ROOM-END reentry.</summary>
    private void NoteReentry(Unit t, double now)
    {
        StampPracticeFrom(t);
        foreach (var c in t.Humans)
        {
            var n = c.NodeId;
            if (!_lastSideByNode.TryGetValue(n, out var last) || now < last.At) continue;
            if (_reentryByNode.TryGetValue(n, out var re) && re.Room == last.Room) continue;
            _reentryByNode[n] = (last.Room, now);
            _roomFirstReentry.TryAdd(last.Room, now);
            _rooms.TryGetValue(last.Room, out var failTrack);
            RoomEnd(last.Room, n, now, $"reentry {t.WorldName} apply={t.ApplyId}{(t.IsTeam ? $" team=[{string.Join(",", t.NodeIds)}]" : "")}");
            // [2026-12-10 team hold] a paired team that left a room that failed (re-entries within RoomFailSeconds) is not sent to other servers for a short time
            if (failTrack != null && t.IsTeam && RoomFailSeconds > 0 && failTrack.ShortEnds >= 2 && now - failTrack.Room.At <= RoomFailSeconds)
                NoteTeamFail(t, now, $"room {last.Room} failed");
            // [2026-12-10 room outcome] the room's humans here left within RoomFailSeconds of the match: it failed (the card says so)
            if (failTrack != null && RoomFailSeconds > 0 && !IsPairPracticeRoom(failTrack.Room) && now - failTrack.Room.At <= RoomFailSeconds &&
                failTrack.ShortEnds >= Math.Min(2, Math.Max(1, failTrack.Humans.Count)))
                NoteRoomOutcome(last.Room, "failed", now);
        }
        if (_reentryByNode.Count > LastRoomMax)
            foreach (var k in _reentryByNode.OrderBy(kv => kv.Value.At).Take(_reentryByNode.Count - LastRoomMax).Select(kv => kv.Key).ToList())
                _reentryByNode.Remove(k);
        if (_roomFirstReentry.Count > LastRoomMax)
            foreach (var k in _roomFirstReentry.OrderBy(kv => kv.Value).Take(_roomFirstReentry.Count - LastRoomMax).Select(kv => kv.Key).ToList())
                _roomFirstReentry.Remove(k);
        // the same cabinet back on a NEW node id (IssueNodeId after a restart / new credit)
        foreach (var tr in _rooms.Values.ToList())
            foreach (var h in tr.Humans)
                if (!tr.Ended.ContainsKey(h.NodeId) && !t.NodeIds.Contains(h.NodeId) &&
                    t.Humans.Any(c => NetDiag.SameCabinet(c, h)))
                    RoomEnd(tr.Room.RoomId, h.NodeId, now,
                        $"reentry-new-node new={string.Join(",", t.Humans.Where(c => NetDiag.SameCabinet(c, h)).Select(c => c.NodeId))} {t.WorldName}");
    }

    private void TrackRoom(Unit u, Room room)
    {
        // rematch cooldown counts only humans-vs-humans rooms (both failures were 4-human P2P rooms): not humans-vs-CPU,
        // lone-team or pair rooms (all group 0), so CPU-room teammates regroup with the waiting solos as before
        if (_pvpRoomIds.Count > LastRoomMax) _pvpRoomIds.Clear();
        if (room.Clients.All(rc => Unit.IsHuman(rc.Client)) && room.Clients.Any(rc => rc.GroupId == 0) &&
            room.Clients.Any(rc => rc.GroupId != 0))
            _pvpRoomIds.Add(room.RoomId);
        if (_rooms.TryGetValue(room.RoomId, out var existing))
        {
            // [2026-12-11 multi-ticket rooms] On a home server every local ticket of a cross-server room is committed with its own Room
            // object (the other tickets' cabs are "foreign" in it), so the room was tracked with the first ticket's cabs only: the
            // others' fetches, re-entries, ROOM-FAIL lines and bench runs were never counted (Taipei, Dec 10-11: 63 rooms). Add this
            // ticket's own cabs to the tracked room (once each; on a host every unit shares one Room object and nothing is added).
            AddTrackedHumans(existing, u, room);
            return;
        }
        // first unit of a new room: every unit of the room is still mapped in _byNode
        var deferred = room.Clients.Where(rc => Unit.IsHuman(rc.Client))
            .Select(rc => _byNode.TryGetValue(rc.Client.NodeId, out var x) ? x : null)
            .Where(x => x?.CooldownDeferredAt != null).Distinct().ToList();
        if (deferred.Count > 0)
        {
            // [2026-12-11] the time the cooldown actually held them: up to the end of the cooldown, not the normal wait after it
            var held = deferred.Max(x => CooldownHeldSeconds(x!, room.At));
            var total = room.At - deferred.Min(x => x!.CooldownDeferredAt!.Value);
            Log?.Invoke($"REMATCH-COOLDOWN placed room={room.RoomId} nodes=[{string.Join(",", deferred.SelectMany(x => x!.NodeIds))}] " +
                        $"after {held:0.#}s held" + (total - held >= 0.5 ? $" (+{total - held:0.#}s normal wait after the cooldown)" : ""));
        }
        _rooms[room.RoomId] = new RoomTrack
        {
            Room = room, WorldName = u.WorldName,
            Humans = room.Clients.Where(rc => Unit.IsHuman(rc.Client) && !room.IsForeign(rc.Client)).Select(rc => rc.Client).ToList(),
        };
        // [2026-12-08 remote bench] host side: remember who the other servers' players were (home + cab)
        if (room.ForeignHome is { } fh)
            foreach (var rc in room.Clients)
                if (Unit.IsHuman(rc.Client) && room.IsForeign(rc.Client) && fh.TryGetValue(rc.Client, out var home))
                    _rooms[room.RoomId].Remotes.Add((RemoteCabKey(home, rc.Client), rc.Client));
        foreach (var rc in room.Clients)
        {
            if (!Unit.IsHuman(rc.Client) || room.IsForeign(rc.Client) || !_byNode.TryGetValue(rc.Client.NodeId, out var owner)) continue;
            var ix = owner.Clients.FindIndex(c => c.NodeId == rc.Client.NodeId);
            if (ix >= 0 && ix < owner.Players.Count) _rooms[room.RoomId].AmByNode[rc.Client.NodeId] = owner.Players[ix].BanapassportAmId;
        }
        if (_rooms.Count > RoomTrackMax)
            foreach (var k in _rooms.OrderBy(kv => kv.Value.Room.At).Take(_rooms.Count - RoomTrackMax).Select(kv => kv.Key).ToList())
                _rooms.Remove(k);
    }

    /// <summary>[2026-12-11 multi-ticket rooms] Add the local humans of <paramref name="room"/> (one ticket's copy of a tracked room)
    /// that the tracked room does not have yet, with their card ids. Never another server's cab, never a node twice.</summary>
    private void AddTrackedHumans(RoomTrack tr, Unit u, Room room)
    {
        foreach (var rc in room.Clients)
        {
            var c = rc.Client;
            if (!Unit.IsHuman(c) || room.IsForeign(c) || tr.Humans.Any(h => h.NodeId == c.NodeId)) continue;
            tr.Humans.Add(c);
            var owner = u.Clients.Any(x => x.NodeId == c.NodeId) ? u : _byNode.TryGetValue(c.NodeId, out var o) ? o : null;
            var ix = owner?.Clients.FindIndex(x => x.NodeId == c.NodeId) ?? -1;
            if (owner != null && ix >= 0 && ix < owner.Players.Count) tr.AmByNode[c.NodeId] = owner.Players[ix].BanapassportAmId;
        }
    }

    /// <summary>[2026-12-11] Seconds the rematch cooldown held this unit before <paramref name="placedAt"/>: from its first deferral to
    /// the end of the cooldown that blocked it (clamped to the placement).</summary>
    private static double CooldownHeldSeconds(Unit u, double placedAt)
    {
        if (u.CooldownDeferredAt is not { } from) return 0;
        var until = u.CooldownHeldUntil > from ? Math.Min(placedAt, u.CooldownHeldUntil) : placedAt;
        return Math.Max(0, until - from);
    }

    private void MarkFetched(uint roomId)
    {
        _fetchedRooms.Add(roomId);
        if (_fetchedRooms.Count > RoomTrackMax * 2)
            foreach (var k in _fetchedRooms.Take(_fetchedRooms.Count - RoomTrackMax).ToList())
                _fetchedRooms.Remove(k);
    }

    /// <summary>
    /// CancelMatching arrived for a room no cabinet has fetched yet. Drop the cancelling unit and return every
    /// other unit in that room to the active search queue (same world / team shape as before the match).
    /// Call under <c>_gate</c>.
    /// </summary>
    private void DissolveUnfetchedRoom(Unit cancelled, uint nodeId, double now, uint applyId)
    {
        var room = cancelled.Room;
        if (room == null) return;
        var roomId = room.RoomId;
        var others = _byNode.Values.Distinct().Where(u => u.Room != null && u.Room.RoomId == roomId
                                                          && !ReferenceEquals(u, cancelled)).ToList();
        var returned = others.SelectMany(u => u.NodeIds).Distinct().OrderBy(n => n).ToList();
        if (_rooms.TryGetValue(roomId, out var retryTrack))
        {
            var excluded = room.Clients.Select((rc, i) => (rc, i))
                .Where(x => cancelled.NodeIds.Contains(x.rc.Client.NodeId)).Select(x => x.i).ToArray();
            FailedRoomRetry(retryTrack, excluded, excluded.SelectMany(i => Enumerable.Range(0, room.Clients.Count)
                .Where(j => !excluded.Contains(j)).Select(j => (i, j))).ToArray(), now);
        }
        Log?.Invoke($"UNFETCHED-CANCEL room={roomId} node={nodeId} apply={applyId}: dissolved, " +
                    $"returned [{string.Join(",", returned)}] to queue");

        var units = others.Append(cancelled).ToList();
        foreach (var rc in room.Clients)
        {
            if (!Unit.IsHuman(rc.Client)) continue;
            _lastSideByNode.Remove(rc.Client.NodeId);
            _lastRoomByNode.Remove(rc.Client.NodeId);
            StatusContact(rc.Client, now, searching: true);
        }
        foreach (var u in units)
        {
            foreach (var n in u.NodeIds) _lastRoomByNode.Remove(n);
            foreach (var ip in u.SourceByNode.Values) _lastRoomByIp.Remove(ip);
            foreach (var c in u.Humans)
                if (!string.IsNullOrEmpty(c.GlobalIpaddress) && c.GlobalIpaddress != "0.0.0.0")
                    _lastRoomByIp.Remove(NetDiag.Norm(c.GlobalIpaddress));
        }
        _pvpRoomIds.Remove(roomId);
        RememberEndedRoom(roomId);
        _rooms.Remove(roomId);
        CurForget(roomId);   // [2026-11-20 current room]
        _evRooms.Remove(roomId);
        _fetchedRooms.Remove(roomId);
        _humansVsCpuRoomAt.Remove(roomId);
        _cpuRooms.RemoveAll(r => r.RoomId == roomId);
        _roomFirstReentry.Remove(roomId);

        foreach (var u in others)
        {
            SaveRetryCredit(u, roomId, now);
            u.Room = null;
            ApplyRetryCredit(u, now);
            if (!_queue.Contains(u)) _queue.Add(u);
        }

        // EvQueueStop skips units that still have a room; clear first so the canceller is logged as leaving the queue.
        cancelled.Room = null;
        if (WantPairSearchLog(cancelled))
            Log?.Invoke(PairSearchLine("cancel", cancelled, now, "CANCEL",
                extra: $"by={nodeId} apply={applyId} unfetched-room={roomId} waited={now - cancelled.Created:0.#}s"));
        // [2026-11-20 status] the match never started: nobody in it is "in a match"
        foreach (var k in _statusInMatch.Where(kv => kv.Value.Room == roomId).Select(kv => kv.Key).ToList()) _statusInMatch.Remove(k);
        Drop(cancelled, now, except: nodeId, reason: $"cancelled unfetched room {roomId}");
        TryMatch(now);
    }

    private void NoteFetch(uint roomId, uint node, double now)
    {
        if (!_rooms.TryGetValue(roomId, out var tr) || tr.Fetched.ContainsKey(node)) return;
        if (tr.Humans.Any(h => h.NodeId == node))
        {
            tr.Fetched[node] = now;
            StartFor(roomId)?.Fetch(now);
        }
    }

    private string FetchText(RoomTrack tr, uint node) =>
        tr.Fetched.TryGetValue(node, out var f) ? $"+{f - tr.Room.At:0.#}s" : "never";

    /// <summary>ROOM-END for one node; ROOM-SUMMARY once every human node of the room has ended.</summary>
    private void RoomEnd(uint roomId, uint node, double now, string reason)
    {
        if (!_rooms.TryGetValue(roomId, out var tr) || tr.Ended.ContainsKey(node)) return;
        if (!tr.Humans.Any(h => h.NodeId == node)) return;
        DiagSeatEnd(tr, node, now, reason);
        StartFor(roomId)?.End(now);
        tr.Ended[node] = (now, reason);
        BenchNoteEnd(tr, node, now, reason);   // [2026-12-07 repeat-failure bench]
        EvRoomEnd(roomId, tr.Humans.First(h => h.NodeId == node), now - tr.Room.At, tr.Fetched.ContainsKey(node), reason);
        var serial = tr.Humans.First(h => h.NodeId == node).PcbSerial;
        if (RoomEndLog)
            Log?.Invoke($"ROOM-END room={roomId} {tr.WorldName} node={node} serial={serial} reason={reason} " +
                        $"+{now - tr.Room.At:0.#}s since match fetched={FetchText(tr, node)} order={tr.Ended.Count}/{tr.Humans.Count}");
        if (tr.Ended.Count < tr.Humans.Count) return;
        var ends = tr.Humans.OrderBy(h => tr.Ended[h.NodeId].At).ThenBy(h => h.NodeId)
            .Select(h => $"{h.NodeId}:{tr.Ended[h.NodeId].Reason.Split(' ')[0]}@+{tr.Ended[h.NodeId].At - tr.Room.At:0.#}s" +
                         $"(fetch {FetchText(tr, h.NodeId)})");
        var times = tr.Humans.Select(h => tr.Ended[h.NodeId].At).ToList();
        if (RoomEndLog)
            Log?.Invoke($"ROOM-SUMMARY room={roomId} {tr.WorldName} humans={tr.Humans.Count} spread={times.Max() - times.Min():0.#}s " +
                        $"ends: {string.Join(" ", ends)}");
        RememberEndedRoom(roomId);
        ForgetLastRoomAnnotations(roomId);
        if (_retrySnapshots.ContainsKey(roomId)) _retryEndedRooms[roomId] = tr;
        _rooms.Remove(roomId);
    }

    private void SweepRooms(double now)
    {
        if (!RoomEndLog || RoomEndTimeoutSeconds <= 0) return;
        foreach (var tr in _rooms.Values.Where(r => now - r.Room.At > RoomEndTimeoutSeconds).ToList())
            foreach (var h in tr.Humans.ToList())
                if (!tr.Ended.ContainsKey(h.NodeId))
                    RoomEnd(tr.Room.RoomId, h.NodeId, now, $"timeout (no re-entry or cancel within {RoomEndTimeoutSeconds:0}s)");
    }

    /// <summary>SoloPairVsCpu: exactly two all-human solos in the world's queue, both waiting long enough -> teammates
    /// vs two CPU stand-ins. False (keep waiting) otherwise, or when no stand-in node id is free.</summary>
    private bool TrySoloPairVsCpu(Unit a, List<Unit> bucket, double now)
    {
        static bool HumanSolo(Unit u) => !u.IsTeam && !u.Pair && !u.OneOnOne && u.Clients.All(Unit.IsHuman);
        if (!HumanSolo(a) || now - a.Created < SoloPairVsCpuSeconds) return false;
        var others = bucket.Where(u => !ReferenceEquals(u, a) && u.Room == null && Compatible(a, u, now, ignoreSoft: true)).ToList();
        if (others.Count != 1 || !HumanSolo(others[0]) || now - others[0].Created < SoloPairVsCpuSeconds) return false;
        var b = others[0];
        if (SoloPairReturnWaitSeconds > 0)
        {
            _cpuRooms.RemoveAll(r => now - r.At >= SoloPairReturnWaitSeconds);
            var mine = a.NodeIds.Concat(b.NodeIds).ToHashSet();
            var busy = _cpuRooms.FirstOrDefault(r => SameOrLinkedWorld(a.World, r.World) &&
                                                     !r.Clients.Any(c => mine.Contains(c.Client.NodeId)));
            if (busy != null)
            {
                if (!a.SoloPairWaitLogged)
                {
                    a.SoloPairWaitLogged = true;
                    Log?.Invoke($"solo pair: nodes=[{string.Join(",", mine)}] waiting for the players of CPU room {busy.RoomId} " +
                                $"(started {now - busy.At:0}s ago, up to {SoloPairReturnWaitSeconds:0}s) to make a 4-human room");
                }
                return false;
            }
        }
        var first = a.Created <= b.Created ? a : b;
        var second = ReferenceEquals(first, a) ? b : a;
        if (SoloPairRegroupSeconds > 0 && now - first.Created < SoloPairRegroupSeconds)
        {
            var mine = a.NodeIds.Concat(b.NodeIds).ToHashSet();
            foreach (var n in mine)
            {
                if (!_lastSideByNode.TryGetValue(n, out var last) || now - last.At > RegroupRoomMaxAge) continue;
                var members = _lastSideByNode.Where(kv => kv.Value.Room == last.Room).Select(kv => kv.Key).ToList();
                if (members.Count < 4) continue;                      // only a 4-human room is worth regrouping
                var coming = members.Where(m => !mine.Contains(m) && !_queue.Any(u => u.Room == null && u.NodeIds.Contains(m))).ToList();
                if (coming.Count == 0) continue;
                if (!a.SoloPairRegroupLogged)
                {
                    a.SoloPairRegroupLogged = true;
                    Log?.Invoke($"solo pair: nodes=[{string.Join(",", mine)}] waiting for [{string.Join(",", coming)}] of 4-human room " +
                                $"{last.Room} to come back (up to {SoloPairRegroupSeconds:0}s)");
                }
                return false;
            }
        }
        if (CooldownDefer(new List<Unit> { first, second }, now)) return false;
        Log?.Invoke($"solo pair: nodes=[{first.Clients[0].NodeId},{second.Clients[0].NodeId}] the only 2 humans after " +
                    $"{now - second.Created:0}s/{now - first.Created:0}s, teammates vs 2 CPU stand-ins (no human gets a CPU partner)");
        return MakeHumansVsCpuRoom(new List<Unit> { first, second }, now);
    }

    /// <summary>CrossWorldTeamRooms: a lone all-human duo in a team world + exactly two all-human solos (and nobody else)
    /// in the linked solo world -> one 4-human room. Units may be local or federated remote tickets; a mix is an XMATCH
    /// offer (at least one local search and one peer ticket). Same-server rooms stay local (no offer).</summary>
    private bool TryCrossWorldRoom(double now)
    {
        static bool AllHuman(Unit u) => u.Clients.All(Unit.IsHuman) && !u.Pair && !u.OneOnOne;
        static string Game(Unit u) { var p = u.BaseKey.Split('|'); return p.Length >= 4 ? $"{p[0]}|{p[1]}|{p[3]}" : u.BaseKey; }
        bool Open(Unit u) =>
            u.Room == null && u.Reserved == null && !PastFailureHeld(u, now) && !Lagging(u, now) && !HeldForTeammate(u, now) &&
            (u.Remote == null || (u.Remote.ExpiresAt > now && (FedMayHostWith?.Invoke(u.Remote.Home) ?? true) && (u.CustomRoomId > 0 || !IsRemoteBenched(u, now))));
        var visible = _queue.AsEnumerable();
        if (FedEnabled) visible = visible.Concat(_remote.Values);
        var open = visible.Where(Open).ToList();
        foreach (var d in open.Where(u => u.IsTeam && u.Slots == TeamSlots && AllHuman(u)).ToList())
        {
            if (!CrossWorldOk.Contains(d.World) || !LinkedWorlds.TryGetValue(d.World, out var soloWorld) || !CrossWorldOk.Contains(soloWorld))
                continue;
            if (d.World < soloWorld) continue;                       // 14 -> 13, 19 -> 18: d must be the team world
            if (open.Any(u => !ReferenceEquals(u, d) && u.World == d.World && Game(u) == Game(d))) continue;
            var solos = open.Where(u => u.World == soloWorld && Game(u) == Game(d)).OrderBy(u => u.Created).ToList();
            if (solos.Count != 2 || !solos.All(u => !u.IsTeam && AllHuman(u))) continue;
            var all = new List<Unit> { d };
            all.AddRange(solos);
            if (all.Any(x => NetcodeGateOf(x) != NetcodeRefusal.None)) continue;   // [2026-12-13] Client version minimum, on this path too
            // [2026-12-06] different delay settings never share a room, on this path too
            var netOk = true;
            for (var i = 0; i < all.Count && netOk; i++)
                for (var j = i + 1; j < all.Count && netOk; j++)
                    netOk = NetcodeAllowed(all[i], all[j]);
            if (!netOk) continue;
            var anyRemote = all.Any(u => u.Remote != null);
            if (anyRemote && (!FedEnabled || all.All(u => u.Remote != null))) continue;
            if (!AllHookLockAllowed(all)) continue;                    // [2026-12-05] same hook build only
            // Connection filter on every pair, local-only rooms included (they used to skip it entirely).
            var connOk = true;
            for (var i = 0; i < all.Count && connOk; i++)
                for (var j = i + 1; j < all.Count && connOk; j++)
                    connOk = IsCrossPair(all[i], all[j]) ? CrossConnAllowed(all[i], all[j], now) : ConnAllowed(all[i], all[j], now);
            if (!connOk) continue;
            if (anyRemote)
            {
                var ok = true;
                for (var i = 0; i < all.Count && ok; i++)
                    for (var j = i + 1; j < all.Count && ok; j++)
                    {
                        var a = all[i]; var b = all[j];
                        if (a.AmIds.Overlaps(b.AmIds) || a.NodeIds.Overlaps(b.NodeIds)) { ok = false; break; }
                        if (a.BlAm.Overlaps(b.AmIds) || b.BlAm.Overlaps(a.AmIds)) { ok = false; break; }
                    }
                if (!ok || CooldownBlocks(all, now, out _)) continue;
            }
            var who = $"team nodes=[{string.Join(",", d.NodeIds)}] ({d.WorldName}) + solos " +
                      $"[{solos[0].Clients[0].NodeId},{solos[1].Clients[0].NodeId}] ({solos[0].WorldName})";
            if (anyRemote)
            {
                Log?.Invoke($"XMATCH cross-world room: {who}");
                var clients = d.Clients.Select(c => new RoomClient(0, c))
                    .Concat(solos.SelectMany(u => u.Clients.Select(c => new RoomClient(1, c)))).ToList();
                Propose(all, clients, now);
            }
            else
            {
                Log?.Invoke($"cross-world room: {who}, EXPERIMENTAL");
                if (!TryMakeRoom((new List<Unit> { d }, solos), now))
                    return false;
            }
            return true;
        }
        return false;
    }

    private static int Humans((List<Unit> S0, List<Unit> S1) sides) => sides.S0.Concat(sides.S1).Sum(u => u.Humans.Count());

    /// <summary>results-hang fix #1: the units that put exactly two humans on one side (2 slots, no CPU partner
    /// entry): a lone 2-human team, or the anchor solo plus the first compatible solo (FIFO).</summary>
    private static List<Unit>? HumansTogether(Unit a, List<Unit> pool)
    {
        static bool AllHuman(Unit u) => u.Clients.All(Unit.IsHuman);
        if (!AllHuman(a)) return null;
        if (a.IsTeam) return a.Slots == TeamSlots ? new List<Unit> { a } : null;
        var b = pool.FirstOrDefault(u => !u.IsTeam && AllHuman(u));
        return b == null ? null : new List<Unit> { a, b };
    }

    /// <summary>results-hang fix #1: both humans in group 0, one CPU stand-in per human in group 1 (on that human's own
    /// 2nd node id, listed after all humans). False (no room) if a stand-in node id can't be found.</summary>
    private bool MakeHumansVsCpuRoom(List<Unit> units, double now)
    {
        var humans = units.SelectMany(u => u.Clients).ToList();
        var npcs = new List<RoomClient>();
        foreach (var h in humans)
        {
            var node = StandInNode(h.NodeId, units);
            if (node == 0 || npcs.Any(n => n.Client.NodeId == node)) return false;
            npcs.Add(new RoomClient(1, StandIn(h, node)));
        }
        var room = new Room
        {
            RoomId = _nextRoom++, At = now, World = units[0].World, Humans = humans.Count,
            Clients = humans.Select(c => new RoomClient(0, c)).Concat(npcs).ToList(),
        };
        foreach (var u in units)
        {
            _queue.Remove(u);
            u.Room = room;
            RememberRoom(u, room);
        }
        _cpuRooms.Add(room);
        EmitLocalRoom(room, units, units[0].WorldName);
        _humansVsCpuRoomAt[room.RoomId] = now;
        if (_humansVsCpuRoomAt.Count > LastRoomMax)
            foreach (var k in _humansVsCpuRoomAt.OrderBy(kv => kv.Value).Take(_humansVsCpuRoomAt.Count - LastRoomMax).Select(kv => kv.Key).ToList())
                _humansVsCpuRoomAt.Remove(k);
        Log?.Invoke($"MATCH room={room.RoomId} {units[0].WorldName} humans-vs-cpu " +
                    $"[{string.Join(",", humans.Select(c => c.NodeId))}] vs CPU [{string.Join(",", npcs.Select(n => n.Client.NodeId))}] " +
                    $"(humans={humans.Count}/4, HumansVsCpu)");
        var src = new Dictionary<uint, string>();
        foreach (var u in units) foreach (var kv in u.SourceByNode) src[kv.Key] = kv.Value;
        Log?.Invoke(NetDiag.MatchLine(room.RoomId, room.Clients.Select(c => (c.GroupId, c.Client)), src, Realms));
        return true;
    }

    /// <summary>LoneTeamVsCpu: the team's two human clients, both group 0, no other clients (game adds CPU opponents).</summary>
    private void MakeLoneTeamRoom(Unit team, double now)
    {
        var room = new Room
        {
            RoomId = _nextRoom++, At = now, World = team.World, Humans = team.Clients.Count,
            Clients = team.Clients.Select(c => new RoomClient(0, c)).ToList(),
        };
        _queue.Remove(team);
        team.Room = room;
        RememberRoom(team, room);
        EmitLocalRoom(room, new[] { team }, team.WorldName);
        Log?.Invoke($"MATCH room={room.RoomId} {team.WorldName} lone-team-vs-cpu T[{string.Join(",", team.NodeIds)}] " +
                    $"vs CPU (humans={room.Humans}/4, LoneTeamVsCpu)");
        Log?.Invoke(NetDiag.MatchLine(room.RoomId, room.Clients.Select(c => (c.GroupId, c.Client)), team.SourceByNode, Realms));
    }

    private void MakeRoom((List<Unit> S0, List<Unit> S1) sides, double now)
    {
        var clients = new List<RoomClient>();
        var all = sides.S0.Concat(sides.S1).ToList();
        var npcs = new List<string>();
        if (all[0].Ranked && all.Select(u => u.Attr2).Distinct().Count() > 1)
        {
            ClassMergeRooms++;
            Log?.Invoke($"CLASS merge: {all[0].WorldName} classes=[{string.Join(",", all.Select(u => u.Attr2))}] " +
                        $"waited={now - all.Min(u => u.Created):0.#}s (no same-class room; max distance {ClassMergeMaxDistance})");
        }
        void AddSide(List<Unit> side, uint group)
        {
            foreach (var u in side) clients.AddRange(u.Clients.Select(c => new RoomClient(group, c)));
            if (!CpuStandIns) return;
            var free = TeamSlots - side.Sum(u => u.Slots);
            foreach (var u in side.Where(u => !u.IsTeam))
            {
                if (free <= 0) break;
                var owner = u.Clients[0];
                var node = StandInNode(owner.NodeId, all);
                if (node == 0) { npcs.Add($"g{group} none-for-{owner.NodeId}"); continue; }
                clients.Insert(clients.FindIndex(x => ReferenceEquals(x.Client, owner)) + 1,
                    new RoomClient(group, StandIn(owner, node)));
                npcs.Add($"g{group} {node}(of {owner.NodeId})");
                free--;
            }
        }
        AddSide(sides.S0, 0);
        AddSide(sides.S1, 1);
        var room = new Room
        {
            RoomId = _nextRoom++, Clients = clients, At = now, World = all[0].World,
            Humans = all.Sum(u => u.Humans.Count()),
        };
        foreach (var u in all)
        {
            _queue.Remove(u);
            u.Room = room;
            RememberRoom(u, room);
        }
        EmitLocalRoom(room, all, all[0].WorldName);
        NoteQualityFallback(all, now);
        string Desc(List<Unit> s) => string.Join("+", s.Select(u => $"{(u.IsTeam ? "T" : "S")}[{string.Join(",", u.NodeIds)}]"));
        Log?.Invoke($"MATCH room={room.RoomId} {all[0].WorldName} {Desc(sides.S0)} vs {Desc(sides.S1)} (humans={room.Humans}/4)");
        if (npcs.Count > 0) Log?.Invoke($"MATCH room={room.RoomId} cpu-stand-ins: {string.Join(", ", npcs)}");
        var src = new Dictionary<uint, string>();
        foreach (var u in all) foreach (var kv in u.SourceByNode) src[kv.Key] = kv.Value;
        Log?.Invoke(NetDiag.MatchLine(room.RoomId, clients.Select(c => (c.GroupId, c.Client)), src, Realms));
    }

    /// <summary>1on1 worlds: two clients, the earlier searcher in group 0, the other in group 1 (same order for both).</summary>
    private void MakeOneOnOneRoom(Unit a, Unit b, double now)
    {
        var ordered = new[] { a, b }.OrderBy(u => u.Created).ThenBy(u => u.LeaderNode).ToList();
        var room = new Room
        {
            RoomId = _nextRoom++, At = now, World = a.World, Humans = 2,
            Clients = new List<RoomClient> { new(0, ordered[0].Clients[0]), new(1, ordered[1].Clients[0]) },
        };
        foreach (var u in ordered)
        {
            _queue.Remove(u);
            u.Room = room;
            RememberRoom(u, room);
        }
        EmitLocalRoom(room, ordered, a.WorldName);
        NoteQualityFallback(ordered, now);
        Log?.Invoke($"MATCH room={room.RoomId} {a.WorldName} 1on1 S[{ordered[0].LeaderNode}] vs S[{ordered[1].LeaderNode}] " +
                    "(humans=2/2, no CPU seats)");
        var src = new Dictionary<uint, string>();
        foreach (var u in ordered) foreach (var kv in u.SourceByNode) src[kv.Key] = kv.Value;
        Log?.Invoke(NetDiag.MatchLine(room.RoomId, room.Clients.Select(c => (c.GroupId, c.Client)), src, Realms));
    }

    /// <summary>
    /// Pair worlds: one room with the two cabinets, both group 0, in a fixed order so both see the same list.
    /// World 5: lower am_id first = the cabinet the game makes the leader (own pilot id &lt; partner id, assuming
    /// am_id == pilot_id as on our card server); worlds 21/22: lower node id first (the recruit leader rule is unknown).
    /// </summary>
    private void MakePairRoom(Unit a, Unit b, double now)
    {
        static long Am(Unit u) => u.Players.Count > 0 ? u.Players[0].BanapassportAmId : 0;
        var ordered = a.World == OnlineTagWorld
            ? new[] { a, b }.OrderBy(u => Am(u) == 0 ? long.MaxValue : Am(u)).ThenBy(u => u.LeaderNode).ToList()
            : new[] { a, b }.OrderBy(u => u.LeaderNode).ToList();
        var room = new Room
        {
            RoomId = _nextRoom++, At = now, World = a.World, Humans = 2,
            Clients = ordered.Select(u => new RoomClient(0, u.Clients[0])).ToList(),
        };
        foreach (var u in ordered)
        {
            _queue.Remove(u);
            u.Room = room;
            RememberRoom(u, room);
        }
        NoteQualityFallback(ordered, now);
        Log?.Invoke($"MATCH room={room.RoomId} {a.WorldName} pair [{string.Join(",", ordered.Select(u => u.LeaderNode))}] " +
                    $"key={a.Attr2} am=[{string.Join(",", ordered.Select(Am))}] (humans=2/2, both group 0)");
        if (a.World == OnlineTagWorld)
        {
            var ams = ordered.Select(Am).ToList();
            if (ams.All(x => x != 0) && ams.Min() != a.Attr2)
                (Warn ?? Log)?.Invoke($"TAG-WARN room={room.RoomId} pair key {a.Attr2} != lower am_id {ams.Min()}: am_id is not the " +
                                      "pilot id here (or ids come from different card servers) - leader/member may disagree");
        }
        var src = new Dictionary<uint, string>();
        foreach (var u in ordered) foreach (var kv in u.SourceByNode) src[kv.Key] = kv.Value;
        Log?.Invoke(NetDiag.MatchLine(room.RoomId, room.Clients.Select(c => (c.GroupId, c.Client)), src, Realms));
    }

    /// <summary>The cabinet's own unused 2nd IssueNodeId id; unknown batch (server restarted) -> id + 1 unless that id
    /// is a human node of a waiting/matched unit. 0 = none usable.</summary>
    private uint StandInNode(uint humanNode, List<Unit> roomUnits)
    {
        bool Taken(uint n) => n == 0 || (_byNode.TryGetValue(n, out var u) && u.NodeIds.Contains(n)) ||
                              roomUnits.Any(r => r.Clients.Any(c => c.NodeId == n));
        if (_siblings.TryGetValue(humanNode, out var sib))
            foreach (var n in sib) if (!Taken(n)) return n;
        return humanNode == uint.MaxValue || Taken(humanNode + 1) ? 0 : humanNode + 1;
    }

    /// <summary>Same shape as the game's own CPU partner entry ([exe addr]): no address, am_id 0, own loc/pref.</summary>
    private static Client StandIn(Client owner, uint node)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = NpcSerial, LocId = owner.LocId ?? "", PrefCode = owner.PrefCode,
            GlobalIpaddress = "0.0.0.0", GlobalPort = 0, LocalIpaddress = "0.0.0.0", LocalPort = 0,
            NatMappingType = NatMappingType.NmNone, NatFilteringType = NatFilteringType.NfNone,
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = "N" });
        return c;
    }

    /// <summary>
    /// True when the cross pass at the end of this local TryMatch can still give this duo a 4-human room with a
    /// peer's team (eligible, not reserved, same bucket, compatible). In that case the 20s CPU fallback must wait.
    /// </summary>
    private bool CrossHumanTeamAvailable(Unit a, double now)
    {
        if (!FedEnabled || a.Reserved != null || a.CustomRoomId > 0) return false;
        if (!FedEligibleLocal(a, now)) return false;
        return _remote.Values.Any(u =>
            u.Reserved == null && u.Remote is { } r && r.ExpiresAt > now &&
            (FedMayHostWith?.Invoke(r.Home) ?? true) &&
            BucketKey(u) == BucketKey(a) && IsLoneDuo(u) && Compatible(a, u, now, ignoreSoft: true));
    }

    /// <summary>duo fix: a 2-slot team entry of two humans (not a pair-world entry, not 1on1).</summary>
    /// <summary>
    /// Commit a 4-human room unless a leftover Find-a-Partner pair still needs leftover practice time.
    /// Call under <c>_gate</c>. Returns false when the room was not created (caller must not treat it as placed).
    /// </summary>
    private bool TryMakeRoom((List<Unit> S0, List<Unit> S1) sides, double now)
    {
        if (PracticeDwellBlocks(sides, now)) return false;
        MakeRoom(sides, now);
        return true;
    }

    /// <summary>True when this 4-human (or would-be 4-human) room includes a leftover FAP pair still in its practice dwell.</summary>
    private bool PracticeDwellBlocks((List<Unit> S0, List<Unit> S1) sides, double now)
    {
        if (_humanFirstRelax) return false;
        var units = sides.S0.Concat(sides.S1).ToList();
        if (units.Sum(u => u.Humans.Count()) < 4) return false;
        var held = units.Where(u => DuoNeedsPracticeDwell(u, now)).ToList();
        if (held.Count == 0) return false;
        foreach (var u in held)
        {
            if (u.PracticeDwellLogged) continue;
            u.PracticeDwellLogged = true;
            var waited = now - PracticeAnchor(u);
            var remain = Math.Max(0, PairPracticeDwellSeconds - waited);
            Log?.Invoke($"PAIR-SEARCH practice-dwell nodes=[{string.Join(",", u.NodeIds)}] " +
                        $"answer=WAIT held 4-human room until leftover practice " +
                        $"{PairPracticeDwellSeconds:0}s (waited {waited:0.#}s, {remain:0.#}s left)");
        }
        return true;
    }

    private static double PracticeAnchor(Unit t) => t.PracticeFrom > 0 ? t.PracticeFrom : t.Created;

    /// <summary>Leftover Find-a-Partner duo still inside the leftover-practice window.</summary>
    private bool DuoNeedsPracticeDwell(Unit t, double now) =>
        PairPracticeSearch && PairPracticeDwellSeconds > 0 && t.PracticeFrom > 0 && t.Room == null &&
        IsLoneDuo(t) && now - t.PracticeFrom < PairPracticeDwellSeconds;

    /// <summary>
    /// Before CurEndForSearch / NoteReentry: if this cabinet is already in a 4-human room that is still
    /// loading (very young, or a local team leader has not fetched it), keep that room and do not start
    /// a new search. Call under <c>_gate</c>.
    /// </summary>
    private bool TryKeepInLoadingFourHumanRoom(Request.EntryMatching e, Unit incoming, double now, string? sourceIp)
    {
        if (!_byNode.TryGetValue(e.Myclient.NodeId, out var cur) || cur.Room == null) return false;
        if (RoomIsTornDown(cur.Room) || !FourHumanStillLoading(cur.Room, now)) return false;
        var room = cur.Room;
        if (ReleaseOnReentry(room, incoming, e.Myclient.NodeId, now)) return false;   // [2026-12-09 fast room fail]
        if (CrossRoomGivenUp(room, cur, e.Myclient.NodeId, now)) return false;
        cur.LastSeen = now;
        if (cur.SeenByNode != null) cur.SeenByNode[e.Myclient.NodeId] = now;
        var prev = cur.ApplyId;
        cur.ApplyId = incoming.ApplyId;
        if (!string.IsNullOrEmpty(sourceIp)) cur.SourceByNode[e.Myclient.NodeId] = NetDiag.Norm(sourceIp);
        var fetched = 0;
        var leaders = _byNode.Values.Where(u => u.Room?.RoomId == room.RoomId).Distinct().Select(u => u.LeaderNode).ToList();
        if (_rooms.TryGetValue(room.RoomId, out var tr))
            fetched = leaders.Count(n => tr.Fetched.ContainsKey(n));
        Log?.Invoke($"PAIR-SEARCH reject-reentry room={room.RoomId} nodes=[{string.Join(",", cur.NodeIds)}] " +
                    $"apply={incoming.ApplyId} was-apply={prev} still-loading age={now - room.At:0.#}s " +
                    $"leaders-fetched={fetched}/{leaders.Count} keep the 4-human match");
        return true;
    }

    /// <summary>
    /// A 4-human all-human PvP room is still loading when it is younger than the practice dwell, or a
    /// local team's leader has not fetched it yet (partners never poll after a class-team re-entry).
    /// The unfetched-leader clause is also capped at the dwell so a finished match whose partner never
    /// CheckMatching'd can still be left.
    /// </summary>
    private bool FourHumanStillLoading(Room room, double now)
    {
        if (room.Humans < 4) return false;
        if (_rooms.TryGetValue(room.RoomId, out var rel) && rel.Released) return false;   // [2026-12-08] cross-server, [2026-12-09] any room
        if (room.Clients.Any(rc => !Unit.IsHuman(rc.Client))) return false;
        var dwell = PairPracticeDwellSeconds > 0 ? PairPracticeDwellSeconds : 30;
        var young = now - room.At < dwell;
        var units = _byNode.Values.Where(u => u.Room?.RoomId == room.RoomId).Distinct().ToList();
        var unfetchedLeader = units.Any(u =>
            !_rooms.TryGetValue(room.RoomId, out var tr) || !tr.Fetched.ContainsKey(u.LeaderNode));
        return young || (unfetchedLeader && now - room.At < dwell);
    }

    /// <summary>[2026-12-08 dead-room release] Number of times every local cab of a cross-server room must search again while
    /// the room is still loading before the room is let go (the cabs search normally again). 0 = off (default here; the config
    /// default is 3, chosen by the user on Dec 8). Taipei, Dec 8: cross-server rooms whose cabs searched again 1-3 times still played in some cases (3 of 4
    /// rooms with 1-2 tries, 1 of 4 with 3), every room with 4 failed, and those held everyone about 34 s.</summary>
    public int CrossRoomReleaseReentries { get; set; }

    /// <summary>Count this refused search; true when every local cab of this cross-server room has now given up on it.
    /// [2026-12-10 cross-server rooms] A search counts for every cab of the unit that sent it: a class team is searched for by
    /// its leader only and the partner cab never polls, so counting nodes one by one never let a room with a local team go
    /// (Dec 10: one cross-server room was let go by one home at +24 s, while the host kept its team and its solo until +42 s and
    /// +65 s, although both had searched again four times).</summary>
    private bool CrossRoomGivenUp(Room room, Unit unit, uint node, double now)
    {
        if (room.FedOffer == null || CrossRoomReleaseReentries <= 0 || !_rooms.TryGetValue(room.RoomId, out var tr)) return false;
        if (tr.Released) return true;
        foreach (var n in unit.NodeIds.Append(node).Distinct())
            tr.HeldReentries[n] = tr.HeldReentries.GetValueOrDefault(n) + 1;
        // [2026-12-11 dead-room release] Every local cab in the room, not just tr.Humans: on a home server each ticket is committed with
        // its own Room object and the room is tracked from the first one only, so tr.Humans held a single cab (Taipei, Dec 11: the room was
        // let go when that one cab had searched 3 times while its room mates, still attached to the room, had not been counted).
        var attached = _byNode.Values.Where(u => u.Room?.RoomId == room.RoomId).Distinct().ToList();
        var local = attached.SelectMany(u => u.Humans).Concat(tr.Humans).Select(h => h.NodeId).Distinct().ToList();
        if (local.Count == 0 || !local.All(n => tr.HeldReentries.GetValueOrDefault(n) >= CrossRoomReleaseReentries))
            return false;
        tr.Released = true;
        Log?.Invoke($"PAIR-SEARCH release-dead-room room={room.RoomId} nodes=[{string.Join(",", local)}] " +
                    $"age={now - room.At:0.#}s: every local cab searched again {CrossRoomReleaseReentries}+ times while the cross-server " +
                    "room was loading; letting it go so they search normally");
        // [2026-12-11 dead-room release] The searching unit goes on through its own entry. Every other local unit is still attached to the
        // room and answers its polls with it until the unit expires (a cab that searched again and now only polls sat on Stand by for ~2
        // minutes): release it like a no-show room's other seats, so its next poll is MATCH_CANCELED and its search goes first.
        foreach (var other in attached.Where(u => !ReferenceEquals(u, unit)))
            ReleaseDeadRoomUnit(other, now, keepQueued: false);
        return true;
    }

    private bool RoomIsTornDown(Room room) => room != null && _endedRooms.Contains(room.RoomId);

    private void RememberEndedRoom(uint roomId)
    {
        Relay?.Checkpoint(roomId, "ended");
        _endedRooms.Add(roomId);
        if (_endedRooms.Count > RoomTrackMax * 2)
            foreach (var k in _endedRooms.Take(_endedRooms.Count - RoomTrackMax).ToList())
                _endedRooms.Remove(k);
    }

    private void ForgetLastRoomAnnotations(uint roomId)
    {
        // Only the MMS-POST last-room annotation. _lastSideByNode stays: rematch cooldown and
        // regroup still need to know who was just in this room after it has fully ended.
        foreach (var k in _lastRoomByNode.Where(kv => kv.Value.Room == roomId).Select(kv => kv.Key).ToList())
            _lastRoomByNode.Remove(k);
        foreach (var k in _lastRoomByIp.Where(kv => kv.Value.Room == roomId).Select(kv => kv.Key).ToList())
            _lastRoomByIp.Remove(k);
    }

    /// <summary>
    /// Close leftover room seats for cabinets behind this public IP that are no longer in a live unit
    /// (IssueNodeId after a credit / restart). Other cabinets in the same room are left until they
    /// re-enter or time out, so they are not logged as having abandoned the room. Call under <c>_gate</c>.
    /// </summary>
    private void CloseAbandonedRoomsForSource(string sourceIp, double now, IReadOnlyList<uint> issued)
    {
        var ip = NetDiag.Norm(sourceIp);
        if (string.IsNullOrEmpty(ip)) return;
        foreach (var tr in _rooms.Values.ToList())
        {
            var involved = tr.Humans.Any(h => NetDiag.Norm(h.GlobalIpaddress) == ip) ||
                           (_lastRoomByIp.TryGetValue(ip, out var last) && last.Room == tr.Room.RoomId);
            if (!involved) continue;
            if (_byNode.Values.Any(u => u.Room?.RoomId == tr.Room.RoomId)) continue;
            var leftover = tr.Humans.Where(h => !tr.Ended.ContainsKey(h.NodeId)).ToList();
            if (leftover.Count == 0) continue;
            foreach (var h in leftover.Where(h => NetDiag.Norm(h.GlobalIpaddress) == ip))
            {
                DiagAbandoned(tr, h, issued, now);
                RoomEnd(tr.Room.RoomId, h.NodeId, now, "abandoned-reregister");
            }
        }
    }

    /// <summary>
    /// If this team search just left a 2-human Find-a-Partner room, stamp <see cref="Unit.PracticeFrom"/>
    /// from the first fetch of that room (else the room start). Call under <c>_gate</c> before RoomEnd.
    /// </summary>
    private void StampPracticeFrom(Unit t)
    {
        if (t.PracticeFrom > 0) return;
        double? from = null;
        foreach (var c in t.Humans)
        {
            if (!_lastSideByNode.TryGetValue(c.NodeId, out var last)) continue;
            if (!_rooms.TryGetValue(last.Room, out var tr)) continue;
            if (!IsPairPracticeRoom(tr.Room)) continue;
            var at = tr.Fetched.TryGetValue(c.NodeId, out var f) ? f
                     : tr.Fetched.Count > 0 ? tr.Fetched.Values.Min()
                     : tr.Room.At;
            from = from == null ? at : Math.Min(from.Value, at);
        }
        if (from != null) t.PracticeFrom = from.Value;
    }

    /// <summary>Find-a-Partner / recruit / tag pair room: two humans, both group 0.</summary>
    private static bool IsPairPracticeRoom(Room room) =>
        room.Humans == 2 && room.Clients.Count == 2 && room.Clients.All(rc => rc.GroupId == 0 && Unit.IsHuman(rc.Client));

    private bool IsLoneDuo(Unit t) => !t.Pair && !t.OneOnOne && t.Slots == TeamSlots && t.Clients.Count == 2 &&
                                     t.Clients.All(Unit.IsHuman);

    /// <summary>True while a swallowed early Team Up cancel is holding this unit in the queue.</summary>
    private bool InTeamUpCancelGrace(Unit t, double now) =>
        TeamUpCancelGraceSeconds > 0 && t.CancelGraceUntil > 0 && now < t.CancelGraceUntil;

    /// <summary>
    /// Swallow CancelMatching for a waiting all-human team entry when it arrives in the first
    /// TeamUpCancelGraceSeconds of the search, or during the grace started by an earlier swallowed cancel.
    /// </summary>
    private bool ShouldSwallowTeamUpCancel(Unit t, double now) =>
        TeamUpCancelGraceSeconds > 0 && t.Room == null && IsLoneDuo(t) &&
        (now - t.Created < TeamUpCancelGraceSeconds || InTeamUpCancelGrace(t, now));

    /// <summary>continue-pair fix: both humans of a 2-slot all-human team were on the same side of one recent room.</summary>
    private bool IsContinuePair(Unit t, double now)
    {
        if (t.Pair || t.OneOnOne || t.Slots != TeamSlots || !t.Clients.All(Unit.IsHuman)) return false;
        if (!_lastSideByNode.TryGetValue(t.Clients[0].NodeId, out var a) ||
            !_lastSideByNode.TryGetValue(t.Clients[1].NodeId, out var b)) return false;
        return a.Room == b.Room && a.Group == b.Group && now - a.At <= ContinuePairWindow && now >= a.At;
    }

    /// <summary>Both humans' last room is the same recent humans-vs-CPU room (call with RecentTeammates already true).</summary>
    private bool IsAfterCpuRoom(Unit t, double now)
    {
        if (!_lastSideByNode.TryGetValue(t.Clients[0].NodeId, out var a)) return false;
        return _humansVsCpuRoomAt.TryGetValue(a.Room, out var at) && now - at <= ContinuePairWindow && now >= at;
    }

    private void RememberRoom(Unit u, Room room)
    {
        RememberFixedPair(u, room);
        if (_humanFirstRelax && !_rooms.ContainsKey(room.RoomId))
            Log?.Invoke($"human-first: room={room.RoomId} humans={room.Humans}; bypassed soft waits");
        RememberRetrySnapshot(u, room);
        _pairTransports.Remove(u);
        DiagRememberRoom(u, room);
        NotePairMates(u, room);   // [2026-12-12 pair re-entry hold]
        EvRoomCreated(u, room);
        TrackRoom(u, room);
        CurNoteLocal(u, room);   // [2026-11-20 current room]
        RelayNoteRoom(room);    // [2026-12-09 relay fallback]
        foreach (var rc in room.Clients)
            if (Unit.IsHuman(rc.Client) && !room.IsForeign(rc.Client))
            {
                var key = StatusKey(rc.Client);
                _statusInMatch[key] = (room.RoomId, room.At);
                _statusSeen[key] = Math.Max(room.At, _statusSeen.TryGetValue(key, out var was) ? was : 0);
                var am = _statusMeta.TryGetValue(key, out var meta) ? meta.AmId : 0;
                var cls = _statusMeta.TryGetValue(key, out var meta2) ? meta2.ClassId : 0;
                // Prefer the unit that owns this client (team / solo) so am_id is right when several units share the room.
                foreach (var unit in _queue)
                    if (unit.Room == room)
                        foreach (var h in unit.Humans)
                            if (ReferenceEquals(h, rc.Client) || h.NodeId == rc.Client.NodeId)
                            { am = AmOf(unit, h); if (ClassOf(unit) != 0) cls = ClassOf(unit); }
                _statusMeta[key] = (am, u.WorldName, cls);
                NoteSearchMatched(key, RoomTagOf(u));   // [2026-12-08 presence] a match ends the search hold
            }
        foreach (var rc in room.Clients)
            if (Unit.IsHuman(rc.Client) && !room.IsForeign(rc.Client)) _lastSideByNode[rc.Client.NodeId] = (room.RoomId, rc.GroupId, room.At);
        if (_lastSideByNode.Count > LastRoomMax)
            foreach (var k in _lastSideByNode.OrderBy(kv => kv.Value.At).Take(_lastSideByNode.Count - LastRoomMax).Select(kv => kv.Key).ToList())
                _lastSideByNode.Remove(k);
        if (PostMatchWindow <= 0) return;
        foreach (var n in u.NodeIds) _lastRoomByNode[n] = (room.RoomId, room.At);
        foreach (var ip in u.SourceByNode.Values) _lastRoomByIp[ip] = (room.RoomId, room.At);
        foreach (var c in u.Humans)
            if (!string.IsNullOrEmpty(c.GlobalIpaddress) && c.GlobalIpaddress != "0.0.0.0")
                _lastRoomByIp[NetDiag.Norm(c.GlobalIpaddress)] = (room.RoomId, room.At);
        Trim(_lastRoomByNode); Trim(_lastRoomByIp);
        static void Trim<TK>(Dictionary<TK, (uint Room, double At)> d) where TK : notnull
        {
            if (d.Count <= LastRoomMax) return;
            foreach (var k in d.OrderBy(kv => kv.Value.At).Take(d.Count - LastRoomMax).Select(kv => kv.Key).ToList()) d.Remove(k);
        }
    }

    /// <summary>
    /// post-match trace: the last room of this node (or, failing that, of this source IP) if it was made less than
    /// <see cref="PostMatchWindow"/> s ago, e.g. "room=7 +184s by=node". null = no recent match.
    /// </summary>
    public string? PostMatchContext(uint nodeId, string? sourceIp, double now)
    {
        if (PostMatchWindow <= 0) return null;
        lock (_gate)
        {
            string? by = null; (uint Room, double At) r = default;
            if (nodeId != 0 && _lastRoomByNode.TryGetValue(nodeId, out r)) by = "node";
            else if (!string.IsNullOrEmpty(sourceIp) && _lastRoomByIp.TryGetValue(NetDiag.Norm(sourceIp), out r)) by = "ip";
            if (by == null || now - r.At > PostMatchWindow || now < r.At) return null;
            return $"room={r.Room} +{now - r.At:0}s by={by}";
        }
    }

    /// <summary>
    /// PAIR-SEARCH: a short tag when this node is (or just was) a searching all-human duo, so unhandled or
    /// unusual MMS methods from that cabinet are logged even after it stops CheckMatching.
    /// </summary>
    public string? PairSearchContext(uint nodeId, double now)
    {
        if (!PairSearchLog && !HoldPairsWithoutCpu) return null;
        lock (_gate)
        {
            if (nodeId != 0 && _byNode.TryGetValue(nodeId, out var t) && IsLoneDuo(t))
                return $"waiting nodes=[{string.Join(",", t.NodeIds)}] waited={now - t.Created:0.#}s " +
                       $"polls={t.PairChecks} room={(t.Room == null ? "-" : t.Room.RoomId.ToString())}";
            if (nodeId != 0 && _recentPairSearch.TryGetValue(nodeId, out var e) &&
                now - e.At <= PairSearchRemember && now >= e.At)
                return $"ended {e.Detail}";
            return null;
        }
    }

    private bool WantPairSearchLog(Unit t) => (PairSearchLog || HoldPairsWithoutCpu) && IsLoneDuo(t);

    private void LogPairCheck(uint nodeId, double now, (ErrorCode Code, Room? Room, uint ApplyId) r)
    {
        Unit? t = null;
        lock (_gate)
        {
            if (!_byNode.TryGetValue(nodeId, out t) || !WantPairSearchLog(t))
            {
                // just cancelled / stale-dropped: the end line already ran
                if (t == null && _recentPairSearch.ContainsKey(nodeId) && (PairSearchLog || HoldPairsWithoutCpu))
                    Log?.Invoke($"PAIR-SEARCH check now={now:0.###} node={nodeId} answer={r.Code} room=" +
                                $"{r.Room?.RoomId.ToString() ?? "-"} (unit already ended)");
                return;
            }
            var since = t.LastPairCheck > 0 ? now - t.LastPairCheck : 0;
            t.PairChecks++;
            t.LastPairCheck = now;
            var past = now - t.Created >= PairTimerHintSeconds;
            var gap = t.PairChecks > 1 && since >= 8 ? $" poll-gap={since:0.#}s" : "";
            Log?.Invoke(PairSearchLine("check", t, now, PairCheckAnswer(r),
                extra: $"node={nodeId} apply={t.ApplyId} code={r.Code} since-last={since:0.#}s polls={t.PairChecks} " +
                       $"past-pair-timer={(past ? 1 : 0)} queue={_queue.Count(u => u.Room == null)}{gap}"));
        }
    }

    private static string PairCheckAnswer((ErrorCode Code, Room? Room, uint ApplyId) r)
    {
        if (r.Room != null) return PairAnswer(r.Room);
        if (r.Code == ErrorCode.MatchCanceled) return "CANCELED";
        if (r.Code != ErrorCode.Success) return r.Code.ToString();
        return "WAIT";
    }

    private static string PairAnswer(Room room)
    {
        var cpu = room.Clients.Count(c => !Unit.IsHuman(c.Client));
        return cpu > 0 ? $"CPU-ROOM room={room.RoomId} humans={room.Humans} cpu={cpu}"
                       : $"ROOM room={room.RoomId} humans={room.Humans}";
    }

    private static string PairSearchLine(string what, Unit t, double now, string answer, string? extra = null) =>
        $"PAIR-SEARCH {what} now={now:0.###} waited={now - t.Created:0.#}s world={t.WorldName} " +
        $"nodes=[{string.Join(",", t.NodeIds)}] apply={t.ApplyId} answer={answer}" +
        (string.IsNullOrEmpty(extra) ? "" : $" {extra}");


    /// <summary>True when quarantine is active (0 = off; default 180 s; negative = until a new node only).</summary>
    private bool QuarantineEnabled => PairCancelQuarantineSeconds != 0;

    private static string SerialOf(Client c) => c.PcbSerial ?? "";

    private bool IsQuarantined(uint node, string serial, double now)
    {
        if (!QuarantineEnabled || node == 0) return false;
        if (!_quarantine.TryGetValue((node, serial), out var q)) return false;
        if (PairCancelQuarantineSeconds > 0 && now - q.At >= PairCancelQuarantineSeconds) return false;
        return now >= q.At;
    }

    // [2026-12-07] a benched cab (repeat-failure bench) is held out exactly like a quarantined one: every matching path
    // (local rooms, CPU rooms, cross-world, federated offers) already skips quarantined units
    private bool IsQuarantinedUnit(Unit t, double now) =>
        (QuarantineEnabled && t.Room == null && t.Humans.Any(c => IsQuarantined(c.NodeId, SerialOf(c), now))) ||
        IsBenchedUnit(t, now);

    private string QuarantineUntilText(uint node, string serial, double now)
    {
        if (!_quarantine.TryGetValue((node, serial), out var q)) return "until=new-node";
        if (PairCancelQuarantineSeconds > 0)
        {
            var left = Math.Max(0, PairCancelQuarantineSeconds - (now - q.At));
            return $"until={left:0.#}s-or-new-node";
        }
        return "until=new-node";
    }

    /// <summary>CancelMatching of an all-human duo, plus stale / matching-timeout drops of one.</summary>
    private void MaybeQuarantineDroppedDuo(Unit t, double now, string? reason)
    {
        if (!QuarantineEnabled || t.Room != null || !IsLoneDuo(t)) return;
        var r = reason ?? "";
        if (!(r.StartsWith("cancelled", StringComparison.OrdinalIgnoreCase)
              || r.StartsWith("stopped polling", StringComparison.OrdinalIgnoreCase)
              || r.Contains("matching timeout", StringComparison.OrdinalIgnoreCase)))
            return;
        QuarantineDuo(t, now, r);
    }

    private void QuarantineDuo(Unit t, double now, string reason)
    {
        if (!QuarantineEnabled || t.Room != null || !IsLoneDuo(t)) return;
        foreach (var c in t.Humans)
        {
            var serial = SerialOf(c);
            t.SourceByNode.TryGetValue(c.NodeId, out var src);
            if (src == null)
                src = t.SourceByNode.Values.FirstOrDefault();
            var key = (c.NodeId, serial);
            if (_quarantine.ContainsKey(key) && IsQuarantined(c.NodeId, serial, now))
                continue;   // already held; do not reset the timer
            _quarantine[key] = (now, src, reason);
            Log?.Invoke($"QUARANTINE add node={c.NodeId} serial={serial} reason={reason} " +
                        $"seconds={(PairCancelQuarantineSeconds > 0 ? PairCancelQuarantineSeconds.ToString("0") : "until-new-node")}");
        }
        TrimQuarantine();
    }

    /// <summary>
    /// A new node id on a previously quarantined cabinet serial means IssueNodeId ran (clean restart).
    /// The old (node, serial) keys are released so this entry can be placed.
    /// </summary>
    private void ReleaseQuarantineIfNewNode(Unit t, double now)
    {
        if (!QuarantineEnabled) return;
        foreach (var c in t.Humans)
        {
            var serial = SerialOf(c);
            if (IsQuarantined(c.NodeId, serial, now)) continue;   // same dirty node: keep holding
            var stale = _quarantine.Where(kv => kv.Key.Serial == serial &&
                                                (PairCancelQuarantineSeconds <= 0 || now - kv.Value.At < PairCancelQuarantineSeconds))
                .Select(kv => kv.Key).ToList();
            if (stale.Count == 0) continue;
            var viaIssue = _siblings.ContainsKey(c.NodeId) || _siblings.Values.Any(ids => ids.Contains(c.NodeId));
            ClearQuarantineKeys(stale, now, viaIssue ? "IssueNodeId" : "new-node");
        }
    }

    private void ExpireQuarantine(double now)
    {
        if (PairCancelQuarantineSeconds <= 0) return;
        var expired = _quarantine.Where(kv => now - kv.Value.At >= PairCancelQuarantineSeconds)
            .Select(kv => kv.Key).ToList();
        if (expired.Count > 0) ClearQuarantineKeys(expired, now, "timeout");
    }

    private void ClearQuarantineKeys(List<(uint Node, string Serial)> keys, double now, string reason)
    {
        foreach (var k in keys)
        {
            if (!_quarantine.Remove(k)) continue;
            Log?.Invoke($"QUARANTINE clear node={k.Node} serial={k.Serial} reason={reason}");
        }
    }

    private void TrimQuarantine()
    {
        if (_quarantine.Count <= QuarantineMax) return;
        foreach (var k in _quarantine.OrderBy(kv => kv.Value.At).Take(_quarantine.Count - QuarantineMax / 2)
                     .Select(kv => kv.Key).ToList())
            _quarantine.Remove(k);
    }

    /// <summary>[exvs2-lobbies 2026-11-16] Totals for the public GET /status (no ids of any kind).</summary>
    public readonly record struct StatusCounts(int Online, int Searching, int InMatch, int Matches, int SearchingClassPartner = 0, int QualityFallbackRooms = 0);

    private static string StatusKey(Client c) =>
        (string.IsNullOrEmpty(c.PcbSerial) ? "node:" + c.NodeId : c.PcbSerial) + "|" + NetDiag.Norm(c.GlobalIpaddress);

    // ---- [2026-11-23 confirmed leaderboard] rooms this matchmaker made, for the result check (docs/FEDERATION-MATCHLOG.md) ----

    /// <summary>A room this matchmaker made (not a cross-server room): its human seats (team, am_id, node). CPU seats and
    /// other servers' cabinets are left out; am 0 = a human whose card id is unknown (it can never claim).</summary>
    public sealed record LocalRoomInfo(uint RoomId, uint World, string WorldName, string BootId, IReadOnlyList<(uint Team, uint Am, uint Node)> Humans);

    /// <summary>Called under the matchmaker lock right after a local battle room is made (must only queue). Null = off.</summary>
    public Action<LocalRoomInfo>? LocalRoomFormed { get; set; }

    private void EmitLocalRoom(Room room, IReadOnlyCollection<Unit> units, string worldName)
    {
        var cb = LocalRoomFormed;
        if (cb is null || IsFedRoomId(room.RoomId) || room.FedOffer != null) return;
        var humans = new List<(uint Team, uint Am, uint Node)>();
        foreach (var rc in room.Clients)
        {
            if (!Unit.IsHuman(rc.Client) || room.IsForeign(rc.Client)) continue;
            uint am = 0;
            foreach (var u in units) if (u.Clients.Any(c => c.NodeId == rc.Client.NodeId)) { am = AmOf(u, rc.Client); break; }
            humans.Add((rc.GroupId, am, rc.Client.NodeId));
        }
        try { cb(new LocalRoomInfo(room.RoomId, room.World, worldName, BootId, humans)); }
        catch (Exception e) when (e is not OutOfMemoryException) { Warn?.Invoke($"local room record not queued ({e.GetType().Name})"); }
    }

    private static uint AmOf(Unit t, Client c)
    {
        for (var i = 0; i < t.Clients.Count && i < t.Players.Count; i++)
            if (t.Clients[i].NodeId == c.NodeId) return t.Players[i].BanapassportAmId;
        return 0;
    }

    private static uint ClassOf(Unit t) => t.Ranked && t.Attr2 is > 0 and <= 4 ? (uint)t.Attr2 : 0;

    /// <summary>
    /// [exvs2-lobbies 2026-11-18] Cabinets currently searching or still counted in a match, for GET /players.
    /// Returns wire pilot ids and mode names for joining to presence; callers must not put those ids in a public reply.
    /// </summary>
    public IReadOnlyList<LiveCabinet> GetLiveCabinets(double now, double onlineWindow = 600, double inMatchWindow = 480)
    {
        lock (_gate)
        {
            Sweep(now);
            var searching = new Dictionary<string, LiveCabinet>();
            foreach (var u in _queue)
                if (u.Room == null)
                    foreach (var c in u.Humans)
                    {
                        searching[StatusKey(c)] = new LiveCabinet(AmOf(u, c), "searching", u.WorldName, ClassOf(u), RoomTagOf(u));
                        NoteSearchSeen(c, now, AmOf(u, c), u.WorldName, ClassOf(u), RoomTagOf(u));
                    }
            StatusPrune(now, new HashSet<string>(searching.Keys));
            foreach (var k in _statusInMatch.Where(kv => now - kv.Value.At > inMatchWindow).Select(kv => kv.Key).ToList())
                _statusInMatch.Remove(k);
            var list = new List<LiveCabinet>();
            foreach (var kv in searching) list.Add(kv.Value);
            foreach (var kv in _statusInMatch)
            {
                if (searching.ContainsKey(kv.Key)) continue;
                var meta = _statusMeta.TryGetValue(kv.Key, out var m) ? m : default;
                list.Add(new LiveCabinet(meta.AmId, "inMatch", meta.World ?? "", meta.ClassId, InMatchRoomTag(kv.Key), Relayed: UsesRelayNow(meta.AmId, now)));
            }
            AddHeldSearches(list, searching, now);   // [2026-12-08 presence]
            return list;
        }
    }

    /// <summary>
    /// [2026-11-20 status] Who /status and /players count, from the card servers' presence: true = the pilot's card is in
    /// (fresh presence), false = its card server reported it and then stopped (card out / Client closed), null = never
    /// reported (old card server: the time windows alone decide). Set by Program from PlayerPresenceStore.CardIn.
    /// </summary>
    public Func<uint, double, bool?>? CardIn { get; set; }

    /// <summary>[2026-11-20 status] When the pilot's card server last reported a finished online match (its result was
    /// saved): an in-match entry older than that is over. Null = unknown (old Client): InMatchWindowSeconds decides.</summary>
    public Func<uint, double?>? MatchEndedAt { get; set; }

    /// <summary>
    /// [2026-11-23 result-fixes] An in-match seat with no wire pilot id (a nameless leftover) is cleared after this
    /// many seconds. Fresh nameless mid-match rows are kept. 0 = only InMatchWindowSeconds / MatchEndedAt decide.
    /// </summary>
    public double InMatchNoPresenceGrace { get; set; } = 90;

    /// <summary>Call under _gate. [2026-11-20 status] A search that ended without a room (cancelled, timed out, stale)
    /// stops counting the cabinet as online at once, unless it is still searching in another unit; it used to stay
    /// "online" for the whole OnlineWindowSeconds (10 min).</summary>
    private void StatusSearchEnded(Unit t)
    {
        foreach (var c in t.Humans)
        {
            var key = StatusKey(c);
            if (_statusInMatch.ContainsKey(key)) continue;
            var still = false;
            foreach (var u in _queue)
                if (!ReferenceEquals(u, t) && u.Humans.Any(h => StatusKey(h) == key)) { still = true; break; }
            if (!still) _statusSeen.Remove(key);
        }
    }

    /// <summary>Call under _gate. [2026-11-20 status] Forget cabinets whose card the card server says is out, and the
    /// (cancelled rooms are cleared where they are cancelled).</summary>
    private void ClearInMatchRoom(uint roomId, double seenAt)
    {
        foreach (var k in _statusInMatch.Where(kv => kv.Value.Room == roomId).Select(kv => kv.Key).ToList())
        {
            _statusInMatch.Remove(k);
            _statusSeen[k] = Math.Max(seenAt, _statusSeen.TryGetValue(k, out var s0) ? s0 : 0);
        }
    }

    private void StatusPrune(double now, HashSet<string> searching)
    {
        // [2026-11-23 result-fixes] if any cab in a room has a reported result, clear every in-match seat in that
        // room (a remapped tag-team partner never talks to the team-home server, so its nameless seat used to linger)
        if (MatchEndedAt is not null)
        {
            var endedRooms = new Dictionary<uint, double>();
            foreach (var kv in _statusInMatch)
            {
                if (searching.Contains(kv.Key)) continue;
                var am = _statusMeta.TryGetValue(kv.Key, out var m) ? m.AmId : 0;
                if (am == 0) continue;
                double? ended;
                try { ended = MatchEndedAt(am); } catch (Exception) { ended = null; }
                if (ended is double e && e > kv.Value.At)
                    endedRooms[kv.Value.Room] = endedRooms.TryGetValue(kv.Value.Room, out var was) ? Math.Max(was, e) : e;
            }
            foreach (var (room, at) in endedRooms) ClearInMatchRoom(room, at);
        }

        if (CardIn is not null)
        {
            foreach (var k in _statusSeen.Keys.Concat(_statusInMatch.Keys).Distinct().ToList())
            {
                if (searching.Contains(k)) continue;
                var am = _statusMeta.TryGetValue(k, out var m) ? m.AmId : 0;
                if (am == 0) continue;
                bool? cardIn;
                try { cardIn = CardIn(am, now); } catch (Exception) { cardIn = null; }
                if (cardIn == false) { _statusSeen.Remove(k); _statusInMatch.Remove(k); }
            }
        }

        // nameless leftover (no wire pilot id) after a grace; mid-match fresh nameless rows stay
        if (InMatchNoPresenceGrace > 0)
        {
            foreach (var k in _statusInMatch.Where(kv =>
                         !searching.Contains(kv.Key)
                         && now - kv.Value.At >= InMatchNoPresenceGrace
                         && (!_statusMeta.TryGetValue(kv.Key, out var m) || m.AmId == 0))
                         .Select(kv => kv.Key).ToList())
                _statusInMatch.Remove(k);
        }
    }

    /// <summary>Call under _gate. A search (EntryMatching) ends the cabinet's previous match.</summary>
    private void StatusContact(Client c, double now, bool searching, uint amId = 0, string? world = null, uint classId = 0)
    {
        var key = StatusKey(c);
        _statusSeen[key] = now;
        if (searching) _statusInMatch.Remove(key);
        var prev = _statusMeta.TryGetValue(key, out var was) ? was : default;
        _statusMeta[key] = (
            amId != 0 ? amId : prev.AmId,
            !string.IsNullOrEmpty(world) ? world : prev.World ?? "",
            classId != 0 ? classId : prev.ClassId);
        if (_statusSeen.Count > StatusTrackMax)
            foreach (var k in _statusSeen.OrderBy(kv => kv.Value).Take(_statusSeen.Count - StatusTrackMax / 2)
                         .Select(kv => kv.Key).ToList())
                _statusSeen.Remove(k);
        if (_statusInMatch.Count > StatusTrackMax)
            foreach (var k in _statusInMatch.OrderBy(kv => kv.Value.At).Take(_statusInMatch.Count - StatusTrackMax / 2)
                         .Select(kv => kv.Key).ToList())
                _statusInMatch.Remove(k);
        foreach (var k in _statusMeta.Keys.Where(k => !_statusSeen.ContainsKey(k) && !_statusInMatch.ContainsKey(k)).ToList())
            _statusMeta.Remove(k);
    }

    /// <summary>
    /// [exvs2-lobbies 2026-11-16] Cabinet totals for GET /status. Searching = human cabinets in the queue right now;
    /// in match = cabinets placed in a room within <paramref name="inMatchWindow"/> seconds that have not searched
    /// again; online = cabinets that searched, polled or were matched within <paramref name="onlineWindow"/> seconds
    /// (plus the two above). Matches = rooms with at least one cabinet still counted in match.
    /// SearchingClassPartner = human cabinets in the Class (ranked) partner-recruit queue (world 22, in-game Find a
    /// partner in Class match); they are also in Searching. Estimates: a cabinet in menus or practice does not talk
    /// to the matchmaker.
    /// </summary>
    public StatusCounts GetStatusCounts(double now, double onlineWindow = 600, double inMatchWindow = 480)
    {
        lock (_gate)
        {
            Sweep(now);
            var searching = new HashSet<string>();
            var classPartner = 0;
            foreach (var u in _queue)
                if (u.Room == null)
                    foreach (var c in u.Humans)
                    {
                        searching.Add(StatusKey(c));
                        if (u.World == RankedRecruitWorld) classPartner++;
                    }
            StatusPrune(now, searching);
            foreach (var k in _statusInMatch.Where(kv => now - kv.Value.At > inMatchWindow).Select(kv => kv.Key).ToList())
                _statusInMatch.Remove(k);
            foreach (var k in _statusSeen.Where(kv => now - kv.Value > Math.Max(onlineWindow, inMatchWindow)).Select(kv => kv.Key).ToList())
                _statusSeen.Remove(k);
            foreach (var k in _statusMeta.Keys.Where(k => !_statusSeen.ContainsKey(k) && !_statusInMatch.ContainsKey(k)).ToList())
                _statusMeta.Remove(k);
            var inMatch = _statusInMatch.Where(kv => !searching.Contains(kv.Key)).ToList();
            var online = new HashSet<string>(searching);
            foreach (var kv in _statusSeen)
                if (now - kv.Value <= onlineWindow) online.Add(kv.Key);
            foreach (var kv in inMatch) online.Add(kv.Key);
            return new StatusCounts(online.Count, searching.Count, inMatch.Count, inMatch.Select(kv => kv.Value.Room).Distinct().Count(), classPartner, QualityFallbackRooms);
        }
    }

    /// <summary>Remove a unit. With <paramref name="now"/>, its other human nodes (e.g. the partner of a
    /// fixed pair) get MATCH_CANCELED on their next poll instead of ERR_MATCH_NOENTRY.</summary>
    private void Drop(Unit t, double? now = null, uint? except = null, string? reason = null)
    {
        _pairTransports.Remove(t);
        DiagDrop(t, now ?? t.LastSeen, reason);
        if (now != null) MaybeQuarantineDroppedDuo(t, now.Value, reason);
        if (reason != null && t.Room == null) StatusSearchEnded(t);
        if (reason != null) Log?.Invoke($"drop nodes=[{string.Join(",", t.NodeIds)}] reason={reason}");
        if (reason != null) EvQueueStop(t, now, reason);
        if (WantPairSearchLog(t))
        {
            var at = now ?? t.LastSeen;
            var last = t.LastPairCheck > 0 ? at - t.LastPairCheck : at - t.LastSeen;
            var detail = $"nodes=[{string.Join(",", t.NodeIds)}] reason={reason ?? "dropped"} " +
                         $"waited={at - t.Created:0.#}s last-poll={last:0.#}s-ago polls={t.PairChecks}" +
                         (t.Room != null ? $" room={t.Room.RoomId}" : "");
            Log?.Invoke($"PAIR-SEARCH end now={at:0.###} {detail}");
            foreach (var n in t.NodeIds)
                _recentPairSearch[n] = (detail, at);
            if (_recentPairSearch.Count > 4096)
                foreach (var k in _recentPairSearch.OrderBy(kv => kv.Value.At).Take(_recentPairSearch.Count - 2048)
                             .Select(kv => kv.Key).ToList())
                    _recentPairSearch.Remove(k);
        }
        if (now != null)
            foreach (var n in t.NodeIds)
                if (n != except && _byNode.TryGetValue(n, out var u) && ReferenceEquals(u, t)) _ended[n] = now.Value;
        _queue.Remove(t);
        foreach (var k in _byNode.Where(kv => ReferenceEquals(kv.Value, t)).Select(kv => kv.Key).ToList())
            _byNode.Remove(k);
    }

    private void Sweep(double now)
    {
        RetryPrune(now);
        PairTransportPrune(now);
        if (FedEnabled) FedSweep(now);
        ExpireQuarantine(now);
        ExpireBench(now);   // [2026-12-07 repeat-failure bench]
        SweepRooms(now);
        NoShowCheck(now);   // [2026-12-10 no-show seat]
        CurSweep(now);
        EvSweep(now);
        foreach (var t in _byNode.Values.Distinct().ToList())
        {
            // load test 2026-11-13: was LastSeen > StaleAfter + Timeout, so a cabinet that stopped polling stayed
            // matchable for ~170 s and was put into rooms as a ghost.
            // disconnect test 2026-11-13: staleness per cabinet. With one LastSeen per unit, the partner's polls
            // kept a pair whose leader had vanished (or vice versa) matchable -> ghost in the room.
            if (t.Room == null && !InTeamUpCancelGrace(t, now) && !InPracticeBattle(t) &&
                (now - t.LastSeen > StaleAfter || t.SeenByNode.Values.Any(s => now - s > StaleAfter)))
                Drop(t, now, reason: "stopped polling (stale)");
            else if (t.Room != null && now - t.Room.At > MatchedKeep) Drop(t);
        }
        foreach (var n in _ended.Where(kv => now - kv.Value > EndedKeep).Select(kv => kv.Key).ToList())
            _ended.Remove(n);
    }
}
