namespace ServerInfinite.Models.Config;

/// <summary>
/// [exvs2-lobbies / EXPERIMENTAL, untested with the real game]
/// Online (WAN) matchmaking settings. The cabinet only starts online matching (STUN + IssueNodeId)
/// when RegisterPcb returns an SRV_STUN entry, and it uses the SRV_MATCH "uri" verbatim as the full
/// MMS URL (the port field is ignored). The cabinet itself must use battleMode 0 in testmode_pcb.json.
/// </summary>
public class OnlineMatchingConfigurations
{
    /// <summary>When false, RegisterPcb behaves like upstream (SRV_MATCH only, no STUN).</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Full MMS URL sent to the cabinet, e.g. "http://192.168.1.105:28080/match".
    /// Empty = "http://{host the cabinet used to reach this server}/match" (the built-in MMS).
    /// Point it at server-sketch/python/mms_server.py (e.g. "http://host:5000/mms") to use the external one.
    /// </summary>
    public string MatchUrl { get; set; } = "";

    /// <summary>STUN host (an IP literal is safest). Empty = the host part of the request's Host header.</summary>
    public string StunHost { get; set; } = "";
    public uint StunPort { get; set; } = 3478;
    /// <summary>Run a STUN server inside this process (UDP BuiltinStunPort + BuiltinStunAltPort) instead of coturn.
    /// Set StunHost to this host's address as cabinets reach it (an IP literal).</summary>
    public bool BuiltinStun { get; set; } = false;
    /// <summary>0 = same as StunPort.</summary>
    public uint BuiltinStunPort { get; set; } = 0;
    /// <summary>Alternate port for RFC 5780 tests (0 = port + 1).</summary>
    public uint BuiltinStunAltPort { get; set; } = 0;
    /// <summary>Optional second local IP for full RFC 5780 change-IP tests ("" = single-IP mode).</summary>
    public string BuiltinStunAltIp { get; set; } = "";
    /// <summary>[2026-11-27 security] Built-in STUN answers at most this many requests per minute per source IP
    /// (0 = no limit). A cabinet's NAT test sends a handful; the limit stops the server being used as a reflector.</summary>
    public int BuiltinStunPerIpPerMinute { get; set; } = 600;
    /// <summary>[2026-11-27 security] Requests a source IP may send at once before the per-minute rate applies.</summary>
    public int BuiltinStunBurst { get; set; } = 40;
    /// <summary>[2026-11-27 security] Replies per second for all sources together (0 = no limit).</summary>
    public int BuiltinStunGlobalPerSecond { get; set; } = 3000;
    /// <summary>[2026-11-27 security] Ignore requests from source ports below this (0 = answer every port). Well-known
    /// ports are where reflection attacks aim; cabinets behind NAT use high ports.</summary>
    public int BuiltinStunMinSourcePort { get; set; } = 1024;
    /// <summary>Only used if the STUN server answers 401/438 (long-term credentials).</summary>
    public string StunUser { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] // keep it out of the startup config log
    public string StunPass { get; set; } = "";

    /// <summary>Seconds between CheckMatching polls (EntryMatching.poling_interval).</summary>
    public uint PollingIntervalSeconds { get; set; } = 3;
    /// <summary>
    /// Seconds to wait for a full 2v2 before a short-handed (1v1 / 2v1) room may form.
    /// Rolling (default, see FillTimerMode): measured from the most recent compatible joiner.
    /// FromFirst: measured from the oldest waiter (pre-v8 behaviour).
    /// </summary>
    public double FillAfterSeconds { get; set; } = 15;
    /// <summary>
    /// "Rolling" (default): the FillAfterSeconds timer restarts each time a new compatible searcher
    /// joins the queue, so late cabinets can still land in the same room. "FromFirst": the timer is
    /// measured from the oldest waiter (pre-v8 behaviour).
    /// </summary>
    public string FillTimerMode { get; set; } = "Rolling";
    /// <summary>
    /// Hard cap, in seconds, measured from the first searcher in the compatible pool, after which a
    /// short-handed room may start even if joiners keep resetting the rolling timer. 0 = no cap.
    /// </summary>
    public double MaxFillWaitSeconds { get; set; } = 90;
    /// <summary>
    /// In-store match (worlds 15/16) only: FillAfterSeconds override (0 = same as FillAfterSeconds).
    /// Cabinets in one shop are usually carded in one after another, so wait longer for a full 2v2.
    /// </summary>
    public double InStoreFillAfterSeconds { get; set; } = 60;
    /// <summary>In-store match only: MaxFillWaitSeconds override (0 = same as MaxFillWaitSeconds).</summary>
    public double InStoreMaxFillWaitSeconds { get; set; } = 120;
    /// <summary>
    /// no-CPU 1v1: comma-separated worlds played as a real 1on1 (2-client room, group 0 vs group 1, matched as soon
    /// as two compatible solos search, no CPU seats). Default "20" = Fes 1on1. "" = off.
    /// </summary>
    public string OneOnOneWorlds { get; set; } = "20";
    /// <summary>Allow short-handed rooms at all (false = only full 4-slot rooms).</summary>
    public bool AllowPartialRooms { get; set; } = true;
    /// <summary>Short-handed rooms: list a CPU stand-in client ("N", PCB00000NPC, the cabinet's 2nd node id, same
    /// group) for every empty seat, so each seat is owned by a cabinet. Experimental, off by default: tested
    /// 2026-11-13, it did not fix the results-screen hang.</summary>
    public bool CpuStandInSeats { get; set; } = false;
    /// <summary>results-hang fix #1 (analysis/results-hang-fixes.md section 4.1), EXPERIMENTAL, off by default.
    /// When a short-handed room would have exactly two humans (two solos, or a 2-human team waiting alone), the two
    /// humans become teammates (group 0) against two CPU stand-ins (group 1, each on one human's 2nd node id) instead
    /// of opponents with a CPU partner each. Uses FillAfterSeconds + AllowPartialRooms. Untested with the real game:
    /// whether the game accepts a side with no human is unknown.</summary>
    public bool HumansTeamVsCpu { get; set; } = false;
    /// <summary>2026-11-15: a 2-human Teamplay entry still alone after the fill timer (FillAfterSeconds rolling,
    /// capped by MaxFillWaitSeconds) gets a room by itself (both clients group 0); the game adds CPU opponents.
    /// Needs AllowPartialRooms. Off by default.</summary>
    public bool LoneTeamVsCpu { get; set; } = false;
    /// <summary>2026-11-15 results-hang fix, default ON: a cabinet whose partner is a CPU hangs on the results screen,
    /// so 2v2-rule worlds only ever form full 4-human rooms (4 solos, duo + 2 solos, duo + duo). No 1v1 / 2v1 / duo-vs-solo
    /// rooms after the fill timer; those players keep waiting until 4 humans gather or their own matching timeout.
    /// Overrides AllowPartialRooms, CpuStandInSeats, HumansTeamVsCpu and LoneTeamVsCpu for those worlds. Fes 1on1
    /// (OneOnOneWorlds) and pair worlds are unchanged. false = pre-v11 behaviour.</summary>
    public bool NoCpuPartner { get; set; } = true;
    /// <summary>continue-pair fix 2026-11-15: what happens to two teammates the game auto-continues as a pair after the
    /// results screen when no 4-human room can form (with NoCpuPartner they used to wait, the cabinet cancelled itself
    /// at ~30 s and both cabinets went black). "Cancel" = MATCH_CANCELED after ContinuePairSeconds;
    /// "VsCpu" (default) = the pair plays a room against two CPU stand-ins; "Off" = old behaviour.</summary>
    public string ContinuePairMode { get; set; } = "VsCpu";
    /// <summary>Seconds a continuing pair waits for a 4-human room first (keep below the cabinet's ~30 s give-up).</summary>
    public double ContinuePairSeconds { get; set; } = 18;
    /// <summary>"AnyDuo" (default) = every lone all-human 2-slot team entry (results-screen team-ups of former
    /// opponents, friends, duos picked on TEAM SELECT); "Teammates" = only teammates of a recent room.
    /// Shipped default 18 s (the original ContinuePair value): under the cabinet's ~30 s pair-search give-up, so a
    /// CPU room is sent before the partner-lost prompt. 30 s races that in-game timer and can black-screen the pair.
    /// 12 s was tried later for more margin before the second CheckMatching poll (~3 s, then every ~15 s).</summary>
    public string ContinuePairScope { get; set; } = "AnyDuo";
    /// <summary>A pair re-entering right after its own humans-vs-CPU room (the ContinuePair CPU match) gets its CPU room
    /// after this many seconds instead of ContinuePairSeconds (class test 2026-11-16 1:30 AM PT: after losing to the
    /// CPUs the cab gave up at 11.7 s and showed the "continue with a CPU partner?" prompt). 2 = on the leader's first
    /// poll (~3 s). Negative = off (use ContinuePairSeconds).</summary>
    public double ContinuePairAfterCpuSeconds { get; set; } = 2;
    /// <summary>With NoCpuPartner: seconds before a 2v2 entry with a CPU partner ("N"), which is never placed, gets
    /// MATCH_CANCELED instead of waiting for the cabinet's own 150 s timeout. 0 = off.</summary>
    public double CpuPartnerCancelSeconds { get; set; } = 5;
    /// <summary>With NoCpuPartner: a team entry that already has a CPU partner (the game's own choice, e.g. "No" on
    /// the partner-lost popup) may be placed in a full room against two humans. true (default) also turns the fast
    /// cancel off; false = never placed (4d855a6 behaviour).</summary>
    public bool PlaceCpuPartnerTeams { get; set; } = true;
    /// <summary>With NoCpuPartner: when the only two humans searching are two solos and both have waited this many
    /// seconds, team them against two CPU stand-ins (the battle ran 2026-11-15 01:23 PT, but see remarks) instead of holding
    /// them until the 150 s timeout. A 4-human room always wins. 0 = off.</summary>
    /// <remarks>2026-11-15 OFF by default: every two-solos-vs-CPU room so far left the cabinets stuck (01:23 PT local test:
    /// results saved 01:26:22, then no request from either cab; class 15:39:28 room 3: no result at all; mix 15:54:03
    /// room 7: results 15:57:02, then silence on both cabs), while a continued duo vs CPU always carried on (22:36,
    /// 22:43, 15:38, 15:48). With it off, the solos simply hold and the CPU-room players regroup with them (15:51:17).</remarks>
    public double SoloPairVsCpuSeconds { get; set; } = 0;
    /// <summary>SoloPairVsCpu regroup guard: while one of the two solos' last room was a 4-human room whose other
    /// players have not searched again, wait until the earlier solo has searched this long (losers return ~50-60 s after
    /// the winners, 15:53:51 -> 15:54:39/48 PT). 0 = no guard.</summary>
    public double SoloPairRegroupSeconds { get; set; } = 75;
    /// <summary>SoloPairVsCpu: while a humans-vs-CPU room of the same world started less than this many seconds ago, the
    /// two solos wait for its players instead, so all four get a 4-human room. 22:3x retest: winners of a CPU room come back
    /// as a duo ~130 s after its start, losers come back as solos after an automatic card re-read ~235-250 s after it (22:36:08 -> 22:40:02 /
    /// 22:40:14Z), hence 270. The solos' own 150 s timeout just re-enters them. 0 = never wait.</summary>
    public double SoloPairReturnWaitSeconds { get; set; } = 270;
    /// <summary>EXPERIMENTAL, untested with the game: a lone 2-human team in class-team (14) / free-team (19) and exactly
    /// two human solos waiting in class-solo (13) / free-solo (18) get one 4-human room (team vs the two solos), so a
    /// winning duo that continued as a team can meet the two losers who came back solo. false = never.</summary>
    public bool CrossWorldTeamRooms { get; set; } = false;
    /// <summary>
    /// Official-cabinet test: never answer a searching all-human duo (including a continued pair) with a CPU room;
    /// keep them queued until real players arrive. Off by default. When on, overrides ContinuePairMode=VsCpu / Cancel
    /// for those duos (4-human rooms still form immediately).
    /// </summary>
    public bool PairNeverCpu { get; set; } = false;
    /// <summary>0 = same as PairNeverCpu (no CPU fallback for a searching duo). Negative (default -1) = unchanged.</summary>
    public double PairCpuFallbackSeconds { get; set; } = -1;
    /// <summary>
    /// After a pair forms: never fill a CPU stand-in room; keep the duo queued (cabinets can sit in waiting practice
    /// with only the teammate) until a human team arrives. Off by default. When on, overrides ContinuePairMode=VsCpu /
    /// Cancel and ignores PairHoldMaxSeconds. 4-human rooms from leftover Find-a-Partner pairs wait
    /// PairPracticeDwellSeconds before they form (default 30). Direct Team Up searches with no prior 2-player
    /// room still form a 4-human room immediately. Solos are never placed with the pair. CrossWorldTeamRooms is
    /// unchanged (keep false). The game's ~28 s pair timer can still end in partner-lost and a black screen
    /// until a hook keeps waiting practice alive.
    /// </summary>
    public bool PairPracticeSearch { get; set; } = false;
    /// <summary>
    /// With PairPracticeSearch: hold a 4-human class-team room for leftover Find-a-Partner pairs until each
    /// pair has had this many seconds of leftover practice, measured from the 2-player room fetch (else the
    /// 2-player room start). CheckMatching answers WAIT until then. Default 30. 0 = form the 4-human room
    /// as soon as two leftover pairs are queued (2026-11-26 10:37 PT: both pairs re-entered at 14 s while
    /// practice was still loading, only the leaders received the match, then a replacement room was created
    /// and every cab hit partner-lost / a black screen). The same window rejects a class-team re-entry out
    /// of a 4-human room that is still loading (the pair stays in that room; no replacement is created).
    /// Ended rooms are never returned from EntryMatching or CheckMatching. Direct Team Up searches are
    /// unchanged. Pairs never face solos and never get CPU fill. CrossWorldTeamRooms stays false.
    /// </summary>
    public double PairPracticeDwellSeconds { get; set; } = 30;
    /// <summary>
    /// Off by default. In the room list sent to a cabinet, every other player behind the same public IP gets their LAN
    /// ip:port in the public-address fields. Players behind other public IPs are unchanged, and normal matches dial the
    /// same address as before. Lets a results-screen Team Up pair behind one router (no NAT loopback) reach each other
    /// in the waiting practice.
    /// </summary>
    public bool SamePublicIpUseLan { get; set; } = false;
    /// <summary>
    /// Mix / free-mixed shuffle (worlds 23 / 25): never form a short 2-human room, even if NoCpuPartner is off.
    /// Waiting 1v1 groups stay queued and merge into one 4-human 2v2 when another group arrives. Once a 2-human
    /// room has been answered the game starts 1+CPU vs 1+CPU, which cannot be merged and hangs on results
    /// (hang-0034 / 0057 / 0114). Default true. Fes 1on1 (world 20) is unchanged. CrossWorldTeamRooms stays false.
    /// </summary>
    public bool ShuffleHoldForMerge { get; set; } = true;
    /// <summary>
    /// Class Match (worlds 13 / 14): when queues are thin, let a searcher that has waited ClassMergeAfterSeconds
    /// without a same-class room meet the adjacent class, widening one class per ClassMergeWidenSeconds up to
    /// ClassMergeMaxDistance. Same-class rooms are always preferred; solo and team entries never mix; the level band
    /// still applies. Off by default. CrossWorldTeamRooms stays false.
    /// </summary>
    public bool ClassMergeWhenThin { get; set; } = false;
    /// <summary>Seconds before the adjacent class is allowed (default 20).</summary>
    public double ClassMergeAfterSeconds { get; set; } = 20;
    /// <summary>Seconds per extra class of distance after the first (default 30; 0 = straight to the max).</summary>
    public double ClassMergeWidenSeconds { get; set; } = 30;
    /// <summary>Largest class distance merged (default 1 = adjacent only; 0 = off).</summary>
    public int ClassMergeMaxDistance { get; set; } = 1;
    /// <summary>
    /// With PairNeverCpu (or PairCpuFallbackSeconds 0): a lone all-human duo that has no 4-human room after this many
    /// seconds gets the team vs 2 CPU stand-ins room instead of being held. Holding longer ends in the game's
    /// partner-lost popup and a black screen (~28 s, 4-cab test 2026-11-23 12:10 PT). Default 20. 0 = hold until
    /// the cabinet's own timeout (old experiment). Never puts a solo with the pair.
    /// </summary>
    public double PairHoldMaxSeconds { get; set; } = 20;
    /// <summary>Log every pair Entry / Check / Cancel / drop (PAIR-SEARCH). Auto-on when PairNeverCpu is true or
    /// PairCpuFallbackSeconds is 0.</summary>
    public bool PairSearchLog { get; set; } = false;
    /// <summary>
    /// After CancelMatching (or a stale / timeout drop) of an all-human duo, keep those node ids + cabinet
    /// serials out of human rooms until the cab enters with a new node id (IssueNodeId after a clean restart)
    /// or this many seconds have passed. Default 180. 0 = off. Negative = no time expiry (new node only).
    /// A quarantined re-entry is answered WAIT (Success, no room) so it keeps polling and is never placed
    /// with others; its own matching timeout still ends the search with MATCH_CANCELED.
    /// </summary>
    public double PairCancelQuarantineSeconds { get; set; } = 180;
    /// <summary>
    /// When a results-screen Team Up pair (an all-human 2-slot team entry) sends CancelMatching within
    /// this many seconds of the start of its search, keep the pair queued and treat a re-entry of the
    /// same pair during the following grace (also this many seconds) as a resume of that search.
    /// Default 30. 0 = off. A cancel after the window, a stale or timeout drop after the grace, or a
    /// real disconnect still ends the search. Never fills the pair with CPU and never places it with
    /// solos. Does not write match results.
    /// </summary>
    public double TeamUpCancelGraceSeconds { get; set; } = 30;
    /// <summary>
    /// Deprecated 2-client WAIT list (no room_id). Default false. The 2026-11-26 7:00 PT test showed
    /// this is treated as "match found" (the leader stops polling) but is not played, so the pair goes
    /// stale. Leave this off. See <see cref="TeamUpWaitPracticeCpuBattle"/>.
    /// </summary>
    public bool TeamUpWaitPracticeRoster { get; set; } = false;
    /// <summary>
    /// Default false. On CheckMatching WAIT for a results-screen Team Up pair (an all-human 2-slot
    /// team), send the humans-vs-CPU practice shape: practice room_id + apply_id, two humans in
    /// group 0, two CPU stand-ins in group 1. The pair stays queued; practice room ids never write
    /// match, stats, or leaderboard entries. Same-shop humans get LAN addresses. Federated
    /// split-home pairs get the same room id and list on both homes. Solo WAIT is unchanged.
    /// Never places the pair with solos. Does not use the ranked ContinuePair VsCpu path.
    /// CrossWorldTeamRooms is unchanged (keep false).
    /// </summary>
    public bool TeamUpWaitPracticeCpuBattle { get; set; } = false;
    /// <summary>rematch cooldown 2026-11-16 (21-01 on LA, rooms 13 and 19 were exact rematches of rooms 12 and 18, same four
    /// node ids, 46 s / 27 s after the results): two cabinet nodes that were in the same room (their last room) are not put
    /// in a room together again until this many seconds after that room's first re-entry (the first EntryMatching of any of
    /// its nodes after it, ~27 s after the results; the failures formed 0 s / 20 s after it, pure-solo rematches that
    /// played 45-51 s after it). Only a humans-vs-humans earlier room counts (not a CPU / lone-team / pair room), and only
    /// rooms made of solo entries are held (both failures were 4 solos); a room with a team entry
    /// (continued duo regrouping, after-CPU duo, cross-world) forms as before, and pair worlds are exempt. Other players
    /// are matched as usual meanwhile; once the cooldown has passed the same group may meet again. 0 = off.</summary>
    public double RematchCooldownSeconds { get; set; } = 30;
    /// <summary>Log ROOM-END (one line per cabinet node: re-entry / cancel / timeout, seconds since the match and when it
    /// first fetched the room) and ROOM-SUMMARY (once every node of the room is accounted for). Logging only.</summary>
    public bool LogRoomEnd { get; set; } = true;
    /// <summary>ROOM-END: a node with no re-entry or cancel this many seconds after its match is logged as timeout.</summary>
    public double RoomEndTimeoutSeconds { get; set; } = 900;
    /// <summary>[2026-12-07 repeat-failure bench] A room that a cab leaves (re-entry) this many seconds or fewer after the match
    /// counts as a failed room (the load phase never finished). 4-human rooms that play last minutes; the failures seen on
    /// Taipei ended 33-45 s after the match. Also the cut-off for the ROOM-FAIL line. 0 = off.</summary>
    public double RoomFailSeconds { get; set; } = 60;
    /// <summary>[2026-12-07 repeat-failure bench] Seconds a cab that keeps breaking rooms is held out of matching (it stays in
    /// waiting practice, no error in the game, no CPU fill; a paired team waits with it). 0 = off. Default 15 (user choice,
    /// 2026-12-09; it was 600): players want to be in and out of matches fast, and with the relay catching most connection
    /// failures the hold should rarely apply. The hold starts when the failed room is judged (the cabs' re-entry), so the other
    /// players get those 15 s to be matched with each other. When it ends the cab's run is reset, so a still-broken cab needs
    /// <see cref="BenchStrikes"/> new failed rooms before it is held again. [2026-12-11] A cab benched again is held longer each
    /// time (see <see cref="BenchMaxSeconds"/>).</summary>
    public double BenchSeconds { get; set; } = 15;
    /// <summary>[2026-12-11 bench steps] Longest hold for a cab that is benched again and again: the 1st bench is
    /// <see cref="BenchSeconds"/>, the 2nd twice that, the 3rd and later four times that, never more than this (15 s, 30 s, 60 s,
    /// 60 s ... with the defaults). The steps start over when the cab plays a room through or after <see cref="BenchWindowSeconds"/>
    /// without a failed room. Set it to <see cref="BenchSeconds"/> for the same hold every time. Taipei, Dec 11: one cab was
    /// benched 24 times for 15 s and was in 76 failed rooms in about 3 hours.</summary>
    public double BenchMaxSeconds { get; set; } = 60;
    /// <summary>[2026-12-07 repeat-failure bench] Failed rooms in a row (see <see cref="RoomFailSeconds"/>) before a cab can be
    /// benched. Only the cab that is clearly the common factor is benched: the other members of a broken room are not.</summary>
    public int BenchStrikes { get; set; } = 3;
    /// <summary>[2026-12-07 repeat-failure bench] A cab's run of failed rooms is forgotten when its last failure is older than
    /// this many seconds. A room it plays through (longer than <see cref="RoomFailSeconds"/>) also ends its run.</summary>
    public double BenchWindowSeconds { get; set; } = 1800;
    /// <summary>[2026-12-08 remote bench] Also hold another server's cab out of cross-server offers made here when it is clearly
    /// the common factor of failed cross-server rooms hosted here (same strikes and hold time as the bench; its own server
    /// keeps it searching). Needs <see cref="BenchSeconds"/> &gt; 0.</summary>
    public bool BenchRemoteCabs { get; set; } = true;
    /// <summary>[2026-12-08 dead-room release] A cross-server room is let go (its cabs search normally) once every local cab has
    /// searched again this many times while it was still loading, instead of being kept for the whole ~30 s. Taipei, Dec 8:
    /// rooms whose cabs searched again 1-2 times usually still played and every room with 4 failed; of the rooms with 3, 1
    /// played and 3 failed. The user chose 3 on Dec 8. 0 = off.</summary>
    public int CrossRoomReleaseReentries { get; set; } = 3;
    /// <summary>[2026-12-10 cross-server rooms] Count a failed room for the repeat-failure bench, the remote bench and the failed
    /// cross-server rematch cooldown even when its traffic went through the relay (the blame rules are unchanged: only the clear
    /// common factor of several failed rooms is held). Off = the Dec 9 behavior, where a relayed seat's quick re-entry was not
    /// counted at all; with the relay on for every room that turned the bench and the cooldown off on servers that host
    /// cross-server rooms.</summary>
    public bool BenchCountsRelayedRooms { get; set; } = true;
    /// <summary>[2026-12-09 fast room fail] A solo cab that fetched a loading local 4-human room and then searches again is not
    /// handed that room again: the room is let go and the cab searches normally. Team re-entries keep the room.</summary>
    public bool ReleaseRoomOnReentry { get; set; } = true;
    /// <summary>[2026-12-09 fast room fail] Act on the hooks' "can't hear this seat" reports sent through the relay before the
    /// battle: the room is dropped at once. Needs the relay on.</summary>
    public bool DeadSeatReports { get; set; } = true;
    /// <summary>[2026-12-09 fast room fail] Different cabs of one room that must report the same seat before that cab is benched
    /// for <see cref="BenchSeconds"/>. 0 = reports never bench (the room is still dropped).</summary>
    public int DeadSeatBenchReporters { get; set; } = 2;
    /// <summary>[2026-12-10 no-show seat] A 4-human room whose seat was never fetched (a local cab that has not polled for its room;
    /// a team is fetched by its leader) this many seconds after the room was made is dropped while the other seats have it: the cabs
    /// that showed up search again first, with the wait they had, instead of waiting out the game's ~35 s connect timeout. The
    /// no-show cab searches again behind them and is matched once it polls. Cabs poll every ~3 s. Taipei, Dec 10: a cab still
    /// signing in to its card was committed to a room; the other three gave up after 34-48 s. 0 = off.</summary>
    public double NoShowSeatSeconds { get; set; } = 8;
    /// <summary>[2026-12-10 no-show seat] Same for a seat that cannot be seen polling (a team partner, another server's cab): it is
    /// judged by this server's relay, after this many seconds, only when its hook has used the relay before and at least two other
    /// seats of the room have registered. A hook that never used the relay is never judged this way. 0 = off.</summary>
    public double NoShowRelaySeconds { get; set; } = 20;
    /// <summary>[2026-12-10 relay support] A seat that never registered at the relay while every other seat of its room did has a hook
    /// without relay support: its room is dropped by the relay rule (above, even though that hook never used the relay), it gets a
    /// strike, it is kept out of cross-server rooms and rooms with a relay-first pair for this many seconds, and its Client is told
    /// (presence reply <c>updateNeeded</c>). It ends when the hook registers at a relay or its hook build changes. 0 = off.</summary>
    public double RelayUnsupportedRememberSeconds { get; set; } = 900;
    /// <summary>[2026-12-10 team hold] A paired team whose room did not start (its seat never showed up, or the room failed) is not sent
    /// to other servers for this many seconds. It still matches on its own server at once and keeps searching: no CPU fill, no long wait.
    /// The memory is per cab (serial + public address). 0 = off.</summary>
    public double TeamCrossHoldSeconds { get; set; } = 30;
    /// <summary>Legacy first-cab matching/export hold after a previous intact human team (0 = off).
    /// Does not reconstruct a team or suppress the CPU-partner cancellation timer. Default remains 6.</summary>
    public double PairReentryHoldSeconds { get; set; } = 6;
    /// <summary>Experimental local reconstruction of an exact previous human team from two CPU-partner entries.
    /// Default false: game acceptance of this roster transition requires a controlled cabinet test.</summary>
    public bool PairReunionEnabled { get; set; }
    /// <summary>One-shot window from the first accepted broken-team re-entry, only when PairReunionEnabled.
    /// Suppresses CPU-partner cancellation while eligible, but not matching/stale timeouts. Default 15; 0 disables reunion.</summary>
    public double PairReunionWindowSeconds { get; set; } = 15;
    /// <summary>[2026-12-07] Log one ROOM-FAIL line per failed room with each local cab's game port, the STUN-observed port and
    /// the Client's router port mapping (state words and port numbers only; no IPs). Logging only.</summary>
    public bool LogRoomFailNet { get; set; } = true;
    /// <summary>Seconds during which a "soft" mode attribute (win-rate bucket, veteran flag) must match.</summary>
    public double SoftAttributeWaitSeconds { get; set; } = 15;
    /// <summary>Seconds without a CheckMatching poll before a waiting cabinet is dropped (no ghost matches).</summary>
    public double StaleAfterSeconds { get; set; } = 20;
    /// <summary>File that persists the next node id so ids never repeat across restarts.</summary>
    public string NodeIdStateFile { get; set; } = "mms_nodeids.json";
    /// <summary>First node id handed out on a fresh install.</summary>
    public uint FirstNodeId { get; set; } = 1000;
    /// <summary>Random seed for shuffles (0 = random). Only useful for tests.</summary>
    public int ShuffleSeed { get; set; } = 0;
    /// <summary>Also log every CheckMatching result (one line per poll). Address/NAT lines are always logged once per entry/match.</summary>
    public bool VerboseLog { get; set; } = false;
    /// <summary>
    /// post-match trace (logging only, default on): log "MMS-POST" / "STUN-POST" lines for matching-server and STUN
    /// traffic from a cabinet within 30 min of its last match (who called, what, reply, timing), and "MMS-UNHANDLED"
    /// for unknown MMS methods. Never logs card ids / access codes. Shows whether anything talks to this server
    /// after a battle.
    /// </summary>
    public bool LogPostMatchTraffic { get; set; } = true;
    /// <summary>
    /// Network realms, "name=cidr,name=cidr". Players whose STUN global IP falls in different realms can't reach each
    /// other and are never matched together; everyone else (any store / LM / home) shares one pool per mode.
    /// "" = defaults (radmin 26/8, hamachi 25/8, cgnat-overlay 100.64/10, lan = private + loopback, rest = internet);
    /// "off" = no realm check.
    /// </summary>
    public string NetworkRealms { get; set; } = "";
    /// <summary>
    /// In-store match (worlds 15/16) pool. "Site" (default): shop code + shop site, so different stores never meet even
    /// though every POC install sends the same place id (JPN1). The site is the cabinet's STUN public IP (a LAN / overlay
    /// STUN result counts as one virtual store) unless <see cref="ShopKeys"/> names it. "ShopCode": shop code only.
    /// </summary>
    public string InStoreScope { get; set; } = "Site";
    /// <summary>Shops on several public IPs (dual WAN, changing IP): "SHOPA=203.0.113.10/32 203.0.113.11/32,SHOPB=198.51.100.0/28".</summary>
    public string ShopKeys { get; set; } = "";

    /// <summary>
    /// LoadClassMatch schedule rows. IB appears to compare schedule start/end against the local HOUR
    /// (static analysis, ranked-matching.md 2.3) while upstream sends unix times. "Both" sends an hour row
    /// (0..27) and a unix row, both pointing at the same pattern, so either interpretation finds a pattern.
    /// Values: "Both" (default), "Hours", "UnixTime" (upstream behaviour).
    /// </summary>
    public string ClassMatchScheduleMode { get; set; } = "Both";

    /// <summary>Store rate / class / grade reported in SaveVsmOnResult.class_match_result (ranked).</summary>
    public bool PersistClassMatchResult { get; set; } = true;

    /// <summary>exvs2-lobbies 2026-11-16: save online battle results (SaveVsmOnResult) like offline ones: battle
    /// history, win/loss (total + class / Mix (Free) / Fes), player statistics, per-suit statistics, burst-type stats,
    /// daily challenge counters. Retries of the same result are ignored. <c>false</c> = previous behaviour (badge +
    /// class rate only).</summary>
    public bool PersistOnlineBattleResults { get; set; } = true;

    /// <summary>exvs2-lobbies 2026-11-16: with <see cref="PersistOnlineBattleResults"/>, also apply the GP, player
    /// level / exp, navigator familiarity, suit mastery (use count) and team skill points that the cabinet reports
    /// in SaveVsmOnResult (the same fields the offline SaveVsmResult applies). Online battles send no other save that
    /// carries these, so nothing is applied twice.</summary>
    public bool PersistOnlineProgress { get; set; } = true;

    /// <summary>
    /// exvs2-lobbies 2026-11-16 (Class rate stuck at +0): send the Infinite Boost class-rate tables in LoadClassMatch
    /// (initial_rate, grade_thresholds per class / grade, class_change_initial_rate). Upstream fills only the
    /// OverBoost-era fields, which IB's protocol does not carry (they are ProtoIgnore'd), so the cabinet gets
    /// initial_rate 0 and no grade table and reports grade 0, rate 1500 -> 1500 (+0) after every Class match.
    /// EXPERIMENTAL: the table shape is from the exe's protocol descriptor; the cabinet's use of it is not traced.
    /// false = upstream behaviour.
    /// </summary>
    public bool ClassRateTables { get; set; } = true;

    /// <summary>Starting class rate (LoadClassMatch.initial_rate and class_change_initial_rate up / down).</summary>
    public uint ClassInitialRate { get; set; } = 1500;

    /// <summary>Rate span of one grade in the grade table: grade 10 (lowest) ends at
    /// <see cref="ClassInitialRate"/> - 4.5 steps, grade 1 (highest) is open-ended. Default 100 puts 1500 in grade 5.</summary>
    public uint ClassGradeRateStep { get; set; } = 100;

    /// <summary>
    /// exvs2-lobbies 2026-11-16: if the cabinet still reports a Class result with no rate change (before = after,
    /// obtained 0), the card server applies its own change: win +ConstantRate * (1 + score / WinScoreCoefficient),
    /// loss -ConstantRate (the formula in upstream's LoadClassMatch comment; 10 and 25000), clamped at 0.
    /// Off by default: turn on only if <see cref="ClassRateTables"/> does not make the cabinet move the rate.
    /// </summary>
    public bool ClassRateServerFallback { get; set; } = false;
}
