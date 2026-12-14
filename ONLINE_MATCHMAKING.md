# Online matchmaking patch (exvs2-lobbies) — EXPERIMENTAL

> ⚠️ Experimental. **First real-game test 2026-11-13:** two cabinets queued online (`battleMode: 0` + built-in
> STUN), matched through this server and played full matches in Mix Match and Class Match solo; results were
> saved. Both cabinets ran on **one PC**, so cabinet-to-cabinet play over separate machines / the internet is still
> untested, and the results screen hangs after every 2-cabinet versus match (see "Real-game results" below; the
> hang is not caused by this server). Project: [exvs2-matchmaking](https://github.com/ServerOmega/exvs2-matchmaking).
> You must already have a copy of the game. Upstream: Chiang-17/EXVS2-IB-Server (v1.2.0, commit 7f4b280).

> **2v2 matches only form with at least 4 human players**, except a lone all-human pair that has waited `ContinuePairSeconds` (default **18 s**, `ContinuePairMode=VsCpu`): that pair is sent a room against two CPU stand-ins, so the game's ~30 s pair timer does not cancel the search. With `NoCpuPartner` (default on), 2v2 modes never give a solo a CPU *teammate*. Fewer than 4 searchers who are not a waiting pair wait until each cabinet's own matching timeout (~150 s), then return to practice mode and can search again. Fes 1on1 (world 20) still needs only 2 players.


## What this changes
| Area | Upstream | This patch |
|---|---|---|
| RegisterPcb | SRV_MATCH `"{host}/match"`, no STUN | when `OnlineMatching.Enabled`: SRV_MATCH = full URL (`MatchUrl` or `http://{host}/match`) + **SRV_STUN** entry (`StunHost`/`StunPort`) |
| MMS `/match` (`/mms` alias) | Ping, IssueNodeId → `[1]`, MatchingSetting; everything else `ERR_SERVER` | IssueNodeId → unique persisted ids (≥ issue_count); **EntryMatching / CheckMatching / CancelMatching** with an in-memory 2v2 matchmaker |
| Matchmaker | — | per-mode queues (world id + attrs), solo shuffle, fixed pairs never split, CPU stand-ins, ranked (worlds 13/14) bucketed by class with level band widening 0→1→2→any at 0/15/35/60 s, blacklists, optional 1v1/2v1 after `FillAfterSeconds` |
| LoadClassMatch | 1 unix-time schedule row, empty pattern & search-ratio tables | hour row (0–27) **and** unix row → pattern 1; grade→level pattern rows for classes 1–4; search ratios; request table |
| Online tag (world 5) / partner recruit (21/22) | ordinary 4-seat worlds, pair key ignored | **pair** rooms: exactly 2 cabinets, same pair key (5) / class (22), both group 0; see "Online tag" below |
| LoadCard `tag_teams` (36) | never filled → empty online-tag list | the card's tag teams, `partner_id` = partner's pilot id |
| WebUI Teams tab | hidden; invite code checked only by the browser | re-enabled; the server checks the partner's invitation code, one-time by default |
| SaveVsmOnResult | badge only | also stores Class Match `after_rate`, class, grade and class win/lose (OMM_CLASS); since 2026-11-16 (`PersistOnlineBattleResults`) the whole result like an offline battle: history, win/loss, stats, per-suit stats, GP/level (see "Online battle results") |
| PreLoadCard | `grade_solo/team` always 0 | returns the stored grade |
| DB | — | migration `AddClassMatchGrade` (adds `Grade` to both class-record tables) |
| Build | Windows only | optional Linux build: `-p:LinuxHost=true` (drops the WinForms disclaimer dialog) |

## Build
```
# Windows (as upstream):           dotnet publish Server-Infinite -c Release -r win-x64
# Linux host:                      dotnet build Server-Infinite -p:LinuxHost=true -o out && cd out && dotnet Server-Infinite.dll
# Cross-check Windows build on Linux: dotnet build Server-Infinite -p:EnableWindowsTargeting=true -r win-x64
# Matchmaker unit tests:           dotnet test Tests/Matchmaking.Tests
# Card-server DB tests (Linux):    dotnet test Tests/Server.Tests -p:LinuxHost=true   (Windows: without -p:LinuxHost)
# Online tag end to end (fake cabinets + fake cards): server-sketch/loadtest/online_tag_e2e.py (exvs2-lobbies repo)
```
.NET 9 SDK required. Note `.gitignore` excludes `wwwroot/` image resources (needed only for the web UI).

## Configure (`Configurations/server.json` → `CardServerConfig.OnlineMatching`)
```json
"OnlineMatching": {
  "Enabled": true,
  "MatchUrl": "",              // "" = built-in MMS at http://<host the cabinet used>/match
                               // or e.g. "http://203.0.113.10:5000/mms" for the external Python server
  "StunHost": "203.0.113.10",  // coturn; IP literal recommended ("" = same host as this server)
  "StunPort": 3478,
  "StunUser": "", "StunPass": "",
  "BuiltinStun": false,        // true = run the STUN server in this process (UDP StunPort and StunPort+1)
                               // instead of coturn; StunHost must be this host's IP as cabinets reach it
  "BuiltinStunPort": 0, "BuiltinStunAltPort": 0, "BuiltinStunAltIp": "",   // 0 = StunPort / port+1; "" = single-IP
  "PollingIntervalSeconds": 3,
  "FillAfterSeconds": 3,       // short-handed room (>= 2 humans) after this wait; Rolling restarts on each new joiner
  "FillTimerMode": "Rolling",  // Rolling (default) or FromFirst (pre-v8: timer from the oldest waiter)
  "MaxFillWaitSeconds": 3,     // hard cap from the first searcher; 0 = no cap
  "AllowPartialRooms": true,
  "CpuStandInSeats": false,    // experimental: list a CPU client for each empty seat (did not fix the results hang)
  "HumansTeamVsCpu": false,    // experimental: 2 humans -> teammates vs 2 CPU stand-ins (results-hang fix #1)
  "NoCpuPartner": true,        // default: 2v2 worlds only form full 4-human rooms (no CPU partner -> no results hang)
  "ContinuePairMode": "VsCpu", // lone all-human pair: after ContinuePairSeconds, room vs 2 CPU stand-ins
  "ContinuePairSeconds": 18,   // original value; must stay under the game's ~30 s pair-search give-up (do not use 30)
  "ContinuePairScope": "AnyDuo",
  "ContinuePairAfterCpuSeconds": 2, // pair back from its own humans-vs-CPU room: CPU room on the first poll (~3 s); first searches still wait 18 s
  "SoloPairVsCpuSeconds": 0,   // off: two leftover solos vs CPUs froze cabinets in testing
  "CrossWorldTeamRooms": false,// experimental: class/free pair vs two solos in the linked world; untested in-game
  "PairNeverCpu": false,       // test only: never send a waiting pair a CPU room (game still cancels at ~30 s)
  "PairCpuFallbackSeconds": -1,
  "PairPracticeSearch": false, // leftover Find-a-Partner pair: no CPU fill, wait for a human team
  "PairPracticeDwellSeconds": 30, // with the above: hold the 4-human room until both leftover pairs have had this many seconds of practice (0 = no hold)
  "TeamUpCancelGraceSeconds": 30, // early CancelMatching from a results-screen Team Up pair is ignored; the same pair can resume that search
  "PairCancelQuarantineSeconds": 180, // after a pair cancel, hold those cabs out of human rooms until a clean restart or this many seconds
  "StaleAfterSeconds": 20,     // drop a waiting cabinet that stopped polling (min 3 x poll interval)
  "ClassMatchScheduleMode": "Both",  // Both | Hours | UnixTime
  "PersistClassMatchResult": true,   // store class rate / class / grade / class win-lose from SaveVsmOnResult
  "PersistOnlineBattleResults": true,// store the whole online result like an offline one (history, W/L, stats), once per battle
  "PersistOnlineProgress": true,     // with the above: also apply the result's GP, level exp, navi, mastery, team points
  "VerboseLog": false,         // true = also one line per CheckMatching poll (debugging only)
  "LogPostMatchTraffic": true, // MMS-POST / STUN-POST / MMS-UNHANDLED lines (logging only, no card data)
  "NetworkRealms": "",         // "" = default realms, "off" = none, or "name=cidr,name=cidr"
  "InStoreScope": "Site",      // in-store match per shop: shop code + shop's public IP; "ShopCode" = code only
  "ShopKeys": ""               // shops on several IPs: "SHOPA=203.0.113.10/32 203.0.113.11/32,SHOPB=198.51.100.0/28"
}
```
Environment overrides also work, e.g. `CardServerConfig__OnlineMatching__Enabled=true` (env vars are
re-added after the json files, so they win; before 2026-11-13 the json value silently won).
Cabinet side: `battleMode: 0` in the active `testmode_pcb.json` entry (online path instead of the LM).

## Load-test fixes (2026-11-13, exvs2-lobbies `server-sketch/loadtest`)
* A repeated EntryMatching (same node + apply_id) after the cabinet was matched no longer queues a second unit
  (the cabinet used to land in two rooms).
* A node id held by another cabinet (different `pcb_serial`) is rejected with `ERR_DUPLICATE_ENTRY` instead of
  replacing / merging into that cabinet's entry; `node_id` 0 is rejected with `ERR_NODEID`.
* Cabinets that stop polling are dropped after `StaleAfterSeconds` (was matching_timeout + 20 s → ghost players).
* When a unit ends by timeout, the partner's cancel or staleness, its other cabinet gets `MATCH_CANCELED`
  instead of `ERR_MATCH_NOENTRY`.
* One queue slot per cabinet: a new entry from a `pcb_serial` drops that cabinet's older waiting unit.
* The matchmaker clock is monotonic (`Stopwatch`), so a wall-clock step / VM resume no longer expires every
  waiting cabinet at once.

## Disconnect-test fixes (2026-11-13, `server-sketch/loadtest/disconnects.py`)
* The same leader re-entering with a new `apply_id` (came back after a drop, maybe in another mode) replaces
  its old entry; it used to be merged into it and keep the old mode. Partner entries / same-apply retries still merge.
* Staleness is tracked per cabinet: a pair whose leader or partner stopped polling is dropped after
  `StaleAfterSeconds` (the other cabinet's polls used to keep the ghost matchable).
* A pair leader whose partner re-entered solo on the same node gets `MATCH_CANCELED` (was `ERR_MATCH_NOENTRY`).
* A late CancelMatching from the leader for an older `apply_id` no longer cancels its current entry.
* A retried poll after the matching timeout gets `MATCH_CANCELED` again (was `ERR_MATCH_NOENTRY`).
* After a restart, a poll for a node id issued before the restart gets `MATCH_CANCELED` (was `ERR_MATCH_NOENTRY`).

## Network diagnostics log (2026-11-13)
Address/NAT lines, so a "never matches" or "matches but can't connect" report can be read from `server.log`.
Card data (ChipId / AccessCode / BootToken) and `pcb_serial` are never logged. One line per event, not per poll.
* `NET register-pcb src=<request ip> -> match=<url> stun=<host>:<port>`; `NET-WARN register-pcb` when a remote
  cabinet is handed a loopback MatchUrl/StunHost.
* `NET entry node=N src=<request ip> local=<ip:port> global=<STUN ip:port> nat=<mapping>/<filtering> class=<c> [MISMATCH]`
  (also `NET merge` for a pair partner). `class`: `no-nat` (local = global), `nat`, `stun-missing` (no global
  address: STUN failed). `MISMATCH` = STUN global ip differs from the request source (ignored for loopback sources).
* `NET-WARN node=N STUN global X != request source Y ...` once per (source, global) pair; or once for `stun-missing`.
* `MATCH-NET room=R | <one NET description per cabinet> | pairs: a<->b local same-NAT (addr / addr) ; a<->c global (...)`:
  the address each side will dial, using the exe rule (equal global ips -> dial the peer's local ip:port).
* `drop nodes=[..] reason=...` (replaced by re-entry / same cabinet entered again / matching timeout /
  cancelled by node N / stopped polling (stale)).
* `VerboseLog: true` adds `check node=N -> <code> room=R` per poll.
* `LogPostMatchTraffic` (true, logging only): for 30 min after a cabinet's room was made, every request it makes to
  this matchmaker gets an `MMS-POST <method> node=N [apply=A] src=<ip> -> <code> [room=R] (<ms>ms) room=R +Ts by=node|ip`
  line (keep-polling CheckMatching at most every 15 s per node), and STUN binding requests from its IP a
  `STUN-POST from=<ip:port> change=.. room=R +Ts by=ip` line (at most every 10 s per sender). `+Ts` = seconds since the
  room was made, so traffic during or after the battle shows directly. Unknown MMS methods always give
  `MMS-UNHANDLED method=typeN ...` (warning). No pcb serial, am id or card data in these lines. The matchmaker never
  calls a cabinet, an LM or another card server itself; these lines show what the cabinets call.
Request source is the TCP peer (`RemoteIpAddress`, IPv4-mapped shown as IPv4); proxy headers are not trusted.

## One server for LM and non-LM players (2026-11-13, exvs2-lobbies `analysis/lm-and-online.md`)
Every cabinet talks to the MMS itself; the LM never does (the WAN manager exists only in the PCB root). So one
server serves cabinets from any number of stores / LMs and home setups at once, all in one pool per mode.
* **Same cabinet = same `pcb_serial` + same STUN global IP** (was: serial only). The POC hook gives every
  install serial 0001, so terminal 1 of every LM and most home setups share a serial; the old rule dropped them
  from the queue ("same cabinet entered again"). Fake-cabinet mix test: 3/14 matched before, 14/14 after.
* **Network realms:** players whose STUN global IP is on different networks (Radmin 26/8, Hamachi 25/8,
  100.64/10 overlay, private/loopback = `lan`, everything else = `internet`) can't reach each other, so they
  are never put in one room. Same realm = one pool, whatever store / LM / home. `NetworkRealms: "off"` disables it.
  The NET log lines show `realm=`.
* **In-store match stays inside one shop:** every POC install sends the same shop code (place id JPN1), so the
  in-store worlds 15/16 are also keyed by the shop site: `ShopKeys` name > STUN public IP > LAN/overlay realm >
  request source. Different stores never meet in in-store mode; they still meet in the online modes.

## Online tag / partner recruit (2026-11-13, exvs2-lobbies `analysis/partner-invites.md`) — fake cabinets only
How the game does "play with a specific partner from another shop" (オンラインタッグ, online tag), from static analysis:
the partner relationship is a **tag team stored on the card server**; there is no in-game code entry. The cabinet
lists the card's tag teams, the player picks one, and both cabinets search MMS **world 5** with
`attr2 = pair key = min(own pilot id, partner_id)`; the lower pilot id is the leader. After the two cabinets find
each other, they pair over P2P and only the **leader** sends a normal team entry (`groups=[partner]`, e.g. Mix 23 or
Class 14), which matches like any other team.

| Piece | What this patch does |
|---|---|
| Invite (WebUI **Teams** tab, re-enabled) | Player A enters partner B's **User ID** + B's **Invitation Code** → a tag team A+B on the server. The server now checks the code itself (upstream trusted the WebUI), refuses a team with yourself / a duplicate / more than 20 per card, and (default) B gets a new code after it was used (`OneTimeInviteCode`). A new team no longer crashes the tab (BGM 0). |
| `LoadCard.MobileUserGroup.tag_teams` (36) | Filled for both partners: `id` = team id (same on both cards), `partner_id` = the partner's **pilot id** (= card id, the value the partner's cabinet uses as its own pilot id), `tag_status` = `OnlineTag.TagStatus` (default 1), partner name/level/class, `group_tag_point`. Log: `LoadCard online tag: CardId=… tag_teams=N … key K` |
| Matchmaker world 5 (online tag) | **Pair** rule: exactly two solo cabinets with the same `(game, version, attr1, pair key)` → one room with both clients, **both group 0**, leader (lower am_id) first, the same list for both. Never short rooms, never CPU stand-ins; pair key 0 never pairs; NG lists (`bl_banapassport_am_ids`, `bl_loc_ids`), same card, same cabinet and network realms respected; the cabinet's timeout (90 s; 90 if it sends 0) then `MATCH_CANCELED`; cancel works as usual. Log: `MATCH room=… online-tag pair [n1,n2] key=K am=[a,b]`; `TAG-WARN` if the key is 0 or ≠ the lower am_id |
| Worlds 21 / 22 (partner recruit 急募) | Same pair rule: 21 casual = one first-come pool, 22 ranked = keyed by team class (attr2). Lower node id first (the game's recruit leader rule is unknown). No widening across classes yet |
| Team entries in worlds 5/21/22 | Refused (`ERR_MATCH_CONDITION`): those codes never send groups |
| Team search after pairing | Unchanged team logic. A team entry that re-uses the node + apply_id of its finished pair search is no longer answered with the old 2-cabinet pair room |

Config (`CardServerConfig.OnlineTag`):
```json
"OnlineTag": {
  "SendTagTeams": true,       // fill LoadCard tag_teams (36)
  "TagStatus": 1,             // TagTeamGroup.tag_status: 0 left the in-game list empty (2026-11-15 live); 1 is the default
  "MaxTeams": 20,
  "OneTimeInviteCode": true,  // the partner's same-server invitation code changes after a team is created with it
  "ServerId": 0,              // 1..4000; 0 = load or generate a persisted id (ServerIdFile)
  "ServerIdFile": "tag_server_id.txt",
  "InviteUrl": "",            // empty: rewrite MatchUrl /match → /tag, or use this process's in-memory store
  "InviteStateFile": "tag_invites.json"
}
```
Tests: `Tests/Matchmaking.Tests/OnlineTagTests.cs`, `PilotIdTests.cs`, `TagInviteStoreTests.cs`, plus
`server-sketch/loadtest/online_tag_e2e.py` (same-server) and `cross_server_tag_e2e.py` (two card servers, colliding
local ids, one matchmaker).

### Cross-server online tag (Step C)
Each card server numbers its cards from 1, so a raw card id cannot be the pair key across servers. This patch gives
every card a **wire pilot / am id** of `ServerId * 1_000_000 + local card id`, and the two partners share a short
**partner code** on the matchmaker. World 5 still uses `attr2 = min(own wire id, partner wire id)` when both sides
are updated; the matchmaker also keys on the shared code so a mismatched attr2 does not join the wrong people, and
two players with different codes never pair even if their attr2 values collide. Same-server User ID + Invitation Code
still works. Cabinets and un-updated card servers keep working on the attr2 path (un-updated servers still send local
ids; they cannot form a reliable cross-server tag). Realms, NoCpuPartner, 1on1 worlds, and rolling fill are unchanged.
No game-exe patch is required. **Both card servers and the shared matchmaker (VPS) must be updated.**

How each partner sets it up:
1. Point both card servers at the same matchmaker (`OnlineMatching.MatchUrl` = `http://<matchmaker-host>:<port>/match`).
   Leave `OnlineTag.InviteUrl` empty (it is derived as `/tag` on that host) or set it explicitly to that `/tag` URL.
   Give each card server a distinct `OnlineTag.ServerId` (or let each one generate and keep its own `tag_server_id.txt`).
2. Each player opens their **own** card server's WebUI → Customize → **Teams**.
3. One partner taps **Create a code** and sends the 8-character code to the other (chat, voice, etc.).
4. The other partner types that code under **Partner's code** and taps **Join**.
5. The creator reopens the Teams tab (or reloads) so the team appears on their side too.
6. Both insert their cards, pick the team under online tag, and search at about the same time. After the duo forms,
   a 2v2 still needs two more human players (NoCpuPartner).
7. Team name, BGM, effect, background, emblem, and name color are shared through the matchmaker `/tag` store.
   Saving on either card server's Teams tab pushes the latest values (last write wins). Reload the other side's
   Teams tab, or reinsert the card, to pick them up.
8. **Renames** (2026-11-15): every card insert (LoadCard) and Teams tab load reports the card's current player name to
   the matchmaker (`POST /tag/names`), which updates it in every invite of that pilot; the partner sees it on their
   next card insert / Teams reload. Before this, the name was stored only when the team was formed.
9. **Deleting a team** (2026-11-15): deleting a cross-server team in the WebUI and saving deletes the code on the
   matchmaker first (`POST /tag/invites/{code}/delete`, either partner), then locally, so it is not re-created on the
   next sync. If the matchmaker is unreachable or too old, the team is kept and the save reports a failure. The
   partner's copy stays until the partner deletes it too (the matchmaker answers "already gone"). Deleting a card's
   last team now works (`UpsertTeamsRequest.DeletedTeamIds`). **Update the matchmaker before the card servers.**

Same-server friends should keep using **Friend's User ID** and **Invitation Code** on the same page.

## Real-game results (2026-11-13, times PT)
Setup: two IB cabinets (POC) on one Windows 11 PC, each with its own IP and its own card server; cab1's card
server (a second instance on another port) had `MatchUrl` pointing at the main server's `/match` (split setup), cab2 used the main server
directly. Built-in STUN on the main server.
* **Works:** RegisterPcb → SRV_MATCH + SRV_STUN; IssueNodeId; STUN NAT test; EntryMatching / CheckMatching;
  per-mode queues (Mix Match world 23 and Class Match solo world 13 stay separate); in-game cancel
  (CancelMatching); short-handed 1v1 room after `FillAfterSeconds`; the battle starts and finishes; each cabinet's
  own card server got `SaveVsmOnResult` (HTTP 200) and stored class-match rate and badge.
* **Split card server works:** a cabinet's card server can be a different server than the matchmaker (`MatchUrl`).
* **Fixed – STUN source address:** on a multi-homed PC the built-in STUN socket bound to 0.0.0.0 replied from the
  N2N adapter's IP; the game dropped those replies. Now bound to `StunHost` when it is a local IP.
* **Fixed – badge exp:** a lost match took badge exp 0 → −20; now clamped at 0.
* **FillAfterSeconds:** 30 felt slow; 3 works on a LAN and is the shipped default (FillAfterSeconds / MaxFillWaitSeconds / in-store overrides). With NoCpuPartner on, the fill timer no longer forms short-handed 2v2 rooms.
* **Open – results-screen hang** after every 2-cabinet **versus** match: both cabinets sit on the results screen
  for minutes, then recover. Packet captures: every message answered, cabinets stay in sync, both card servers
  answered 200. Holding Start does not clear it. CPU stand-in seats (`CpuStandInSeats`) reached both cabinets but
  did not help. The same hang happens in **local LM mode with no matchmaker at all** (with two LMs and with one
  shared LM); a solo route battle vs CPU does not hang. So it is **not caused by this server**; most likely two
  game instances on one OS interfering. Pending: cab2 in Windows Sandbox (own network stack) and a real two-PC test.

## NoCpuPartner (2026-11-15, default on)
3-cab test 2026-11-15 02:18 PT: a Teamplay duo vs a solo cabinet. The duo cleared the results screen; the solo, whose
partner was a game-made CPU, hung until TEST. Every hang so far had a cabinet with a CPU partner; Fes 1on1 (no partner),
4-human rooms and Teamplay duos clear. The game seats CPUs itself (they never appear on the network) and gives a CPU
partner to every solo without a human teammate, so the only server-side lever is which rooms are formed.

With `OnlineMatching.NoCpuPartner` (true by default in the config; the `Matchmaker` class property defaults to false):
* 2v2-rule worlds (everything except `OneOnOneWorlds` and the pair worlds 5/21/22) form **only full 4-human rooms**:
  4 solos (2 + 2), a Teamplay duo + 2 solos (the solos are teammates), or duo vs duo.
* The fill timer (`FillAfterSeconds` / `FillTimerMode` / `MaxFillWaitSeconds` / in-store overrides) no longer makes
  short-handed rooms there. 2 or 3 solos, a duo + 1 solo, or a lone duo keep waiting (a 4th human can still join at any
  time) until the cabinet's own matching timeout (150 s by default), which gets `MATCH_CANCELED`. One `NOCPU hold` log
  line per waiting unit when the fill timer would have fired.
* The server can't move a cabinet into Fes 1on1: the mode is the cabinet's choice (world id in its entry) and no reply
  carries a mode. A 1v1 room in a 2v2 world is exactly the CPU-partner case. Fes 1on1 (`OneOnOneWorlds`, default "20")
  keeps matching two solos at once, so for two players the answer is to pick Fes 1on1 on both cabinets.
* `AllowPartialRooms`, `CpuStandInSeats`, `HumansTeamVsCpu` and `LoneTeamVsCpu` are ignored for those worlds.
* A team entry whose partner is the game's CPU stand-in ("N") already has a CPU partner: it is never placed (one
  `NOCPU-WARN` line) and waits for its own timeout.
* `false` = pre-v11 behaviour. Tests: `Tests/Matchmaking.Tests/NoCpuPartnerTests.cs`.

## Rematch cooldown and ROOM-END log (2026-11-16)
21-01 on four cabs on one LAN: room 19 (Mix) was an exact rematch of room 18 (same four node ids, same teams), made the
second the 4th cab re-entered (0 s after that room's first re-entry, ~27 s after its results), and two cabs got 21-01 while
loading. Room 13 (Class) was the same for room 12 (20 s after the first re-entry), no result saved. In the matchmaker's
history every other solo rematch formed 39 s or more after the first re-entry and played.

* `OnlineMatching.RematchCooldownSeconds` (default **30**, 0 = off): two nodes whose last room is the same
  humans-vs-humans room are not placed in a room made only of solo entries until this many seconds after that room's
  first re-entry (the first EntryMatching of any of its nodes). Other cabs still match at once; after the cooldown the
  same group may meet again. Rooms with a team entry (continued duo regrouping with its former opponents, after-CPU duo,
  cross-world), earlier humans-vs-CPU / lone-team / pair rooms, and pair worlds are unchanged.
  Log: `REMATCH-COOLDOWN defer <world> nodes=[..] room=N pairs=[a+b,..] left=Ns`, then `REMATCH-COOLDOWN placed room=M`.
* `OnlineMatching.LogRoomEnd` (default on), `RoomEndTimeoutSeconds` (900): per cab after a match,
  `ROOM-END room=N <world> node=X serial=.. reason=reentry|reentry-new-node|cancel-after-match|cancel|timeout +Ns since
  match fetched=+Ns|never order=k/n`, and once every cab is accounted for
  `ROOM-SUMMARY room=N .. spread=Ns ends: node:reason@+Ns(fetch ..) ..` (earliest first). A cab that comes back ~100 s
  after its match while the others come back ~180 s+ or never is the one that dropped. The MMS protocol carries no
  UDPHP / RTT result (that goes to the card server's CheckCommunication), so these lines are what the matchmaker sees.
* **Repeat-failure bench** (2026-12-07) - `OnlineMatching.BenchSeconds` (default **15**, 0 = off; it was 600 until 2026-12-09, when the user chose 15 so players are not kept waiting), `BenchStrikes` (**3**),
  `BenchWindowSeconds` (**1800**), `RoomFailSeconds` (**60**, 0 = off), `LogRoomFailNet` (default on).
  One cab that cannot reach its peers breaks every room it is put in, and the other players lose ~35 s each time and meet it
  again. A room is *failed* when two of its local humans re-enter within `RoomFailSeconds` of the match. Every local human of a
  failed room extends its own run of failed rooms; a room it plays through, or `BenchWindowSeconds` without a new failure, ends the
  run. The matchmaker cannot see which link broke, so a run alone is not blame: a cab is benched only when its run is at least
  `BenchStrikes` AND strictly longer than every other local human's run in that room, or when it is the only local human that
  never fetched the room. The same four players failing again and again (equal runs) bench nobody until their histories differ.
  A benched cab is held out of matching for `BenchSeconds` like a quarantined cab: it stays in waiting practice (no error in the
  game), is never put in a room, a CPU-filled room or a federated offer, and a paired team waits with it. Federation: the local
  bench judges only local humans, and a room with a single local human is never judged for them (the culprit could be the remote
  cab). Log lines (IPs masked): `BENCH add cab=.. node=.. ip=a.b.x.x room=N <world>: 3 failed rooms in a row ..`,
  `BENCH hold cab=.. node=.. answer=WAIT left=Ns`, `BENCH release cab=.. node=.. reason=expired after 15s`.
  `LogRoomFailNet`: one `ROOM-FAIL room=N <world> humans=n first re-entry +Ns after the match: [node=.. cab=.. game-port=48010
  stun-port=48010 kept|remapped|missing nat=a/b portmap=<state>[/UPnP|PCP|NAT-PMP] router-port=<n>|closed|no-entry
  same-as-stun|differs-from-stun fetched|never-fetched] ..` per failed room: the game port, the port STUN saw, and what the
  Client's presence `portMap` said (state words and port numbers only; logging only, it never changes matching).
* **Matchmaking audit fixes** (2026-12-11):
  - *Bench steps* - `OnlineMatching.BenchMaxSeconds` (default **60**). A cab benched again soon after its last bench is held
    longer: 1st bench `BenchSeconds`, 2nd twice that, 3rd and later four times that, capped at `BenchMaxSeconds` (15 s, 30 s,
    60 s, 60 s ... with the defaults; never below `BenchSeconds`). Its run still starts over when a bench ends (`BenchStrikes`
    new failed rooms before the next one); the step starts over when it plays a room through or after `BenchWindowSeconds`
    without a failed room. `BENCH add .. held out of matching for 30s (bench 2 in a row) ..`. Set `BenchMaxSeconds` to
    `BenchSeconds` for the same hold every time.
  - *One bench history per cab* - this server's own cabs and other servers' cabs in cross-server rooms hosted here share one
    entry per cab (pcb serial + public address), so a cab seen both ways is not split into two runs. A cab benched as another
    server's cab is also held when it searches here, and the other way round; the log lines still say `remote` for the former.
  - *Multi-ticket cross-server rooms on a home server* - every local ticket's cabs are tracked in the room (before, only the
    first ticket's), so their fetches, ROOM-END lines, failed-room runs and room issues count. A host abort after the commit
    sends a ticket back to search when that ticket's own cab never fetched the room (another local cab's fetch no longer
    counts for it); the room's shared state is forgotten with the last local ticket.
  - *Offer race backoff* - `Federation.OfferRaceBackoffMinSeconds` / `OfferRaceBackoffMaxSeconds` (default **1** / **3**; max 0 =
    off). When an offer from here loses a race for the same players (this server yielded to a lower-id host, or a home answered
    `reserved`), the other servers' tickets of that offer are not offered from here again for a random 1-3 s
    (`XMATCH-BACKOFF offer=.. wait=Ns`), so two servers stop re-offering the same players every second.
  - *Cooldown log* - `REMATCH-COOLDOWN placed .. after Ns held` counts only the time the cooldown held the group (up to its end);
    a normal wait after it is shown apart as `(+Ns normal wait after the cooldown)`.
* **Cross-server room failures** (2026-12-08) - `OnlineMatching.BenchRemoteCabs` (default on, needs `BenchSeconds` > 0),
  `CrossRoomReleaseReentries` (default **3**, chosen by the user on Dec 8; 0 = off), and the existing `RematchCooldownSeconds`.
  On the server that hosts a cross-server room, a failed room (two local re-entries within `RoomFailSeconds`, or the only local
  cab's re-entry) is remembered per other-server cab (its home server, its cab serial and its public address; one cab serial
  can be shared by several players):
  - *Remote bench*: that cab's run of failed rooms hosted here grows; a room here that it plays through ends it. It is held out of
    offers made here for `BenchSeconds` only when its run is at least `BenchStrikes` and strictly longer than every local
    player's run in the room (theirs end when they play other rooms) and every other remote cab's. Its own server keeps it
    searching (waiting practice, no CPU fill); other hosts may still match it. `BENCH add remote cab=.. node=.. home=.. room=N ..`,
    `BENCH release remote ..`.
  - *Local cabs judged against the remote ones*: in such a room the remote cabs' runs are counted first, and a local cab is
    benched only when its run is also longer than every remote cab's run in the room. Otherwise it is not blamed
    (`BENCH skip cab=.. node=.. room=N: .. another server's cab in this room is at N; not blamed`). Taipei, Dec 8: a Paris
    cab whose router port stayed closed broke rooms with changing groups of Taipei players; the local-only judge benched two
    Taipei players for 10 minutes and the Paris cab kept being matched.
  - *Rematch cooldown*: the local and remote players of that room are not put together again until `RematchCooldownSeconds`
    after the failure (`REMATCH-COOLDOWN defer .. failed-cross pairs=[..]`). Solo entries only, as for local rooms.
  - *Dead-room release* (host and home): a cross-server room still loading keeps cabs that search again in the room (as for
    local 4-human rooms) until every local cab of it has searched again `CrossRoomReleaseReentries` times; then it is let go and
    they search normally (`PAIR-SEARCH release-dead-room room=N ..`). Taipei, Dec 8: rooms whose cabs searched again 1-3 times
    sometimes still played; every room with 4 failed.
  - *Fast room fail* (2026-12-09): a solo cab that fetched a loading local 4-human room and searches again is not handed that
    room again; the room is let go and it searches normally (`ReleaseRoomOnReentry`, default on;
    `PAIR-SEARCH release-room-on-reentry room=N ..`). Team re-entries keep the room (Nov 26 class-team case) and cross-server
    rooms keep `CrossRoomReleaseReentries`. Before the battle, a hook that cannot hear a seat sends a signed DEAD to the room's
    relay (RelayWire type 12, payload u32 dead seat mask + u8 reason, answered with the mask taken). The room is dropped at
    once (`ROOM-DEAD room=N ..`; cabs that never fetched it search again) and once `DeadSeatBenchReporters` (default 2)
    different seats named the same seat, that cab is benched for `BenchSeconds` (`BENCH add .. could not hear it before the
    match`). `DeadSeatReports` (default on) turns the reports off.
  - *No-show seat* (2026-12-10): a 4-human room whose seat never shows up is dropped early (`NO-SHOW room=N ..`). A local seat
    that has not fetched its room `NoShowSeatSeconds` (default 8) after the room was made, while another seat has, is a no-show
    (cabs poll every ~3 s; a team is fetched by its leader). A seat that cannot be seen polling (a team partner, another server's
    cab) is judged by this server's relay after `NoShowRelaySeconds` (default 20): it never registered while at least two other
    seats did, and its hook has registered at the relay before. 0 turns either rule off. The room is dissolved: the cabs that
    showed up search again at the front of the queue with the wait they had (`NO-SHOW priority ..`), the no-show unit searches
    again from now and is matched once its cab polls (`NO-SHOW requeue ..`). A cross-server room's host tells the other homes with
    the existing abort message plus `dead` and `noshow` fields (older servers ignore them). Custom rooms, pair rooms, 1on1 and
    CPU rooms are not judged. Who may be matched with whom does not change: Mix still needs 4 humans, paired teams get no CPU
    fill and stay with their team, and nothing is written to stats or leaderboards.
  Mix Match still needs 4 humans; no CPU fill and no short-handed rooms come from any of this.

## SoftWait and full 4-human rooms (v12, 2026-11-15)
`SoftAttributeWaitSeconds` (default 15) still keeps different Mix veteran flags / free-battle win-rate buckets apart at first, so a same-flag 4-human room can still form if more players arrive. A complete 4-human room no longer waits for SoftWait: if a same-flag 4 is not already waiting, a mixed 4 (for example a Teamplay duo + 2 solos with different veteran flags) starts immediately. SoftWait still applies to short-handed rooms (when `NoCpuPartner` is off). Tested 2026-11-15 03:13 PT: a duo + 2 solos used to wait ~14–16 s; they now match at once. 5 new tests (150 total).

## Results-hang fixes (2026-11-14, exvs2-lobbies `analysis/results-hang-fixes.md` section 4) — fake cabinets only
All off by default except the log line. Tests: `Tests/Matchmaking.Tests/HangFixTests.cs`,
exvs2-lobbies `server-sketch/loadtest/hangfix_e2e.py`.
* `OnlineMatching.HumansTeamVsCpu` (false): a short-handed room with exactly two humans (two solos, or a 2-human team
  waiting alone) makes them **teammates** (group 0) against two CPU stand-ins (group 1, `PCB00000NPC` / "N", each on
  one human's own 2nd IssueNodeId id, listed after the humans). Instead of the usual 1v1 where each human has a CPU
  partner. Needs `AllowPartialRooms`; waits `FillAfterSeconds` for a real 2v2 first. 3-human short rooms, full rooms and
  cabinets that brought their own CPU partner are unchanged. If a stand-in id would collide with a human node, the
  normal 1v1 forms. **Untested with the game:** whether it accepts a side with no human is unknown.
* `PostMatchStubs` (false): minimal answers instead of `ErrServer "Unhandled case"` for SaveVsmToResult (205),
  SaveFailedBattleLogOn (225), RegisterOption (306): Success, empty body; SaveMedal (211): ACID_SUCCESS + pilot id,
  0 medals (ACID_NO_USE if the card is unknown); LoadReplayCard (406): ACID_NO_USE; PreSaveReplay (407): status 2
  (reject) + `http://dummy`, so the LM skips its replay upload. Nothing is stored; log lines start with `STUB`.
* `LogNetworkReport` (true): one `NETREPORT` line per SaveVsmOnResult: input / start delay frames, delay source, pause
  count/frames, and per cabinet `serial@loc:rtt,max,loss`. No card data.
* `PostMatchWatchdogMs` (0 = off; 500-9000): post-match saves (200/201/203/204/207/220/221/223/224) that are not done
  by then get an immediate Success with an empty body (SaveResultCapture: no upload URL), so a slow database (e.g. the
  SQLite file locked by another program) can't hold the game's save task for 5 x 10 s per call. The handler keeps
  running in its own scope and still saves; log lines start with `WATCHDOG`. Experimental.
* `MaskCardSecretsInLog` (true): the "Request is" dump and log properties named ChipId / AccessCode / SessionId /
  Token show `<masked:N>` instead of the value. Logging only.
* `LoadBlackList` (300 / 1 / 300 / 300 / 5 = upstream's fixed values): the LoadBlackList reply. `ThresholdDelayedRtt`
  (ms) is the RTT above which hole punching fails with "RTT out of limit"; `ThresholdDelayedFrame` the input-delay
  frames above which a match counts as delayed. Same values on every server of a group.

## Security hardening (2026-11-15)

Config: `CardServerConfig.Security` and `CardServerConfig.OnlineTag` in `Configurations/server.json`.

- **Who can connect** (`Security.AccessMode`). Middleware runs before the WebUI, static files and every controller.
  It uses the real connection address and never trusts `X-Forwarded-For`.
  - `LanOnly` is the default, for a card server. Every path answers only loopback, 10/8, 172.16/12, 192.168/16,
    169.254/16, ::1, fc00::/7 and fe80::/10, plus `ExtraAllowedCidrs` (for example `100.64.0.0/10` for Tailscale or
    `26.0.0.0/8` for Radmin). Other sources get 403 with no body. Nothing changes in Windows Firewall or TinyWall.
  - `PublicMatchmaker` is for the VPS. The internet can reach only `/match`, `/mms` and `/tag`. The WebUI, `/ui`,
    `/sys`, `/game`, uploads, swagger and static files answer loopback only, so use an SSH tunnel for admin.
  - `Open` is the upstream behaviour. Not recommended.
- **`/tag` shared secret** (`OnlineTag.TagSecret`, header `X-Tag-Secret`). The matchmaker and every card server that
  uses it must have the same value. Every `/tag` call without it gets 401, including
  `GET /tag/invites/{code}` and `GET /tag/invites/for/{pilotId}`, and LAN callers need it too. With no secret set,
  `/tag` answers LAN sources only. Keep the secret out of git: put it in the local `server.json` (restrict the file's
  permissions) or the environment variable `CardServerConfig__OnlineTag__TagSecret`. The startup config dump leaves
  it out. `/tag/register` keeps only codes that the given pilot created or joined.
- **Per-card-server keys** (2026-11-22, `OnlineTag.TagAccess`, [docs/TAG-KEYS.md](docs/TAG-KEYS.md)). Instead of
  pasting the shared secret, a card server can get its own key from `POST /tag/keys/register` and send it in the same
  `X-Tag-Secret` header. `TagAccess` is `legacy-only` (default when missing: no keys, exactly as before), `open` (any
  card server registers itself) or `invite` (registration needs an operator-made invite code). The shared secret keeps
  working in every mode. Only key hashes are stored; the operator lists, revokes and resets keys and makes invite codes
  with `Server-Infinite tag-keys …` or `/ui/operator/tag-keys`.
- **`/match` hardening.** Cabinets call `/match` directly and send no secret, so `/match` stays public but is
  hardened. With `Security.BindMatchNodesToSourceIp` (default on), CheckMatching and CancelMatching for a node are
  honoured only from the source IP that sent that node's EntryMatching. A stranger who guesses node ids gets
  `ERR_MATCH_NOENTRY` and cannot read the room roster (peer IPs), and their cancel is ignored and logged as
  `SRC-WARN`. Cabinets behind one NAT share an IP, so this is safe for shops and homes. Replies are unchanged
  otherwise: the game needs the room's client list to connect.
- **Rate limits.** Each source IP gets a token bucket. `/match` and `/mms` allow 1200 requests per minute with a
  burst of 300; a cabinet polls about every 3 s, so 16 or more cabinets behind one IP never hit it. `/tag` allows
  240 per minute with a burst of 60. Over the limit, the reply is 429 with `Retry-After: 5`. Loopback is exempt
  unless `ExemptLoopbackFromRateLimit` is false.
- **Partner codes expire.** An unjoined code expires after `OnlineTag.OpenCodeExpiryDays` (default 7) since it was
  created or last shown with "Create a code"; LoadCard does not keep it alive. A joined team code expires after
  `JoinedCodeExpiryDays` (default 90) with no LoadCard, Teams tab or settings save from either partner. 0 means
  never. Expired codes and their world-5 registrations are removed from `tag_invites.json`. New codes come from a
  CSPRNG.
- **Logs** (`Security.MaskNetworkInLog`, default on). Every log property is masked: public IPv4 becomes `a.b.x.x`
  and partner codes become `AB******`. That covers matchmaker lines, the "Request is" dump and request paths.
  Private and loopback IPs are kept for LAN diagnostics.
- **WebUI card list.** `/ui/card/getAll` no longer returns chip ids, only `chipIdHint` (`********1234`). The access
  code dialog sends the card id and access code to `/ui/card/authorize`, which returns the chip id only when the code
  matches (constant-time compare). Customize, View and the Teams tab then work as before. Search matches player names
  partially but chip ids only in full, so it cannot be used to recover chip ids.
- **VPS.** `tools/vps/deploy.sh` keeps `tag_invites.json` and `tag_server_id.txt` and backs up `tag_invites.json`
  before each upload. It sets `AccessMode=PublicMatchmaker` if missing, takes `--tag-secret-file` (sent over SSH
  stdin, never printed), and makes `server.json` mode 0640 root:exvs2mm. The service runs with `UMask=0077`.
- Tests: `Tests/Matchmaking.Tests/SecurityTests.cs`. `cross_server_tag_e2e.py` (exvs2-lobbies) runs the
  cross-server pair with a per-run secret and also checks the 401s, the card list without chip ids, the authorize
  flow, the `/tag` 429s and that logs contain no code, secret or public IP.

## Friends and block lists (2026-11-15) — fake cabinets + one live capture

Optional proof-preserving friends sharing across independent matchmakers is described in
[Shared friends](docs/SHARED-FRIENDS.md). It is off by default and requires reviewed identity/data
migration and explicit operator-selected authority/gateway permissions before participation.

**What the game sends.** Results screen → hold Start → フレンド申請 (friend request) or NG sends RegisterOption (306)
from the requester's cabinet only: `mobile_user_id` = sender's wire pilot id, `friend_pilot_id` = partner's wire pilot
id (may be on another card server), `ng_pilot_id` = a player to block. Live capture 2026-11-15 10:52 PT:
`{1000002, 2000002, 0}`; the partner's cabinet sent nothing. The reply body is empty; only `Error = Success` matters.

**Card server.** With `CardServerConfig.Friends.Enabled` (default true) 306 always gets the empty success reply
(no longer depends on `PostMatchStubs`). The request is then forwarded in the background to the matchmaker's
`/tag/friends` API (same URL base, `X-Tag-Secret` and rate limit as `/tag`, so no new port or allowlist entry).
If the matchmaker is down or still on an older build, the request is kept in `friends_outbox.json` and retried on
the next RegisterOption / card insert (dropped after 7 days). Senders that are not a card on this server are ignored.

**Matchmaker (`friends.json`, atomic writes, backed up by `deploy.sh`).**
* A → B is a pending request. It becomes a friendship when B also asks (game or web) or B accepts on the Friends page.
* On a new friendship the matchmaker makes sure the two share a **joined online tag team** (reuses an existing one;
  `Friends.AutoCreateTagTeam`). Card servers pick it up on the next card insert / Teams tab (the Friends page syncs at once).
* Block: drops any friendship or request between the two; the blocked player gets `RefusedBlocked`, the blocker must
  unblock before asking (`RefusedYouBlocked`). Remove / block **never** delete online tag teams unless the player ticks
  "Also delete our online tag teams" (`deleteTagTeams`); then the codes are deleted on the matchmaker and the local rows
  on this card server. (The partner's card server keeps a stale row until it is deleted there; it can no longer match.)
* Limits per player: 500 friends, 500 blocks, 100 sent / 200 received requests; unanswered requests expire after 30 days.
* Names come from the sender and from every `/tag/names` report (card insert / Teams tab).
* **Last played** follows real matches: when a card server saves a versus result (`SaveVsmOnResult` online,
  `SaveVsmResult` in-store / LAN) it sends the result's partner + foes pilot ids (CPU slots skipped) to
  `POST /tag/friends/played` in the background; the matchmaker stamps every friendship (or pending request) between
  that player and them, teammates and opponents alike, across card servers. Either side's updated card server is
  enough. Never moves backwards; best effort (one try, failure only logged). `Friends.TrackLastPlayed` (default true).
  A results-screen friend request also stamps it. The matchmaker's own room list is not used: it only knows a room
  was formed, not that the battle finished.

**LoadCard.** `MobileUserGroup.partner_recruit_am_id_nglist` (25) = the card's block list (newest first, max
`Friends.MaxNgListEntries` = 100; `Friends.SendNgList`). The cabinet copies it into
`EntryMatching.bl_banapassport_am_ids`, which the matchmaker already honours. Waits at most `LoadCardTimeoutMs`
(2.5 s), then uses the last list seen. The game has no friend-list field in LoadCard (only counts in
SaveUserPlayResearchData), so friendships are shown on the web page and as online tag teams in game.

**API (matchmaker, header `X-Tag-Secret`).**
`POST /tag/friends/request {fromPilotId, fromName, toPilotId, source}`;
`POST /tag/friends/{accept|decline|remove|block|unblock} {pilotId, name, others[≤100], deleteTagTeams, source}`;
`GET /tag/friends/{pilotId}?tab=friends|incoming|outgoing|requests|blocked&q=&sort=name|added|lastPlayed&dir=asc|desc&page=1&pageSize=25`
(page size ≤ 100; search = name, case / width / kana insensitive, or pilot-id digits);
`GET /tag/friends/{pilotId}/blocked?max=100`;
`POST /tag/friends/played {pilotId, others[≤8]}` → `{ok, updated[]}`.
Card-server WebUI: `POST /ui/friends/{list|request|blockId|accept|decline|remove|block|unblock}` with the card's
access code + chip id in the body (never in the URL). Page: card menu → **Friends** (`/Cards/Friends/{chipId}`):
tabs Friends / Requests (all, received, sent) / Blocked with counts, search, sort, server-side paging (10/25/50/100),
per-page bulk select, confirm dialogs, add by pilot id. Works at phone widths (rows stack).

**Tests.** `Tests/Matchmaking.Tests`: FriendStoreTests, FriendOutboxTests (RegisterOption logic + outbox),
TagPairTests, FriendPlayedTests. `server-sketch/loadtest/cross_server_tag_e2e.py` section 4b (50 checks): A-server card requests a
B-server card from the results screen → pending → accepted on the web → both friends + one joined online tag team in
the Teams tab and LoadCard; mutual game requests; block / NG / unblock with LoadCard field 25; remove with team
delete; last played from an online result on B (opponent on A) and an in-store result on A (teammate on B), CPU
slots ignored, sort by last played; bulk 30 + paging / search / page-size cap; `/tag/friends` behind the secret.

**WebUI startup.** The browser occasionally drops the first data fetch of a cold page load (`data/Bgms.json`,
net::ERR_ABORTED before it reaches the server; seen on the stock build too, about 1 load in 3–8 in headless Chrome),
which left any page on "Loading..." with "An unhandled error has occurred". The WebUI HttpClient now retries a
GET / HEAD that failed without a response (200 / 600 / 1500 ms; never POSTs).

## Pair search, class match, and cabinet tests (2026-11-16)

Cabinet tests on 2026-11-15 and 2026-11-16 (four cabinets, one Live Monitor, shared VPS matchmaker; times Pacific Time).
A longer plain-language write-up, including how official Japanese cabinets differ, is in the
[exvs2-matchmaking](https://github.com/ServerOmega/exvs2-matchmaking) docs:
[docs/MATCHMAKING-BEHAVIOUR.md](https://github.com/ServerOmega/exvs2-matchmaking/blob/prerelease/pair-cancel-guard/docs/MATCHMAKING-BEHAVIOUR.md)
and [docs/KNOWN_ISSUES.md](https://github.com/ServerOmega/exvs2-matchmaking/blob/prerelease/pair-cancel-guard/docs/KNOWN_ISSUES.md).
Do not publish a VPS public IP; use `<VPS_IP>`.

### Free-play / GAME OVER
These cabinets are free-play. After a loss the card is often re-read automatically about 45–60 s later and the
player can search again. Official 1-credit play is not like that: a loss is GAME OVER and needs another credit.
Winners who continue as a pair usually re-enter the queue well before the losers are back.

### The in-game ~30 s pair timer
A searching pair that stays on a bare "finding opponents" screen is cancelled by **the game**, not the server,
after about 30 seconds. The cabinet then shows a partner-lost / "stick with a CPU?" prompt. If the two cabinets
answer that prompt differently, both can sit on a black screen for around two minutes.

### Rooms are final once sent
When CheckMatching returns a room, that room is finished. The server cannot later merge two 1v1 groups into one
2v2, or pull new humans into an already-sent CPU room. Official Infinite Boost documentation does not describe
that kind of mid-search merge either. Mix Match can put a pair and two solos in one room **at matching time**;
that is not combining two rooms that already started.

### ContinuePair VsCpu at 18 s
`ContinuePairMode=VsCpu` (default) sends a lone all-human pair a room against two CPU stand-ins after
`ContinuePairSeconds`. The shipped default is **18 s**, the original value from the continue-pair fix.
18 is under the game's ~30 s timer, so the CPU room arrives before the partner-lost prompt. **Do not set this
to 30**: that races the in-game timer and can bring the black screen back. 12 s was tried later so the answer
would be ready with more margin before the second CheckMatching poll (the pair leader polls at about 3 s, then
every 15 s). 18 s was restored after the 2026-11-16 tests, and a pair that waited with only one other cabinet
searching did get the CPU room at 18 s with no prompt.

### ContinuePairAfterCpuSeconds (default 2)
A pair that loses its ContinuePair CPU room and searches again can still hit the in-game partner-lost prompt
before the usual 18 s CPU send (class test 2026-11-16 1:30 AM PT: the leader cancelled at 11.7 s; the partner
had started searching about 10 s earlier). `ContinuePairAfterCpuSeconds` (default **2**, negative = off) shortens
the wait for a lone all-human pair whose two humans were in a humans-vs-CPU room within `ContinuePairWindow`
(default 900 s). That pair is sent its VsCpu room after `min(ContinuePairAfterCpuSeconds, ContinuePairSeconds)`,
so the answer is ready on the leader's first CheckMatching poll at about 3 s. First-time searches still wait
the full 18 s. A 4-human room still wins if one is ready. `PAIR-SEARCH` entry logs show `after-cpu=0/1` and
`cpu-wait`.

This is in the v0.5.0 build (deployed 16 November 2026, 1:50 AM PT) and is covered by unit tests. Confirmed
on real cabinets the same morning: at 2:04:21 AM PT a class-team pair got its first humans-vs-CPU room at
18.4 s (the normal ContinuePair wait). They lost and re-queued at 2:06:46 AM PT; the log shows `after-cpu=1
cpu-wait=2s`, and a new CPU room was sent on the first check at 3.1 s, with no partner-lost prompt and no
black screen. Earlier 1:54 AM and 1:57 AM PT four-cabinet runs had already formed human rooms immediately
(four solos; then a pair plus two solos on the pair's first check at about 3 s). Class solos searching at
the same time as that 2:06 re-queue stayed in class-solo and did not join the class-team pair (the known
class solo/team split, still open).

### Solo pair vs CPU (off)
`SoloPairVsCpuSeconds` could send two leftover solos versus CPUs after a short wait. In testing this froze
cabinets, so it is **off by default** (0). Leave it off.

### Class Match solo / team split
Class Match solo (world **13**) and Class Match team (world **14**) are separate queues, matching official
Class Match G (solo and team have separate class tracks). The server links those worlds (and free-solo 18 /
free-team 19) for some regroup waiting, but a class pair and two class solos still cannot share one class room
unless `CrossWorldTeamRooms` is on. That option is **experimental, off, and untested with the game**.
Workaround: use **Mix Match** for a night of pairs and solos together, or have the two solos also pair up so
both teams are in the team queue.

### PairPracticeSearch leftover practice (off) and PairPracticeDwellSeconds

`PairPracticeSearch` (default **false**) keeps a leftover Find-a-Partner pair queued after the 2-player room,
with no CPU fill, until another human team arrives (solos are never placed with the pair;
`CrossWorldTeamRooms` stays false). `PairPracticeDwellSeconds` (default **30**, 0 = off) holds the 4-human
class-team room until **both** leftover pairs have had that many seconds of leftover practice, measured from
the 2-player room fetch (or the 2-player room start if nobody has fetched it). CheckMatching answers WAIT
until then.

Cabinet test 2026-11-26 10:37 PT (all four cabs on one home, no hook): both leftover pairs re-entered
class-team together 14 s after the 2-player rooms, before practice had loaded. The matchmaker committed the
4-human room immediately; only the two pair leaders were still polling, so the partners never received it.
18 s later both pairs re-entered out of that still-loading room and a second 4-human room was created. The
game's ~25–28 s partner timer then showed partner-lost and every cab went to a black screen. The 2026-11-25
12:17 PT session worked because only one leftover pair was in the queue, so it waited in practice (~90 s)
until a 4-player class match was offered.

With the dwell on, two leftover pairs that re-enter together at 14 s stay in WAIT until 30 s of leftover
practice have elapsed, and a class-team re-entry out of a 4-human room that is still loading (younger than
the dwell, or a local leader has not fetched it) is rejected: the pair stays in that room and no replacement
is created. EntryMatching and CheckMatching never return a torn-down or already-ended room. When the same
cabinets IssueNodeId or enter again, leftover rooms with no live unit are closed. Direct results-screen
Team Up searches that never had a 2-player pair room still form a 4-human room immediately. Stats and
leaderboards are unchanged.

### PairNeverCpu test (off)
`PairNeverCpu` (and `PairCpuFallbackSeconds=0`) was a test: never answer a waiting pair with a CPU room, and
keep them in the queue, in the hope they could practice and still be matched. Cabinet test 2026-11-15 evening:
the server kept the pair waiting, but at about 30 s the **game** cancelled the search and showed the
partner-lost prompt. Because the two cabinets answered differently, both went to a black screen. The unpatched
game does **not** practice-and-keep-search. The flag is off in this build. Official cabinets avoid a long idle
search by starting waiting Practice (対戦待ちCPU戦) while the search continues. See the Team Up waiting-practice
sections below.

### Optional game change (last resort, not in this build)
There is research into a small game-side change that would raise the in-game pair-search timeout (about 30 s)
toward the general matching timeout (about 150 s), so a pair could stay in search longer and closer to official
waiting Practice. That work is a last resort, is not part of this release, and this document does not include
patch bytes or offsets.

### Team Up waiting-practice roster (off)
`TeamUpWaitPracticeRoster` (default **false**). Cabinet test 2026-11-26 7:00 PT: a results-screen Team Up
pair received a 2-client WAIT list with no `room_id`. The team leader treated that as "match found"
("preparing a match") and stopped CheckMatching; the fight never started (phase 0, no handshake). The
matchmaker then dropped the pair as stale. A 2026-11-15 test had already shown that a committed room of
two humans on group 0 with no other clients is not played. Leave this flag off.

### Team Up waiting-practice CPU battle (off)
`TeamUpWaitPracticeCpuBattle` (default **false**) is the guessed official CheckMatching shape for waiting
Practice (対戦待ちCPU戦), inferred from the protobuf (CheckMatching has only optional `room_id`, optional
`apply_id`, and a client list — there is no practice / "keep searching" flag) and from a 2026-11-15
cabinet test in which the humans-vs-CPU room **was** played: two humans in group 0, two CPU stand-ins in
group 1 (dummy PCB serial, property 0 = "N", no address, each human's unused second node id, listed after
the humans).

When the flag is on, a waiting all-human 2-slot team gets that 4-client list plus a **practice** `room_id`
(in `0x7F000000..0x7FFFFFFF`, stable across both homes of a split-home pair, derived from the human node
ids and apply id) and the team's `apply_id`. The matchmaker does **not** commit a Room: the pair stays
queued, `PairNeverCpu` and `TeamUpCancelGraceSeconds` still apply, pairs are never placed with solos, and
`CrossWorldTeamRooms` stays false. This is not the ranked ContinuePair VsCpu path, which ends the search
and saves a result. `SaveVsmOnResult` for a practice room id is ignored (no stats, no leaderboard, no
federation claim). Same-shop humans get LAN addresses. Solo WAIT is unchanged. While a practice id is
assigned, stale-poll and matching-timeout drops are skipped so a silent fight does not evict the pair.

**Guess, how a later 4-human room is picked up (medium / low confidence):** CheckMatching has no "keep
searching" flag, and the 7:00 PT test showed that a client list stops polling. Official search-during-practice
is therefore probably the official LiteMonitor, or a CheckMatching poll after the practice result (or a
re-entry). This server returns the real 4-human room on the next CheckMatching once one is committed. The
built-in stand-in LM does not parse CheckMatching and does not keep a matchmaker search alive during a CPU
fight; no stand-in LM code change is included with this flag. If practice starts but a later human room is
never fetched, that points to the stand-in LM (or the game never polling again), not a missing CheckMatching
field.

Cabinet tests of this flag have not been run; it stays off until an operator turns it on.

### Team Up cancel grace
A results-screen Team Up pair (an all-human 2-slot team entry) still sends `CancelMatching` about 25 seconds
into a search if waiting practice never starts. `TeamUpCancelGraceSeconds` (default 30, 0 = off) keeps that
pair queued when the cancel arrives in the first 30 seconds, and a re-entry of the same two nodes during the
following grace (also 30 seconds after the swallowed cancel) resumes the same search — same wait clock, no
new queue slot, no match record. A cancel after the window, a stale or timeout drop after the grace, or a
solo re-entry still ends the search. The pair is never filled with CPU and is never placed with solos
(`CrossWorldTeamRooms` stays false).

### Pair-cancel quarantine
After a pair cancels (or is dropped stale / on timeout), `PairCancelQuarantineSeconds` (default 180) holds those
node ids and cabinet serials out of new human rooms. A quarantined re-entry is answered WAIT (the normal
keep-polling reply), never placed. The hold lifts when the cabinet enters with a **new node id** (IssueNodeId
after a clean restart / title-screen card swipe) or when the timer expires. This blocks the 21-01 case where a
half-reset cab (same node, no fresh IssueNodeId) joined a room with cabs that had come back cleanly.

### 21-01 disconnects
Live Monitor error 21-01 means the cabinets lost the LM or could not finish loading a match. Causes seen in
these tests:

* The matchmaker host restarted (a VPS deploy). Every cab drops for the downtime.
* The Live Monitor process was closed (or had already failed its card-server check). Searching cabs notice first;
  cabs still in a CPU match notice when that match ends.
* A half-reset cab joining a room with freshly restarted cabs (the case the quarantine is meant to stop).

The game does not retry its card-server check. Start the **card servers first**, then the LM and the cabinets.
If the LM and cabs start while the card servers are down, they fail that check and never talk to the card
servers until they are closed and started again.

Outside internet hosts also send junk traffic at the VPS STUN / match ports. The same noise was present during
matches that completed normally, so it was not the cause of the 21-01s.

### Long waits (16 November 2026, 1:31–1:43 AM PT)
The matchmaker forms a room **instantly** once four compatible humans are searching in the same world.
Waits come from the cabinets, not from a server delay:

* Not everyone is searching at once (title screen, results screen, 45–60 s card re-read).
* Different modes never mix: Mix Match is world 23, Class solo 13, Class team 14. At 1:39–1:42 one
  cabinet searched Mix while the others were in Class; it cancelled at 1:40:30 and re-entered class
  solo at 1:41:23. The others hit the game's 150 s search timeout and requeued. A four-solo class
  room formed at 1:42:40.
* `PairCancelQuarantineSeconds` (default 180) can hold a cab until a fresh node id. At 1:33–1:37 one
  cabinet was held ~20 s after a pair split, then waited alone until its partner returned cleanly;
  the match started at 1:37:33.
* `NoCpuPartner` never fills a short-handed 2v2 with a CPU teammate, so three humans wait for a fourth.
  A possible later option (3 humans + 1 CPU after a delay) is not implemented.
* A class pair cannot match class solos.

Tips: everyone pick the same mode; wait until all four are on the search screen; use Mix Match for a
pair plus solos.

## Online battle results (2026-11-16, branch `online-results-save`) — confirmed on cabinets (Class solo + Mix)
Before this, an online battle (`SaveVsmOnResult`) stored only the badge and, for Class Match, rate / class / grade /
class win-lose. Internet games never reached the card's battle history or stats. Now, with
`OnlineMatching.PersistOnlineBattleResults` (default `true`), the result goes through the same save commands as an
offline `SaveVsmResult`:

| Stored | Detail |
|---|---|
| Battle history (View Card → battle history) | one row per battle: mode, win/lose, stage, time, score, damage, burst, suit, partner and human foes (CPU stand-ins are not listed), action log |
| Win / loss record | `TotalWin/Lose` for every online battle, plus Class solo / team (`ClassSoloWin`... counted once, by the class persistence when `PersistClassMatchResult` is on), Mix → `FreeWin/Lose`, Fes → `FesWin/Lose`; other online modes count in the totals only |
| Player statistics | total given damage, enemies defeated, no-damage battles, EX burst damage, class 10-win streaks |
| Per-suit statistics | `MobileSuitPvPStatistic`: battles, wins, damage, defeats per suit (the VS Mobile style tracker data) |
| Burst-type statistics, daily challenge counters | as offline |
| GP, player level / exp, navigator familiarity, suit mastery (use count), team skill points | `PersistOnlineProgress` (default `true`); the cabinet reports these deltas in `SaveVsmOnResult` like it does in the offline save, and each battle sends one save only (checked in the 2026-11-13..16 card-server logs: Mix / Class / Fes battles send `SaveVsmOnResult`, in-store worlds 15/16 send the offline `SaveVsmResult`, which was already stored in full), so nothing is applied twice; the captured online payloads carry the same per-battle deltas as offline ones (`level_exp` 10 after a loss in both) |

Battle modes in the history: `online_matching_mode` + `shuffle_flag` → `ClassMatchSolo` / `ClassMatchTeam`
(OMM_CLASS), `FreeSolo` / `FreeTeam` (OMM_FREE = Mix Match), `FesSolo` / `FesTeam` (OMM_FES), `OnlineOtherSolo` /
`OnlineOtherTeam` (OMM_LOCAL, LOCATION, PRIVATE, PUB, EVENT).

**Retries.** A result already stored for the same card (room id + `played_at` + suit + mode) is ignored completely
(no second history row, no second win, GP or class-rate change): an in-memory key for 2 hours, and after a restart
the stored history row (same card, `played_at`, mode, suit). A result with `played_at` = 0 is only de-duplicated in
memory. Saves run one at a time (a retry that arrives while the first save still runs waits, then is recognised).
**Failure.** The battle part runs in one DB transaction; if it fails (for example a damaged card without its stats
row), it is undone and only the old badge + class part is stored; the cabinet still gets Success.
**Switch off:** `"PersistOnlineBattleResults": false` → exactly the previous behaviour. No DB schema change (no
migration); backing up `ServerInfinite.db` before swapping builds is still recommended.
Only battles played with this build are recorded; earlier online games cannot be recovered. Partners / foes on
other card servers show as "Player N" in the history (the result carries no names). Quick-start info in the online
result is not saved (offline saves keep doing that).
Tests: `Tests/Server.Tests` (15, in-memory SQLite with all migrations): Class solo, Class team, class W/L with the
class persistence off, Mix solo / team, Fes, other modes, retry de-duplication (also after a restart), retry without
timestamp, two battles in one room, two cards in one battle, flag off, progress off, unknown session, failure undo.

## Card stats page (2026-11-16, branch `suit-stats-page`) — DB + local HTTP tests, not yet tried by a player
View Card has a new first tab, **Stats** (VS Mobile style), read-only, for the logged-in card only (the same access
code + chip id check as the battle history; `GET /ui/card-stats/get-card-stats/{accessCode}/{chipId}`; the response
holds no card identifiers). No DB schema change; it reads the existing tables:

| Section | Source |
|---|---|
| Win rate by mode: Total, Offline (solo + team), Class solo, Class team, Mix, Fes, Other | win/loss record (lifetime). Total is never shown below the sum of the modes; Other = online battles outside Class / Mix / Fes (private rooms...) |
| Totals: damage, avg damage, kills, no-damage battles, EX burst damage, Class 10-win streaks; burst types | player statistics, burst-type statistics |
| By mobile suit (sortable: name, cost, battles, wins, losses, win rate, avg damage, avg taken, kills, kills/battle, no-damage battles, EX burst damage, last played) | "All modes" = lifetime per-suit statistics (`MobileSuitPvPStatistic`); a single mode = counted from battle history (only battles with a stored history row; online ones from the online-results build on). Suit names / costs from `wwwroot/data/MobileSuits.json` |
| Recent battles (30): date, mode, suit, result, damage dealt / taken, time | battle history |

Deaths per suit are not stored by the game save (only kills), so there is no K/D column.
Tests: `Tests/Server.Tests/CardStatsTests.cs` (9): owner-only access, empty card, offline + online split by mode and
suit, other cards excluded, recent cap, legacy totals, no secrets in the response, mode keys, per-mode table rows.

## Global leaderboards (2026-11-16, branch `global-leaderboards`) — unit + local e2e tests, not yet on a VPS
Three public boards per matchmaker region: **Class solo**, **Class team** and **Mix** (online free battles).
Each card server sends a leaderboard snapshot of its own cards to the matchmaker; the matchmaker merges the
snapshots and shows the boards.

**Flow**
* Card server → `POST {tag}/leaderboard/submit`. `{tag}` is the same `/tag` URL as online tag / friends, it needs
  the same `X-Tag-Secret` header, and it uses the same `/tag` rate limit. A snapshot goes out 20 s after start,
  every `SubmitIntervalMinutes` (10), and `SubmitAfterResultSeconds` (15) after each saved Class / Mix result.
  It runs in the background and never delays a game reply.
* A snapshot row holds:
  * an opaque card key: HMAC-SHA256 of the local card id under a random salt (`leaderboard_salt.txt`) that stays on
    that card server, first 16 bytes as hex;
  * the card name, or no name when hidden;
  * per-board wins, losses, class, grade, rate and top suit id.
  
  **It never contains an access code, chip id, boot token, local card id or the salt.**
* Matchmaker: rows are stored per server id + card key in `leaderboard.json`. A full snapshot replaces that server's
  rows. A snapshot no newer than the last one from that server, or older than `MaxSnapshotAgeHours`, is ignored
  (`stale`). Other limits:

  | Limit | Answer | Setting |
  |---|---|---|
  | Snapshot from the future | 400 | more than `MaxClockSkewMinutes` ahead |
  | Snapshots per server | 429 | one per `MinSubmitIntervalSeconds` |
  | Body size | 413 | `MaxSubmitBytes` |
  | Rows | 400 | `MaxEntriesPerSubmit` |
  | Rows per server / in total | extra rows rejected | `MaxEntriesPerServer` / `MaxTotalEntries` |
  | Servers | 507 | `MaxServers` |

  Rows a server has not refreshed for `EntryExpiryDays` are dropped. Names are cleaned like partner-code names (max
  32 characters), and numbers are clamped.
* Public read:
  * `GET /leaderboard` is a small HTML page with tabs; it shows `RegionName`.
  * `GET /leaderboard/data?board=class-solo|class-team|mix&limit=` returns JSON with rank, name (null when
    hidden), class, grade, rate, wins, losses, matches, win rate and top suit id. It has no keys and no server ids.
  * In `PublicMatchmaker` mode the internet may reach `/leaderboard` only when `Leaderboard.Enabled` and
    `PublicPage` are both on. It has its own per-IP limit (`PublicRequestsPerMinute` / `PublicBurst`).
  * Card servers read the boards via `GET {tag}/leaderboard/{board}` (with the secret).
* Card-server WebUI:
  * The front page has a **Leaderboards** section (also `/GlobalLeaderboards` and the nav menu) with Class solo /
    Class team / Mix tabs, suit pictures and names. It is cached for `ViewCacheSeconds`.
  * View Card → Stats has a **Show my name on the global leaderboards** switch, which saves to
    `leaderboard_hidden.json`. The switch sends the access code and chip id in a POST body only, and the server
    logs only the card id.
* Ordering:
  * Class boards: class, then rate, then the Wilson 95% lower bound of the win rate, then matches.
  * Mix: Wilson lower bound, then wins, then matches. A 5-0 card does not outrank a 45-5 card.
  * Only cards with at least `MinMatches` (5) matches on that board are ranked.
* All-in-one server (no separate matchmaker): the in-process store is used, with the same rules.

**Settings** (`CardServerConfig.Leaderboard`; every value has a default, so an old `server.json` works unchanged)

| Side | Setting | Default | Meaning |
|---|---|---|---|
| both | `Enabled` | true | master switch (off: no submit, no boards, `/leaderboard` 404) |
| card | `SubmitEnabled` | true | send snapshots |
| card | `SubmitIntervalMinutes` / `SubmitAfterResultSeconds` | 10 / 15 | periodic / after-result snapshot |
| card | `SubmitMinMatches` | 1 | only cards with this many board matches are sent |
| card | `HideNamesByDefault` | false | true = names hidden until the player turns "Show my name" on |
| card | `SaltFile` / `HiddenFile` | `leaderboard_salt.txt` / `leaderboard_hidden.json` | private salt / name opt-outs |
| card | `ViewCacheSeconds` | 30 | WebUI board cache |
| matchmaker | `AcceptSubmissions` | true | accept `/tag/leaderboard/submit` (off: 404) |
| matchmaker | `RegionName` | "" | label on the boards (e.g. "LA", "EU") |
| matchmaker | `MinMatches` / `MaxRows` | 5 / 100 | ranking threshold / rows per board |
| matchmaker | `PublicPage` | true | serve `/leaderboard` (internet in PublicMatchmaker mode) |
| matchmaker | `PublicRequestsPerMinute` / `PublicBurst` | 60 / 20 | per-IP limit for `/leaderboard` |
| matchmaker | `ShareWithMasters` | true | answer the signed `GET /fed/v1/board` of a master this server publishes to (one-way player ids and the board's numbers, never a card key or id), so the master can build the combined "All servers" board (`docs/COMBINED-BOARD.md`). Off: 404 and this server stays out of it |
| matchmaker | `MinSubmitIntervalSeconds`, `MaxSubmitBytes`, `MaxEntriesPerSubmit`, `MaxEntriesPerServer`, `MaxTotalEntries`, `MaxServers`, `EntryExpiryDays`, `MaxClockSkewMinutes`, `MaxSnapshotAgeHours`, `StateFile` | 20, 512 KiB, 2000, 5000, 100000, 1000, 60, 10, 24, `leaderboard.json` | abuse limits / storage |

**Class rate stuck at 1500 (+0)**

*Finding.* Every Class result on 14 and 16 November reported `before=after=1500, obtained 0, grade 0`, for winners
and losers, solo and team. The cabinet computes the rate itself, and the server only stores it. The cause:
upstream's `LoadClassMatch` reply fills only OverBoost-era fields (`ProtoIgnore` on IB). An IB cabinet therefore got
`initial_rate` 0, no grade thresholds and no class-change rates.

*Fix* (`OnlineMatching.ClassRateTables`, default on):

* The reply now carries `initial_rate` = `ClassInitialRate` (1500).
* It carries grade thresholds for solo classes 1–4 and team classes 2–4: 10 contiguous bands of
  `ClassGradeRateStep` (100), with 1500 in grade 5.
* It carries class-change initial rates.

*Fallback* (`OnlineMatching.ClassRateServerFallback`, default **off**): if the cabinet still reports +0, the server
applies upstream's documented formula: a win gives `+10 × (1 + score / 25000)` and a loss gives `−10`. The log line
then ends with `server-fallback ±x`.

Both are untested on a cabinet. The cabinet's own formula has not been reverse engineered.

**Tests**
* `Tests/Server.Tests/LeaderboardTests.cs` (7): snapshot contents and no secrets, min matches, hidden / opt-in,
  identity persistence, result → snapshot → board, class tables on the wire, tables off, fallback.
* `Tests/Matchmaking.Tests/LeaderboardStoreTests.cs` (19): ordering, Wilson, min matches, stale / old / future,
  bad input, bad / duplicate keys, full-snapshot removal, interval 429, caps / 507, hidden names, clamping,
  persistence and expiry, off = 404, board names, public path rule.
* `server-sketch/loadtest/leaderboard_e2e.py` (exvs2-lobbies repo, 44 checks): two servers, results on B → boards
  on A, HTML page, secret required, 413 / stale / 400s, WebUI proxy, hide / show name, and no access code / chip id /
  salt / key in A's public output, files or logs.

## Version reporting (2026-11-19, branch `feature/version-info`) — unit tests; not deployed

Servers and clients announce their version so the server browser and the player list can show who runs what.

* **Matchmaker / Server-Infinite.** `BuildInfo.SemVer` (`0.7.0`) plus the short git commit: `"version":"0.7.0+0f850d1"`
  in `GET /status` and `GET /players`. The commit comes from the assembly's InformationalVersion (the .NET SDK adds
  `+<sha>` when built from a git checkout) or the `BUILD_COMMIT` file `tools/vps/deploy.sh` writes. A non-empty
  `Status.Version` / `PlayerList.Version` in server.json still overrides it. The WebUI shows it under the nav menu
  ("Server version …") and in the server browser's Version column for every listed matchmaker.
* **Presence.** `POST /tag/presence` accepts two optional fields:

  ```json
  {"pilotId":1000001,"name":"Alice","connection":"wired","quality":"stable",
   "clientVersion":"exvs2-client/0.1.0+abc1234","gameVersion":"IB-1.13-b106547"}
  ```

  Both are cleaned to letters, digits and `. + - _ /` (48 chars max). `GET /players` rows always carry
  `"clientVersion"` and `"gameVersion"`; a player whose card server didn't send them (older card servers, or a
  cabinet that only searched) shows `"unknown"`. Server-Infinite's own presence sends `server-infinite/<version>`
  and `PlayerList.GameVersion` (empty = `IB-1.13-b106547`).
* **Game version.** The default `IB-1.13-b106547` is Infinite Boost 1.13, build 106547, as shown on the operator's
  test menu system info (`GIB113-1-ST-MPRO-A30 (Build:106547)`). It has no spaces or brackets so older
  matchmakers' version cleaning keeps it intact. `PlayerList.GameVersion` overrides it. TODO: the game itself
  reports `m_GameVersion` (major/minor/micro) with replay/result data; check whether its 13.x value maps to 1.13
  and report that once read from a real match.
* **Compatibility.** Old card servers keep working (fields optional). Old WebUIs and clients ignore the new
  `/players` fields. Versions are display-only: nothing is refused or matched differently because of them.

## Player flair on the list (2026-11-19, branch `feature/version-info`) — unit tests; not deployed

Card servers may add three optional numbers to `POST /tag/presence`, and `classId` is now filled from the card
(not only while searching):

```json
{"pilotId":1000001,"name":"Alice","classId":3,"grade":4,"favMsId":1234,"badgeId":12}
```

* **favMsId** – the card's default suit: the first non-zero favorite slot (save order). Not LoadCard's
  `mst_mobile_suit_id`, which is the Triad CPU partner. 1..999999, else blank.
* **badgeId** – the badge the card shows. 1..65535, else blank.
* **classId + grade** – solo class match class (1 Pilot, 2 Valiant, 3 Ace, 4 Extreme; the team record only when
  there is no solo one) and grade 10 (bottom) .. 1 (top). Grade without a class is dropped. While a cabinet is
  searching / in a match, the class from its EntryMatching wins (it is the mode being played) and grade is shown
  only when it belongs to that class.
* `GET /players` rows carry `grade`, `favMsId` and `badgeId` only when known (left out = blank). Older card servers
  keep working; older UIs ignore the fields.
* **level** (2026-12-13) – the card's player level, 1..9999 (0 / left out = unknown, or hidden by the card's own "Show player
  level" setting). Omitted keeps the last value; an explicit 0 clears it. `GET /players` rows carry `"level"` only when known.
  The Client draws it with its own level pictures; no pictures are served by the matchmaker.
* **altClassId + altGrade** (2026-12-13) – the card's OTHER class board. A Client now sends the better of the solo and team
  boards as `classId` / `grade` (higher class, then better grade; solo on a tie) and the other one as `altClassId` /
  `altGrade`. While a cabinet searches, the class of its search still wins; the row's grade is the main board's when that is
  the class shown, the alternate's when the search is in that class, else blank. Omitted keeps the last value, unless the
  main class moved without a new alternate (then it is dropped). Never served on `GET /players`.
* **Privacy.** Hidden players are still omitted entirely, and Server-Infinite sends no flair for a hidden card.
  Numbers only: never card / pilot ids, chip ids, access codes, serials, IPs or friend lists.
* **Names.** The WebUI turns ids into names with the operator's `wwwroot/data/playerlist-labels.json`
  (`{"suits":{"<id>":"name"},"badges":{"<id>":"name"}}`, empty by default), then the WebUI's existing suit table,
  else `MS #<id>` / `Badge #<id>`. No pictures or Bandai art are bundled. Server-Infinite reads the flair at
  LoadCard (a result that changes class or badge shows from the next card-in).

## Connection filter (2026-11-20, branch `feature/connection-filter`): unit tests and local simulation; not deployed

Players can choose who they get matched with: **Anyone** (default), **Wired or unknown** (no Wi-Fi), or **Wired only**.
The choice lives on the player's Client, under My card > Player settings > Connection, and only the card's owner can
change it. The matchmaker honors it in both directions, and the whole feature is off until the operator turns it on.

**1. Client: which adapter carries the game (exvs2-card-server `Local/Net/GameLink.cs`).** The Client checks the
local route to the matchmaker, the route to the relay hub (in relay mode), and the default internet route that direct
peer traffic takes. The worst of these wins (wifi < unknown < wired). It re-checks every 30 s and immediately after any
adapter address or availability change, and then re-sends presence.
* Windows: `NetworkInterfaceType`, plus the Native Wi-Fi API (`wlanapi` `WlanEnumInterfaces`) interface GUIDs, so a USB
  Wi-Fi dongle that reports itself as Ethernet is still `wifi`. Linux: sysfs `wireless/`, `phy80211/`, `DEVTYPE=wlan`.
* `unknown`: loopback, tunnel, PPP, mobile broadband, VPN and virtual adapters (TAP, WireGuard, Tailscale, ZeroTier,
  Hamachi, Hyper-V, VMware, VirtualBox, Linux tun / bridge / no `device`), USB tethering (RNDIS, `rndis_host`,
  `cdc_ether`, `ipheth`), and adapters whose description says powerline / HomePlug.
* Only the word `wired`, `wifi` or `unknown` is sent. Adapter names, descriptions, SSIDs, MACs and IPs never leave the PC.

**2. Presence carries the filter.** `POST /tag/presence` gains `connFilter` (`anyone` / `wired-or-unknown` /
`wired-only`; omitted means anyone) and `probeSession`. The Client sends presence at card-in, every 30 s and when the
filter or adapter changes. Current Clients always send presence while a card is in (`hidden` is always false),
even when this Client's Players page is turned off. This matchmaker ignores `hidden: true` from older Clients
so those players are listed too. When the filter is on, the reply adds:

```json
{"ok":true,"connFilter":{"enabled":true,"widenAfterSeconds":0,"requireVerifiedWired":true},
 "probe":{"port":28091,"session":"<32 hex>","intervalMs":200},
 "connection":{"reported":"wired","effective":"wired","pref":"wired-only","probe":"stable",
               "jitterMs":0.8,"spikeMs":3.1,"lossPercent":0,"samples":150}}
```

**3. Server-side verification (`Matchmaking/LinkProbeStore.cs`, `PlayerList/LinkProbeServer.cs`).** The Client opens
a UDP probe session with the server-issued token by sending HELLO to `Probe.Port` every 2 s. The matchmaker then sends
PING packets with random 32-bit nonces to that source, and times the PONG echoes with its own clock. Each packet is
25 bytes: `"XLP1"`, a type byte (1 hello, 2 ping, 3 pong), a 16-byte token, and a 4-byte nonce. Pings go only to an
endpoint that said hello with a valid token, are never bigger than the hello, and are paced per session, so the service
can't be used for amplification. Pongs from a different endpoint, or with an unknown or reused nonce, are ignored.
Probes not answered within `LostAfterMs` count as lost. Over the rolling `WindowSeconds`:
* jitter = mean |RTT(i) − RTT(i−1)| (RFC 3550 style), spike = p95 RTT − median RTT, loss = lost / sent.
* fewer than `MinSamples` → `checking`; above any of `MaxJitterMs`, `MaxSpikeMs` or `MaxLossPercent` → `wireless-like`;
  otherwise `stable`.
* Effective connection: only a reported `wired` can change. `wireless-like` makes it `unknown`. While checking, with
  `RequireVerifiedWired` on (the default), it is also `unknown`. Reported `wifi` and `unknown` are taken as given,
  because claiming a worse connection only hurts the claimer.

**4. Matching (`Matchmaker.Compatible`).** Two units may meet only if each one's filter allows the other's effective
connection: `wired-or-unknown` refuses `wifi`, and `wired-only` refuses `wifi` and `unknown`. A team counts as its worst
human and its strictest human's filter, and CPU stand-ins don't count. Every pair in a room is checked, so solos placed
as partners are checked as well. With `WidenAfterSeconds` > 0, the filter is dropped for a pair once the longer waiter
has searched that long. Blocked pairs log `conn-filter: node=… (kind, filter) and node=… kept apart` once per pair.

**Settings (`CardServerConfig.ConnectionFilter`, defaults):**

| Setting | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Honor players' filters. Off means filters are ignored and nothing is probed. |
| `WidenAfterSeconds` | `0` | Drop the filter after this long searching (0 = never). |
| `RequireVerifiedWired` | `true` | "Wired" counts only after the probes agree (else unknown). |
| `Probe.Enabled` | `true` | Run the UDP probe service. Off means a reported wired is trusted. |
| `Probe.Port` | `28091` | UDP port; open it in the firewall (ufw) before turning the feature on. |
| `Probe.IntervalMs` | `200` | One probe every 200 ms per session (about 1 KB/s per player). |
| `Probe.WindowSeconds` | `30` | Rolling window for the verdict. |
| `Probe.MinSamples` | `50` | Answered + lost probes needed for a verdict (10 s at 200 ms). |
| `Probe.LostAfterMs` | `1500` | An echo later than this counts as lost. |
| `Probe.MaxJitterMs` | `5` | Mean consecutive RTT difference above this is wireless-like. |
| `Probe.MaxSpikeMs` | `30` | p95 − median RTT above this is wireless-like. |
| `Probe.MaxLossPercent` | `2` | Loss above this is wireless-like. |
| `Probe.MinLostForVerdict` | `3` | Loss only counts once at least this many probes are lost in the window (1–2 early drops don't flip a wired link). |
| `Probe.RequireSameIp` | `false` | `true` = HELLO must come from the IP that reported the presence (stops a helper on another network). Off by default because some networks (cloud NAT pools, some CGNAT / multi-WAN) send TCP and UDP from different IPs, and those wired players could then never verify. A session is always kept only for its own pilot. |
| `Probe.SessionIdleSeconds` | `60` | A session with no hello for this long is dropped. |
| `Probe.MaxSessions` | `2000` | Cap on live probe sessions (the oldest is dropped). |

The defaults are heuristics. Home wired links seen from a VPS usually have well under 2 ms of jitter, and Wi-Fi
usually shows 5–30 ms of jitter with retry spikes. A busy or long internet path can push a wired player over the
limits (they then count as unknown), so tune `MaxJitterMs` and `MaxSpikeMs` per server from real players before
relying on `wired-only`.

**What can still be spoofed (limits).**
* The probe answerer runs in the Client. A modified Client could answer the probes from a different, wired machine on
  the same network while the cab plays on Wi-Fi, or from anywhere else unless `Probe.RequireSameIp` is on (then a
  helper on another network is refused). A session can't be borrowed by another pilot. The server only knows that a
  steady endpoint behind that IP answered for that token.
* A Wi-Fi link that happens to be very clean (5/6 GHz, close to the access point, quiet channel) can pass as `stable`
  for a while. A powerline or wireless-bridge adapter looks wired to the PC, and is only caught if its jitter or loss
  shows in the probes.
* The probes measure the path to the matchmaker. Peer-to-peer or relay paths aren't measured by the server; the
  Client's adapter check covers their local first hop only.
* Lying in the other direction (claiming `wifi` or `unknown`) isn't checked, because it only narrows the liar's own
  matches.
* Old Clients and card servers that send no filter count as `anyone`. Their connection is what they report, and with
  `RequireVerifiedWired` a reported wired counts as unknown, since they don't answer probes.

**Deploy order (later, needs permission).** Update the matchmaker, open UDP `Probe.Port`, set
`ConnectionFilter.Enabled = true`, then update the Clients. Older Clients keep working and are treated as described
above.

**Tests.** Matchmaking.Tests +33 cover the rules, the probe statistics, the store with a fake clock (foreign pongs and
guessed nonces), the service, and the matchmaker (symmetric, off, widen, team worst member, four mixed players).
Server.Tests +3 cover the presence reply and real UDP probes on loopback, with a steady echo verified and a jittery
one downgraded. Local simulation (`tools/connfilter-sim`, against a local build) runs four fake players: Ayu (wired,
wired-only), Ben (claims wired, echoes with 0–60 ms jitter), Cho (Wi-Fi, anyone) and Dev (wired, wired-only). Ben was
downgraded to unknown (jitter about 20 ms). The rooms were Ayu vs Dev and Ben vs Cho. With the filter off, the same run
paired Ayu vs Ben and Cho vs Dev.

### Connection bars, minimum bars and widening (2026-11-20, branch `feature/quality-filter`)

Modeled on SF6 / Tekken 8 / Strive: one simple player control, **minimum bars** (Any, 3+, 4+, 5 only), next to the
existing wired filter. Exact millisecond limits are server-side only.

**Bars (1–5, 0 = not measured yet)** come from this server's own UDP probes (`ConnectionFilter.Bars`), never from the Client:

| Median RTT to this matchmaker | Start |
|---|---|
| ≤ 40 ms (`Rtt5Ms`) | 5 |
| ≤ 80 ms (`Rtt4Ms`) | 4 |
| ≤ 130 ms (`Rtt3Ms`) | 3 |
| ≤ 200 ms (`Rtt2Ms`) | 2 |
| above | 1 |

Then: jitter (mean |ΔRTT|) > 4 ms −1, > 10 ms −2; loss > 1 % −1, > 3 % −2; a probe verdict of *wireless-like* caps at 3
(`WirelessLikeCap`); a Client that reports Wi-Fi caps at 4 (`WifiCap`). Never below 1. No verdict (pending / no probes) = 0,
shown as "?". The same tier is the icon next to names and the value the filter checks. GET /players carries only
`bars` and the measured `wired` / `wifi` / `unknown` word (no RTT, jitter or loss); the player's own numbers are in their
presence reply only.

**Mutual check:** each side's minimum must be met by the other side's bars; a team is its worst member's bars and its
strictest member's minimum. Unknown (0) fails any minimum. Online-tag partners are still never kept apart.

**Pair latency (advanced, `MaxPairRttMs`, 0 = off):** the estimate is A's median RTT to the matchmaker + B's. By the
triangle inequality this is an upper bound of the direct A↔B path (peer traffic is P2P), so the cap only refuses pairs
that are surely far; it can't refuse a good pair because of a detour. Unknown RTT never blocks. Dropped at the last step.

**Widening (`WidenSteps`, default `[60, 120]`):** measured on each unit's own search time, so a team widens together. At
each step every member's filter loosens one level: Wired only → Wired or unknown → Anyone, and 5 only → 4+ → 3+ … (2+
becomes Any); at the last step all filters drop. `[0]` = never widen (omitting the key means the default, because the
config binder appends to non-empty array defaults). A player may tick **never widen** (`AllowNeverWiden`, default true);
the other side still widens. The legacy `WidenAfterSeconds` (drop everything for a pair) still works and wins.
The presence reply has `connFilter.widenSteps / allowNeverWiden / bars` and, while searching,
`search { waitedSeconds, level, steps, nextStepSeconds }`.

**Defaults:** `Bars.FilterEnabled` false (bars shown only; minimum bars ignored), `Bars.ShowOnPlayerList` true (only
while probes run), `MaxPairRttMs` 0. With `ConnectionFilter.Enabled` false the presence reply says
`connFilter: { enabled: false }`, so Clients can tell "this server doesn't use filters" from "not checked yet".

**Region / rank:** not added. A single matchmaker has no per-player region (everyone's region is the server's), so a
region preference needs federation (home-server region). Rank: presence has the card's class, but no skill rating
the server could honestly filter on; not invented.

### Ping tiebreak (2026-11-23, branch `feature/ping-tiebreak`)

Before this, ping was only a pass/fail filter (connection type, bars, region, `MaxPairRttMs`, the cross-server pair
estimate). Now, **among rooms that pass every filter**, the matchmaker prefers the room with the lower estimated **worst
pair ping**. Order of preference for a 4-player room:

1. all-human before rooms with a CPU-partner team;
2. same soft flag (veteran / win-rate) before mixed flags; ranked: level fairness (smallest spread, most even split);
3. **lower ping bucket** (new);
4. queue order (FIFO); casual: a random split among the same four.

- **Estimate:** A's median RTT to its matchmaker + B's + the server-to-server hop when they're on different servers,
  exactly the cross-server filter's pair estimate (a team counts as its worst member). Room score = worst pair.
- **Buckets** (`PingTiebreakBucketMs`, default 20): `floor(worst / bucket)`. Rooms in the same bucket keep queue order,
  so a few ms never beat fairness.
- **Unknown RTT is neutral:** a pair with no estimate (old Client, no probes yet, unknown hop) is left out of the
  room's worst pair; a room with no known pair is bucket 0. It is never treated as the worst.
- **Starvation cap** (`PingTiebreakMaxWaitSeconds`, default 30, 0 = no cap): a room holding a unit that has searched
  that long scores bucket 0, so that unit is matched in plain FIFO order again. Remote tickets count their home wait.
- **1on1 / pair worlds:** the earliest compatible partner in the lowest bucket (same cap).
- **Cross-server:** the same score picks the remote tickets for a hosted cross room, and the nearest remote for 1on1 /
  pair worlds.
- Local RTTs are measured only while the link probes run (`ConnectionFilter.Enabled` + `Probe.Enabled`); with them off,
  local players are "unknown" (neutral) and only peers' tickets carry RTTs. The switch itself doesn't need `Enabled`.
- Note: rooms form as soon as four compatible searches exist, so the tiebreak only matters when more than one valid room
  is open at once (filters / bands releasing several searches together, cross-server ticket batches, busy queues).
- Log: `ping-tiebreak: room [...] (bucket N) over FIFO [...]` / `ping-tiebreak: node=X paired with node=Y ...` when it
  changed the pick.

| Key (`ConnectionFilter.`) | Default | |
|---|---|---|
| `PingTiebreak` | `true` | prefer lower ping among valid rooms |
| `PingTiebreakBucketMs` | `20` | 1–500 in the operator panel |
| `PingTiebreakMaxWaitSeconds` | `30` | 0 = no cap; 0–3600 in the operator panel |

The operator panel (Settings > Connection filter) has the switch and both numbers; like the rest of `ConnectionFilter`
they need a matchmaker restart.

Operator UI: Settings → Connection filter and setup step "Connection filter" (restart needed).


### Ping-aware pairing (2026-11-29, branch `feature/ping-aware-pairing`)

The ping tiebreak only reorders rooms that are already allowed to form. **Ping-aware pairing** (off by default) can
*hold a room back* when its estimated worst-pair latency is too high, then relax that cap the longer players wait so
nobody waits forever. Lockstep plays at the worst connection's speed, so this prefers groupings whose worst pair is
close, without changing Mix / Class / CPU-fill / CrossWorld rules.

- **Estimate:** a measured P2P sample from a previous match (`POST /tag/room/ping`, optional reporter `pk`; if `pk` is
  omitted the reporter is inferred when exactly one human seat is missing from the report) if it is still fresh
  (`PingAwarePeerTtlSeconds`); otherwise A's median RTT to its matchmaker + B's + the server hop — the same fallback as
  the ping tiebreak. A team counts as its worst member. Room score = worst known pair. Unknown latency never blocks.
- **Cap (per player):** each search has its own cap. The floor is the greater of `StartMs` and twice that search's
  own server RTT (so two similarly-far players may meet at once, while a low-ping player still refuses a mixed
  room), plus `RelaxMsPerSecond × its own wait`, optionally clamped by `MaxMs` (0 = no extra ceiling). A room forms
  only if the worst pair is at or under every member's cap. A long-waiting player therefore cannot pull a fresh one
  into a high-ping room. Once a search reaches `MaxWaitSeconds` (default 45, 0 = never), that search no longer
  constrains the room; they match with whoever else also tolerates (or has dropped) the cap, so nobody waits forever.
- **Defaults unchanged:** the switch is off. Turning it on with the stock numbers is mild (an 80 ms cap that rises
  4 ms/s, any pairing allowed after 45 s).
- **Rules kept:** Mix is still one pool of solos + teams, a match starts only with 4 humans, no 1v1 fallback, players
  wait in practice; Class paired teams are never matched with solos; `CrossWorldTeamRooms` stays false; a waiting pair
  never gets a CPU fill because of this filter.
- Works together with the ping tiebreak: rooms that pass the cap are still ranked by ping bucket, then FIFO.
- Local RTTs are measured only while the link probes run (`ConnectionFilter.Enabled` + `Probe.Enabled`). Measured P2P
  samples work even with probes off, once a Client has reported them (with `pk`, or inferable). Older Clients keep
  working; they just don't seed the peer cache until they send `pk` or a complete-minus-one seat list.
- Log: `ping-aware: held room [...] (~Xms > Y ms cap, waited Zs)` the first time a grouping is deferred.

| Key (`ConnectionFilter.`) | Default | |
|---|---|---|
| `PingAwarePairing` | `false` | hold high-ping rooms, then relax |
| `PingAwareStartMs` | `80` | 1–1000 in the operator panel |
| `PingAwareRelaxMsPerSecond` | `4` | 0–100 in the operator panel |
| `PingAwareMaxMs` | `0` | 0 = no extra ceiling; 0–2000 in the operator panel |
| `PingAwareMaxWaitSeconds` | `45` | 0 = never drop the cap; 0–3600 in the operator panel |
| `PingAwarePeerTtlSeconds` | `1800` | server.json only; 0 = do not reuse P2P samples |

The operator panel (Settings > Connection filter) has the switch and the first four numbers; like the rest of
`ConnectionFilter` they need a matchmaker restart.

### Ping hard cap (2026-12-13, branch `feat/room-ping-limit`)

The game checks the ping to every other player right before the battle ("RTT measure"). When it is over the game's limit
(`LoadBlackList.ThresholdDelayedRtt`, 300 ms unless the card server's `gameData.blacklistThresholdRtt` sets another value),
the game reports `UDPHP_FAIL_RTT_OUT_OF_LIMIT` and redoes the entry, so that room can never start. The hard cap keeps two
players whose **measured** cab-to-cab ping is over `ConnectionFilter.PingHardCapMs` (default `260`, a margin under 300) out
of the same room.

- **Measured only:** a pre-battle sample (Client field `preRttMs` on `POST /tag/room/ping`, the game's own CheckCommunication
  ping from the reporter's cab `pk` to that seat) or a live P2P sample, kept for `PingAwarePeerTtlSeconds`. The server-RTT
  sum is never used, and a pair with no sample always matches, so new players are never held.
- **Does not relax with wait** and has no max-wait drop: the game would refuse the room anyway, so holding it costs nothing.
  Every other legal room is still tried at once (the cap only skips groupings with a measured bad pair).
- Independent of `PingAwarePairing` (works with it on or off). Mix still needs 4 humans with no 1v1 fallback; Class
  paired teams never meet solos; no CPU fill comes from this.
- `preRttMs` rows also carry `rttMs` with the same number, so older matchmakers keep them as ordinary samples. A newer
  matchmaker does not show them as a live ping.
- Gap: the sample is kept by the matchmaker the Client reports to (its home server). A cross-server room hosted by another
  server only uses samples that server has.
- Log: `ROOM-PREPING room=N samples=K worst=X ms` when a report arrives; `ping-cap: held room [...] (measured X ms > Y ms cap)`
  the first time a grouping is skipped.

| Key (`ConnectionFilter.`) | Default | |
|---|---|---|
| `PingHardCapMs` | `260` | server.json only; 0 = off |


## Shared player profiles (2026-11-22, branch `feature/mm-player-profiles`) — unit tests; not deployed

Clients add an optional profile summary to `POST /tag/presence` (the Client's old **Share my profile with other
players** switch is retired; every profile is shared). Older Clients send neither field; older matchmakers ignore both.

```json
{ "pilotId": 1, "name": "…", "shareProfile": true,
  "profile": { "key": "<32 hex>", "level": 120, "prestige": 2,
    "classSolo": { "classId": 3, "grade": 4, "rate": 1234.5 }, "classTeam": { "classId": 2, "grade": 9, "rate": 800 },
    "favorites": [1001, 1002], "topSuits": [{ "id": 1001, "uses": 40 }],
    "modes": [{ "mode": "class-solo", "wins": 30, "losses": 20 }],
    "title": "…", "titleId": 77, "gaugeId": 5,
    "recent": [{ "mode": "class-solo", "win": true, "suitId": 1001 }] } }
```

- **Key**: an opaque per-card hash the Client derives just for profiles (`HMAC(card key, "exvs2-profile-v1")`, 16 bytes
  hex). It is not the leaderboard key and not a card / pilot id, so a profile can't be joined to anything else.
- **Validation** (`PlayerProfileStore`): bodies over 32 KiB are refused (413); level 1–9999, prestige 1–99, class 1–4,
  grade 1–10, rate 0–100000, counts 0–10 000 000; at most 5 favorites, 5 top suits, 10 modes
  (class-solo / class-team / free / fes / shuffle / private / online / tournament / offline / cpu), 10 recent results; title ≤ 40 printable characters (control and
  bidi-format characters removed). Anything out of range is dropped (never clamped into a wrong id).
- **Stored with presence**, in memory only (nothing on disk). A heartbeat without the fields keeps it; it lasts
  6 hours after the last report so a name in a just-finished match can still be opened; at most 4096 profiles.
- **Opt-out (ignored since 2026-12-08)**: every profile is shared. `"shareProfile": false` from an older Client no
  longer drops a stored profile (a hidden flag was already ignored since 2026-12-07). A report without a profile is a
  heartbeat and keeps it.
- **Served**: `GET /tag/profile/{key}` (card servers only: /tag secret + rate limit) → `{ ok, home: "self"|"peer", profile }`,
  404 when not shared. `GET /players` rows, `GET /tag/room` seats and `GET /tag/friends/{pilotId}` list items carry
  `profileKey` only for players who share (same rule as this endpoint). The friends list does not store the key;
  older Clients ignore the field.
- **Federation**: the key rides on the seat profile in tickets (`pub.pk`), and a server that doesn't hold a profile asks
  its peers with the signed `/profile` call (first hit wins, re-validated, cached 60 s, misses 20 s). Older peers answer
  "not found".
- No stats or leaderboard changes.
- Tests: `Tests/Matchmaking.Tests/ProfileShareTests.cs`, `Tests/Server.Tests/ProfileControllerTests.cs`.

## Public player list (2026-11-18, branch `feature/player-list`) — unit tests; not deployed

`GET /players` on the matchmaker returns the same totals as `/status`, plus a privacy-safe list of players
who have a card in (reported by their card server) or who are searching / in a match:

```json
{"service":"exvs2-matchmaking","version":"0.6.0-dev","online":4,"searching":1,"inMatch":2,"matches":1,
 "updatedAt":"2026-11-18T18:00:00Z","cacheSeconds":5,
 "players":[{"name":"Alice","state":"searching","mode":"mix-match","connection":"wired","quality":"stable"}]}
```

* **Who appears.** Card servers POST `/tag/presence` (same tag secret as the rest of `/tag`) on LoadCard and
  every `PlayerList.HeartbeatSeconds` (30) while the card was seen in the last `IdleAfterSeconds` (600).
  Searching / in-match cabinets from the matchmaker itself are also listed. A presence `hidden` flag from
  a Client is ignored, so those players are listed. Older card servers that do not send presence still appear as unnamed with connection/quality
  `unknown` when they search or enter a match.
* **Never in the reply:** card ids, access codes, chip ids, pilot ids, serials, node ids, IPs, ports,
  loc_id, prefecture, NAT, adapter names, SSIDs, MACs, or exact RTT.
* **Hide switch.** Separate from the leaderboard name switch: View Card → Stats, "Show me on the
  matchmaking player list." Only the card's owner can change it (access code + chip id in a POST body).
  Stored in `PlayerList.HiddenFile` (`playerlist_hidden.json`).
* **Badges.** `connection` is `wired` / `wifi` / `unknown` from the adapter that has the route (on the
  player's PC). `quality` is `stable` / `unstable` / `unknown` from the local relay's hub ping window
  (jitter and missed pongs), written to `relay-link.json` (connection + quality only). Without a relay,
  quality is `unknown`. On the player list the badges are display-only. The optional connection filter (next section)
  is what makes the connection matter for matchmaking, and it checks "wired" with the server's own probes.
* **Access.** With `Security.AccessMode = PublicMatchmaker` the internet may reach exactly `/players`
  (and `/players/`) when `PlayerList.PublicPlayerList` is on (default). Sub-paths stay 403. Per-IP
  token bucket (`RequestsPerMinute` 60, `Burst` 20). Cached `CacheSeconds` (5). Presence older than
  `PresenceTtlSeconds` (90) is dropped. `MaxPlayers` (200) caps the list (`truncated: true`).
* **Web UI.** Expand a server in the server browser: `POST ui/servers/players` uses the same SSRF-safe
  probe as Add server, with the path always `/players`.
* **VPS deploy (later).** Update the matchmaker first so `GET /players` and `POST /tag/presence` exist;
  then card servers and relays. `PublicPlayerList` can be set to false to 404 the list. Existing
  `/status` clients are unchanged.

## Public status endpoint (2026-11-16, branch `status-endpoint`) — unit + local e2e tests, not yet on a VPS

`GET /status` on the matchmaker returns totals only, for launchers and status pages:

```json
{"service":"exvs2-matchmaking","version":"0.6.0-dev","online":16,"searching":14,"searchingClassPartner":2,
 "inMatch":2,"matches":1,"updatedAt":"2026-11-17T00:06:39Z","cacheSeconds":5}
```

* `searching`: human cabinets in the queue now. `searchingClassPartner`: of those, human cabinets in the Class
  (ranked) partner-recruit queue (world 22, in-game Find a partner in Class match). Older matchmakers omit the field.
  `inMatch`: cabinets placed in a room in the last
  `InMatchWindowSeconds` (480) that have not searched again. `matches`: rooms with at least one of those cabinets.
  `online`: cabinets that searched, polled or were matched in the last `OnlineWindowSeconds` (600), plus the two
  above. A cabinet is counted by pcb serial + public IP, so a restart on a new node id is not counted twice.
  These are estimates: a cabinet in menus or practice does not talk to the matchmaker.
* **Never** in the reply: card ids, access codes, chip ids, names, serials, node ids, IP addresses.
* Access: with `Security.AccessMode = PublicMatchmaker` the internet may reach exactly `/status` (and `/status/`);
  `/status/anything` and every other WebUI path stay LAN-only (403). `LanOnly` card servers answer the LAN only.
* Cost: the totals are computed at most once per `CacheSeconds` (5; `Cache-Control: public, max-age=5`), and each
  source IP has its own bucket (`RequestsPerMinute` 60, `Burst` 20, 429 above it; loopback exempt like `/match`).
* `CardServerConfig.Status`: `PublicStatus` (true; false = 404), `CacheSeconds`, `RequestsPerMinute`, `Burst`,
  `OnlineWindowSeconds`, `InMatchWindowSeconds`, `Version` (empty = built-in `0.6.0-dev`). No config change is
  needed on an existing VPS: the defaults apply when the section is missing.
* Tests: Matchmaking.Tests +15 (counts, cache, JSON fields, exact-path access); local e2e on Linux with a
  PublicMatchmaker build: `/status` 200 from a non-LAN source address, `/status/x`, `/`, `/ui` 403, 429 after the
  burst; a 16-cabinet fake load test showed searching / in-match moving as rooms formed.

## Structured events (2026-11-17, branch `structured-logging`): unit and local load tests only, not yet tried on cabinets

The card server and the matchmaker also write one JSON line per match step to `Logs/events/events-YYYYMMDD.jsonl`. The text logs (`Logs/log-*.txt`) don't change. The launcher's Health tab, presence and match timeline read the events first and fall back to the text rules. The full schema, shared with the clean-room card server, is in exvs2-card-server `docs/EVENTS.md`.

```json
{"v":1,"ts":"2026-11-17T03:59:16.624-08:00","src":"mm","ev":"match_found","match":"m-tonamp-1","room":1,"cab":"c4975ea73","node":1000,"apply":27994062,"world":"mix-match","wait_s":0.2,"fetch_s":2.7}
{"v":1,"ts":"2026-11-17T02:00:45.000-08:00","src":"card","ev":"gap_warning","cab":"c9fbd99da","apply":9,"stage":"loading","waited_s":20.5,"limit_s":20,"after":"peer_connect"}
{"v":1,"ts":"2026-11-17T04:00:57.354-08:00","src":"mm","ev":"disconnect","match":"m-tonamp-49","room":49,"cab":"cf973b159","node":1408,"reason":"cancel-after-match","since_s":3}
```

* **Events.**
  * Matchmaker: `queue_start` and `queue_stop`; `room_created`, one per room, with the cab keys; `match_found` and `load_start` when the cab fetches its room; `room_ended`; and `disconnect` when a room ends with cancel-after-match or timeout.
  * Card server:
    * `card_insert` on LoadCard.
    * `peer_connect` on CheckCommunication, with the UDP result, RTT, NAT type and search seconds.
    * `load_end` and `battle_start` on SaveBattleLogOn.
    * `result_saved` on SaveVsmOnResult or SaveVsmResult.
    * `disconnect` on a hole-punch failure, or on SaveFailedBattleLogOn with `my_fault`.
  * Both: `gap_warning`, and `log_dropped` if the queue ever overflows.
  * 21-01 is never sent to a server, so `disconnect` has a `code` only when one is known.
* **One match ID: `m-<boot>-<room>`.**
  * The matchmaker makes a boot ID when it starts (base 36 of its start time) and numbers its rooms.
  * The cabinet repeats the room ID in its result and failed-battle requests, so the card server rebuilds the same match ID.
  * The card server gets the boot ID from the new optional `"boot"` field in the matchmaker's `GET /status`. It reads it once a minute in the background, never during a request. With the in-process matchmaker it reads the boot ID directly.
  * No matchmaking or card reply changes, because the game reads those bytes.
  * With an older matchmaker that has no `boot` field, card events carry only `room`. The timeline then joins on room + cab + time, or on cab + apply ID.
* **Timeline.**
  * Each stage is timed per cab. A `gap_warning` is logged once per stage when a stage passes its limit:

    | Stage | Limit |
    |---|---|
    | Room fetch | 10 s |
    | Room to peer connect | 40 s |
    | Loading (peer connect to battle start) | 20 s |
    | Battle | 480 s |
    | Results to next request | 60 s |

  * On real cabinets, room to CheckCommunication took 19–23 s. CheckCommunication to battle log took 14–19 s with two humans, and 30 s once with four.
  * `tools/match-timeline` rebuilds a match from any events files or folders:
    * List matches: `dotnet run --project tools/match-timeline -- --list Logs/events`
    * Show one match: `dotnet run --project tools/match-timeline -- --match m-tonamp-1 Logs/events /copy/of/vps/events`
    * Change limits with `--fetch`, `--connect`, `--loading` and `--battle`.
  * The launcher has the same view under Health → **Match timeline…**.
* **Privacy.** Tests push fake secrets through every event to enforce this.
  * Events never contain card IDs, chip IDs, access codes, session IDs, pilot or am IDs, tag secrets, serials or IPs.
  * A cabinet is `cab` = `c` + 8 hex characters of SHA-256("exvs2-ev1|cab|" + serial). It is the same on every server and in the launcher.
  * An IP appears only as `ip` = `i` + 8 hex characters of an HMAC-SHA-256 with a random per-install salt (`Logs/events/.salt`).
  * Forbidden keys are dropped. Free text goes through the text-log masking, IPv4 addresses become hashes, and values are cut at 300 characters.
* **Cost.**
  * A request only stamps a time and adds the event to the queue, about 0.6 µs.
  * Masking, JSON (about 4 µs per event) and disk writes run on one background writer thread.
  * The queue holds 20000 events. When it is full, events are dropped and counted, and requests never wait.
* **Size.**
  * One file per day, plus a `-002` part when a file passes a quarter of the cap.
  * Files older than 14 days are deleted first, then the oldest files above 200 MB total. This runs at start and as files grow.
* **Config** is `CardServerConfig.StructuredLog`. The section may be missing; these are the defaults:
  * `Enabled` true. false means no file and no per-request work.
  * `Directory` `./Logs/events`.
  * `RetentionDays` 14.
  * `MaxTotalMegabytes` 200.
  * `QueueCapacity` 20000.
  * `FetchMatchmakerBootId` true.
  * `Gaps`: `RoomFetchSeconds` 10, `ConnectSeconds` 40, `LoadingSeconds` 20, `BattleSeconds` 480, `ResultsSeconds` 60. 0 turns that check off.
* **Remote matchmaker.** A card server that points at a VPS matchmaker never sees queue events, so its own file starts at `peer_connect`, about 20 s after the match. Copy the VPS `Logs/events` next to it to get the full timeline.
* **Measured.** 100-person load test on `/match` on a Linux box (240 s plus arrivals, 4 runs on and 4 off; rounds 1–2 used an earlier build that serialized events on the request thread). Client-side latency over all requests:

  | Run | p50 on / off (ms) | p99 on / off (ms) | Server CPU mean on / off | Events | Text log |
  |---|---|---|---|---|---|
  | 1 | 1.51 / 1.24 | 5.01 / 4.81 | 2.3 / 1.9 % | 207 KB, 85 rooms | 2.5 MB |
  | 2 | 1.28 / 1.33 | 4.93 / 3.98 | 2.0 / 2.0 % | 193 KB, 77 rooms | 2.4 MB |
  | 5 | 1.46 / 1.50 | 4.77 / 5.05 | 2.3 / 2.3 % | 209 KB, 84 rooms | 2.6 MB |
  | 6 | 1.57 / 1.55 | 9.29 / 6.50 | 3.2 / 2.6 % | 213 KB, 86 rooms | 2.5 MB |

  * The on/off difference is within run-to-run noise. Mean p50 was 1.46 ms on and 1.41 ms off, and p99 went both ways. RSS was the same (about 255 MB).
  * The card-side micro benchmark (`SL_BENCH=1 dotnet test Tests/Matchmaking.Tests --filter StructuredEventBench`) measured 0.6 µs per request on the request thread.
  * Size: about 182 bytes per line and about 2.5 KB per room on the matchmaker (queue churn included). On the card server, 5 events and about 0.8 KB per cab per match. That is about 8 % of the text log for the same run.
  * Per day: the 100-cab non-stop load pace is about 18,500 rooms and about 46 MB a day, so the 200 MB cap would keep about 4 days. A realistic LA day of a few hundred rooms is under 1 MB a day; 4 local cabs playing about 60 matches each is about 0.2 MB.

## Log retention (2026-12-13)
* The server deletes its own old log files on its own. A background service runs a minute after start and then every `Logs.CleanupIntervalHours`, deletes matching log files whose last write is older than `Logs.RetentionDays`, and writes one line per run ("Log cleanup: deleted N file(s), freed X MB, kept M"). It reads the config at start, so a change needs a restart.
* **Config** is `CardServerConfig.Logs` in `Configurations/server.json`. The section may be missing; these are the defaults:
  * `Enabled` true. false = nothing is deleted by this service.
  * `RetentionDays` 14. Files older than this are deleted. 0 = keep forever. It is also the age limit of the `Logs/events` files (`StructuredLog.RetentionDays` is only used while `Logs.Enabled` is false; `StructuredLog.MaxTotalMegabytes` still caps that folder's size).
  * `CleanupIntervalHours` 6 (1 to 168).
  * `Directories` `./Logs`. Folders to clean, separated by ;, relative to the server folder.
  * `Patterns` `*.txt;*.log;*.jsonl`. File names to delete (* and ? only). Files that start with a dot (such as `.salt`) are never deleted.
* **Safety.** Only files inside the listed folders, only matching names, only by age. A folder outside the server folder, the server folder itself, `Data`, `Configurations`, `Certificates` and `wwwroot` are refused; links are not followed.
* **System logs** (the journal and `/var/log/syslog`) are outside the server's reach. See `tools/ops/log-retention/` (one command, shows a dry run first).

## Players remove their own tag keys (2026-12-13, branch `feat/self-key-revoke`) — unit tests; not deployed

A matchmaker hands out at most `OnlineTag.MaxKeysPerSource` (default 20) live keys per address, and `POST /tag/keys/register`
answers `429 source-full` after that. A Client that starts with an empty `data` folder registers a new key every time, so
test builds could lock one player out. Two new endpoints let that player clean up without the operator:

- `GET /tag/keys/mine` → `{ ok, keys: [{ id, name, createdUtc, lastSeenUtc, current, inUse }], max }`
- `POST /tag/keys/revoke` `{ ids: [...], includeInUse?: bool }` → `{ ok, revoked, skippedInUse, skippedCurrent, notFound, remaining }`

They only see keys registered from the caller's own address (or the address its own valid `X-Tag-Secret` key came from);
no key is needed, so a player stuck at `source-full` can use them. Operator-trusted and card-server keys are never listed or
removed, the key presented is never removed, and keys seen in the last 10 minutes are skipped unless `includeInUse`.
Both use the normal per-address `/tag` limiter and not `RegisterPerHour`. Each removal logs
`TAG-KEY self-revoke n=K from a.b.x.x`. Details and the shared-address (CGNAT, household) caveat: `docs/TAG-KEYS.md`.
Tests: `Server.Tests/TagKeySelfRevokeTests`. Peered servers are untouched.

## Known gaps / risks
* CheckMatching / CancelMatching are not authenticated: anyone who knows a node id can cancel that entry.
  (`BindMatchNodesToSourceIp` limits Check/Cancel to the IP that entered, but is not a login.)
* Malformed protobuf bodies on `/match` get HTTP 500 from the model binder (the real cabinet never sends them).
* Hole-punch / P2P packet format unknown; real battles need reachable UDP (public IP/UPnP or a shared VPN).
* Mode→world mapping, class ids (1–4) and the hour-based schedule are inferred, not observed.
* `Grade1Solo/Team`, promotion matches, Extreme ladder (`LoadRankMatch`) untouched.
* Hand-written migration has no Designer file (EF applies it; snapshot updated).
* Matchmaker state is in memory; restart drops waiting players (node ids persist, their polls get MATCH_CANCELED)
  and running cabinets can show Live Monitor 21-01 while the process is down.
* A room is never refilled or torn down when a member drops after the match: the protocol has no message for it.
  Rooms are also final once sent (no later 1v1-to-2v2 merge).
* Ranked and other online results are saved per card (`SaveVsmOnResult`); a side that never reports simply records nothing.
* A pair that loses to CPUs and searches again could still get the in-game partner-lost prompt and a black
  screen. Mitigated in this build by `ContinuePairAfterCpuSeconds` (default 2): that pair is sent a CPU room
  on the first poll (~3 s). Confirmed on real cabinets 16 November 2026, 2:06:46 AM PT (`after-cpu=1
  cpu-wait=2s`, CPU room at 3.1 s, no prompt). The quarantine still stops a dirty follow-up room if a cancel
  does happen.
* Class Match keeps solo (world 13) and team (world 14) in separate queues; a class pair cannot match two class
  solos with `CrossWorldTeamRooms` off.
* Online tag across card servers and friend requests are implemented and were tested (see sections above);
  partner recruit (worlds 21/22) is less tested. `tag_status` must be 1 for the in-game list to be selectable.


## Hosting the matchmaker on a VPS
See [tools/vps/README.md](tools/vps/README.md): `tools/vps/deploy.sh` builds a committed ref for linux-x64 and runs it
as the systemd service `exvs2-mm`; local card servers point `MatchUrl`/`StunHost` at the VPS.

## Netcode settings fingerprint (2026-12-06)

Clients report the delay settings their cab runs as `netcodeProfile` on `POST /tag/presence` (or, when the body has
none, the `X-Exvs2-Netcode-Profile` header): `n1-` plus 16 lower-case hex digits. Anything else counts as missing.
The matchmaker keeps the value with the player's presence (fresh presence only) and never puts two different non-empty
values in one match, in every world (Class, Mix Match, 1on1, pair worlds, team rooms); both members of a team count.
A player without a value (older Clients) is compatible with everyone, so nobody is locked out. No config key.

Log lines (info): `netcode-profile: a player's Client reported n1-… (was none; client …)` once per new value per
session, and `netcode-profile: node=… (n1-…) and node=… (n1-…) kept apart: different delay settings` once per
cabinet pair. No addresses or player ids.

## Hook lock (2026-12-05, branch `feature/hook-version-lock`): unit tests; not deployed

Cabs running different hook DLL builds are never put in the same room, in any mode (class, team, Mix Match, 1on1, custom
and federated rooms). Off by default:

```json
"HookLock": { "Enabled": true, "IncludeGameDlls": false }
```

(under `CardServerConfig`, next to `ConnectionFilter`).

- **The key.** Each Client's presence report (`POST /tag/presence`) carries its hook fingerprints. `hookKey` is the
  SHA-256 of the hook DLL at the cab the card is in (Clients from the `feature/hook-version-lock` build on). Older Clients
  (2026-12-02 and later, which includes 0.1.0-pre.3 and pre.4) only send `hookSha256`: every official hook in that Client's
  game folders, comma-separated. That list, sorted, is used as the key when `hookKey` is missing. A DLL hash is exact:
  identical builds always match, and any rebuild or test build is its own key.
- **bngrw.dll and lmgrw.dll.** Newer Clients also send `cardDllKey` (SHA-256 of `bngrw.dll`) and `lmDllKey` (SHA-256 of
  `lmgrw.dll`) for the same cab. Hashes only, never the file or a path. These are always stored. They become part of the
  lock key only when `IncludeGameDlls` is true (default false): the key is then `hook/bngrw/lmgrw`, with `-` for a missing
  hash. Two players who both omitted a file can still meet; a custom `bngrw.dll` (some add a dev menu) will not meet the
  stock one. Leave this off until those hashes have been compared on a few disputed matches.
- **No key = "unknown".** Players whose Client sent no usable key (very old Clients, no fresh presence, a malformed value)
  share one "unknown" pool: they meet each other, never a player with a key. Nobody is locked out, and an unknown build can
  never land in a room with a known one. A missing bngrw or lmgrw hash is the same kind of unknown slot.
- **Hard rule.** Never relaxed by waiting, and it only removes pairings: Mix Match still needs 4 humans (no 1v1s),
  CrossWorldTeamRooms stays as configured (off), and paired teams still never get CPU fill. A paired team whose two cabs
  run different builds finds no opponents (the Client tells each player when their hook is out of date).
- **Federation.** With the lock on, exported tickets carry `hooks`, `cardDlls` and `lmDlls` (one key per client, "" =
  unknown). Tickets from a peer without the lock (or an older build) count as unknown, so turn the lock on on every
  federated server together.
- **Logs.** `hook-lock: node=… (hook 1a2b3c4d) and node=… (hook 5e6f7a8b) kept apart (different hook builds)`, once per
  pair, with an 8-digit prefix only. When a match is disputed or incomplete (for example `team-disagrees`), a second line:
  `hook-dlls: room=… disputed (team-disagrees) seats: hook=aaaaaaaa bngrw=bbbbbbbb lmgrw=cccccccc; hook=…`. Prefixes only;
  no player ids, paths or full hashes. A missing file is `unknown`.
- **Presence is the only source (2026-12-07 review).** A key counts only while the pilot's presence is fresh (the same
  `PlayerList.PresenceTtlSeconds` window as the other presence rules). A Client sends no presence at all when its owner
  turned the player list off and has no strict connection filter, so that player is "unknown" and meets only other unknown
  players while the lock is on. Check how many pilots are in the unknown pool before turning the lock on. A reported key is
  a claim, not proof: it keeps honest, mismatched builds apart and does not stop a modified Client from reporting someone
  else's hash.
- **Log wording.** With `IncludeGameDlls` on, the kept-apart line says "hook/bngrw/lmgrw" and "hook or game file builds".

## Netcode active check (2026-12-06)

Newer Clients report three more values per card with `POST /tag/presence`, next to `netcodeProfile` (body fields, sent on every
report; an omitted value clears the stored one): `exeKey` (SHA-256 of the cab's game exe, 64 lower-case hex digits, hash only; anything
else counts as missing), `exeOk` (bool: the exe is the original) and `netActive` (bool, or null/omitted = not known: the cab's hook
turned its netcode on at boot). The matchmaker keeps them with the player's presence (fresh presence only).

**Rule.** A card reported `exeOk: false` or `netActive: false` is never queued or matched, in every world; both members of a team
count, so one bad teammate refuses the whole team (it is never split and never filled with CPUs to get around it).
- At entry (`EntryMatching`) the answer is `ERR_MATCH_CONDITION`, like the other entry refusals; nothing is queued.
- A unit already searching whose presence turns bad is dropped on its next poll (`MATCH_CANCELED`, drop reason `netcode check: <code>`)
  and is refused at its next entry. A unit that already has a room keeps it.
- A value that was not reported (an older Client or hook, or no fresh presence) is allowed, unless the strict option below is on.
- Federated (remote) units are not checked here; their home server checks its own cards.
- Nothing else about matching changes: Mix Match still needs 4 humans, `CrossWorldTeamRooms` stays off, and paired teams never get CPU fill.

**Config** (`server.json`, default off; sits beside the hook/netcode settings sections):

```json
"CardServerConfig": { "NetcodeCheck": {
  "RequireNetcodeActive": false
} }
```

`RequireNetcodeActive: true` = both `exeOk` and `netActive` must be reported true, so older Clients and hooks (and cards with no fresh
presence) can't queue either. Turn it on only after the players have updated. A reported false is refused with or without it.

**Reply.** The presence reply carries `netcodeCheck` = `{ "state": "ok" | "refused", "reason": null | "exe_not_original" | "netcode_off" |
"not_reported", "message": null | "<one plain line>" }` (also with the connection filter on or off). `not_reported` only happens in strict
mode. A Client can show `message` as is. Older Clients ignore the field. The value comes from the Client, so a modified Client can
still lie; it catches honest setups (a custom exe, a hook that didn't load), not a determined cheat.

Log lines (info): `netcode-check: node=… entry <world> refused: <code>` or `node=… search stopped: <code>`, once per cabinet and reason,
and `netcode-check: a player's Client reported exe=… netcode=… (exe <8 characters>; was …; client …)` when a value changes and a refusal
is involved. Cab (node) numbers and the first 8 characters of the exe hash only: no addresses, player ids or card ids.

### Hook DLL and bngrw.dll count like the exe (2026-12-10) — unit tests; not deployed

Clients also report two more booleans with each card's presence, next to `exeOk`: `hookOk` (the cab's `XINPUT9_1_0.dll` is on the Client's
approved hook list) and `readerOk` (the cab's `bngrw.dll` is a supported one). They follow the same rule as `exeOk`: a card reported `false`
for either is never queued or matched (entry answer `ERR_MATCH_CONDITION`, a searching unit is dropped on its next poll, one bad teammate
refuses the whole team, nothing is filled with CPUs). A value that was not reported (a Client from before this change) is allowed.

Config (default off): `"NetcodeCheck": { "RequireFileChecks": false }`. `true` = `hookOk` and `readerOk` must both be reported true, so
older Clients can't queue (turn it on only after the players have updated). A reported false is refused with or without it.

The `netcodeCheck` reply gains two reasons: `hook_not_approved` and `reader_not_supported` (each with one plain `message`). Order when
several fail: `exe_not_original`, `hook_not_approved`, `reader_not_supported`, `netcode_off`, `not_reported`.
The `netcode-check:` log line now also says `hook=` and `bngrw=` (ok / off / unknown); hashes still never leave the Client.
Like the exe value, these come from the Client: a modified Client can still lie, so this catches honest setups, not a determined cheat.
The Client already cuts such a cab off itself; this is the matchmaker's second check.

### Minimum Client version, and the netcode fingerprint across servers (2026-12-13) — unit tests; not deployed

**`MinClientVersion`** (`NetcodeCheck`, default `""` = off). A card whose Client reported a `clientVersion` below it is refused like any other
failed netcode check: entry answers `ERR_MATCH_CONDITION`, a searching unit is dropped on its next poll, one outdated teammate refuses the
whole team. The `netcodeCheck` reply says `reason: "client_outdated"` with the message "Your EXVS2 Client is out of date, so online play is
off. Update the Client, then start the game again.", and the reply also carries `updateNeeded: { "reason": "client_outdated" }`, which the
Client turns into its own "please update" line with an Update button.

- Versions compare as semver: `0.1.0-pre.11` < `0.1.0-pre.12` < `0.1.0`. `+build` is ignored and an `exvs2-client/` prefix is accepted.
  In a pre-release the leading number counts as a number, so `0.1.0-pre.11-test.abc` is pre.11 (below pre.12) and `0.1.0-pre.12-test.abc` passes.
- Only `exvs2-client` versions are judged. A missing, unreadable or foreign value (such as a card server's own version) is never refused.
- A `MinClientVersion` that doesn't parse counts as off, and the server warns once at startup.

**Federation.** Cross-server tickets now carry, optionally and per human, `nets` (the netcode fingerprint) and `cvs` (the Client version).
Older peers send neither and older servers ignore both. The host of a cross-server room (lower server id) applies its own
`NetcodeAllowed` and `MinClientVersion` to the remote ticket's values, so a player on a different fingerprint than a local one is no longer
matched just because the remote side was unknown. A value that is missing (an older peer, or no presence) matches anyone, as before.
**Only the host's rules apply to a cross-server room, so set `MinClientVersion` on every federated server together.**

`RequireRemoteNetcode` (`NetcodeCheck`, default `false`): `true` = a ticket from a peer that sends no fingerprint (and no Client version
while a minimum is set) is kept out of rooms here. Turn it on only once every peer sends the fields: it cuts off a peer that doesn't.

```json
"CardServerConfig": { "NetcodeCheck": {
  "MinClientVersion": "0.1.0-pre.12",
  "RequireRemoteNetcode": false
} }
```

## Player list presence: activity, custom rooms, waiting between searches (2026-12-08, branch `feat/presence-modes`) — unit tests; not deployed

Display only: nothing here changes matching, the queue or the `/status` counts (Mix Match still needs 4 humans,
CrossWorldTeamRooms stays off, paired teams never get CPU fill).

- **Waiting between searches.** A cab that waits in practice drops out of the queue between two searches. GET `/players`
  now keeps it listed as `searching` (same mode and room) with `"waiting": true` for `PlayerList.SearchHoldSeconds`
  (default 60, 0 = off) after its last search. The hold ends at a match, when the card is out, or when the Client
  reports `activity: "menu"` after the last search.
- **Activity.** `POST /tag/presence` may carry `activity` (`menu`, `practice`, `offline`) and `activityAgeSeconds`.
  Idle rows show it as `activity`. The reply's `atMenu` counts listed players at the main menu.
- **Custom rooms.** Rows in a custom room carry `room`: a public room has `kind`, `id`, `name`, `mode`, `members`,
  `limit`, `home`, `classMin`, `classMax`, `open`; a private room is `{"kind":"private"}` only. Room codes are never
  listed. The reply's `inCustom` counts listed players in a room, and `publicRooms` lists today's public rooms this
  server keeps (`PlayerList.ListPublicRooms`, default on).
- **Join a public room by id.** `POST /tag/rooms/join-public {roomId, pilotId, name}` (signed like the other `/tag/rooms`
  calls). Private rooms answer NotFound. A room kept by another server is forwarded to its home over the room
  federation (`join-public` op) when the two servers are linked; otherwise NotFound with a plain message.
- Older Clients ignore every new field; a new Client reading an older server sees none of them and shows rows as before.

## Cross-server room fixes (2026-12-10, branch `fix/cross-server-rooms-20261210`): unit tests; not deployed

- **Failed relayed rooms count** (`BenchCountsRelayedRooms`, default true): a failed room is a failed room even when its traffic went
  through the relay: ROOM-FAIL, runs, the bench and the failed cross-server rematch cooldown count it on the server that hosts the room.
  A lone local cab in a failed cross-server room is judged against the other servers' cabs (benched only when its run is the longest).
  The cooldown also recognizes a local cab by serial + address, so a new credit (new node id) no longer clears it.
- **No-show strikes:** a seat that never showed up (NO-SHOW) is a failed room for that cab, on its home and on the host; three in a row
  hold it for `BenchSeconds` (15 s). Playing a room in between resets the run.
- **Teams in cross-server rooms** are let go once every node of the team has re-entered `CrossRoomReleaseReentries` times.
- **Pair rooms** (2 humans, online tag / Find a Partner) are no failed rooms: no ROOM-FAIL, run, bench or cooldown.
- **Relay support** (`RelayUnsupportedRememberSeconds`, default 900, 0 = off): a seat that never registered at the room's relay while
  every other seat did has a hook without relay support. Its room is dropped by the relay rule and it gets a strike. For that time it is
  not put into a cross-server room or a room with a pair the relay would carry from the start; it still plays rooms where everybody
  reaches everybody directly. It ends when the hook registers at a relay, its hook build changes or the time is up. Other servers learn
  it through the room-abort message (extra field `norelay`, older servers ignore it).
- **Presence reply** (`POST /tag/presence`, both return paths): optional `teamUp: { state }` (`partner_not_searching`,
  `partner_in_team_up`, `partner_other_mode`, `paired`) while the card's unit is a team-up pair, and
  `updateNeeded: { reason: "relay_unsupported" }`. Words only; older Clients ignore both.
- **Team partners judged on their own seat:** a team partner never polls or fetches, so the relay rule judges it by its own registration:
  when the leader's seat and at least one other seat registered and the partner's seat did not, the room is dropped as a no-show and only
  the partner's seat is struck (the leader is not). The host names the seat in the room-abort message (extra field `noshowseats`, a list
  of `ticket/seat`); an older host sends none and all humans of the ticket are struck as before. The relay rule's time is `NoShowRelaySeconds`.
- **Paired teams are not bounced between servers** (`TeamCrossHoldSeconds`, default 30 in config, 0 = off): a team of two or more humans
  whose room was dropped as a no-show, or whose room failed (left within `RoomFailSeconds`), is kept off other servers for that long. The
  memory is per cab (serial + public address) on the team's home server. It stops exporting, hosting and reserving the team in cross-server
  rooms only. The team still matches on its own server at once and keeps searching, so nobody waits longer. Log line: `TEAM-HOLD`.
- **Legacy broken-team hold remains unchanged** (`OnlineMatching.PairReentryHoldSeconds`, default **6**, 0 = off): the first CPU-partner
  entry waits out matching/export until its previous teammate enters or the hold expires. It does not reconstruct the pair or prevent the
  existing CPU-partner cancellation timer. This is the unchanged behavior with the experimental flag below off.
- **Experimental local reunion, default OFF** (`OnlineMatching.PairReunionEnabled: false`,
  `OnlineMatching.PairReunionWindowSeconds: 15`): only when explicitly enabled, two members of one previous **intact human team entry** each re-enter with one human and the
  game's CPU stand-in, the first eligible entry waits for the second for at most this window. The previous room must be within
  `ContinuePairWindow`. A shared, one-shot window starts at the **first accepted re-entry**, not at a later poll/retry. During the eligible
  hold there is no matching, federation export, or `CpuPartnerCancelSeconds` cancellation. Ordinary matching/stale timeouts still apply.
  At expiry, existing policy resumes immediately (including the original CPU-partner cancellation deadline, not another five seconds).
  Cancelling either side, replacing an attempt, changing node/identity, or becoming ineligible consumes that previous team's opportunity.
  Same-attempt retries do not restart it. All-human/intact duo requests keep their existing behavior.
  - Reunion requires both accepted entries queued on the **same local server**, exact previous room/team/node/pilot and cabinet descriptors,
    known source ownership where recorded, and current eligibility. Opponents, two solos placed on one side, unknown/remote-only identities,
    changed nodes/cards/cabinets, reserved/assigned/stale/quarantined/benched/netcode-refused entries are never reunited. Current world/key,
    custom room, store scope, region/connection filters, blacklists, netcode and hook/relay compatibility still have to agree.
    No names, timing proximity or IP-only heuristic establishes teammate identity.
  - Two eligible entries become a new all-human Unit and a cloned ordinary intact-duo ticket with both original human clients/players;
    CPU groups are removed, not filled. Both pollers receive the same room and their **own** apply IDs. Per-node source bindings and
    cancel/apply guards survive synthesis; a current cancel of either waiting member cancels the whole team. No private CPU/relay guard
    or unrelated setting is relaxed.
  - **Cross-server matching stays on the existing protocol.** A previous room hosted by another server works when the intact pair's two
    identities were known locally. The reunited pair exports/reserves/commits as a normal human duo, using existing signed descriptors,
    capabilities and wire fields; stock peers need no reunion support. Partners whose new entries reach different homes are **not**
    reconstructed across homes: the first hold expires and each follows existing policy. There are no remote operator writes or new
    federation messages. Retained metadata is bounded, process-local and lost on restart; unknown/expired history fails closed.
  - `PAIR-DIAG` `event: reunion` reports `holding`, `reunited`, `expired`, `ineligible` or `incompatible` using private-safe opaque tags and
    the existing stream rate cap. It does not explain the game-side pair breakup or prove a real cabinet accepted the reconstructed roster.

### Controlled reunion test: feasibility and rollback

**Game acceptance is UNVERIFIED.** The server can encode a different partner in a CheckMatching roster, but this does not prove a cabinet
that entered a team mode with CPU `"N"` will accept a human replacement. `Proto/Match.cs` defines only the entry client/groups and response
room/apply/client-group fields; `MatchingQueueCommandHandlers.cs` serializes them. Normal world-5 pairing instead starts with two solo
partner-search entries, returns a two-human group-0 room, then expects P2P pairing and a leader's new team entry (see "Online tag" above).
The experiment does **not** drive that game-side transition. Existing `PlaceCpuPartnerTeams` prior art preserves the submitted CPU partner;
it is not evidence that replacement works. No game/hook source is present here to prove the missing transition.

For an explicitly authorized **Virginia-only** controlled test, change only:

```json
"PairReunionEnabled": true,
"PairReunionWindowSeconds": 15
```

These are members of `OnlineMatching`. Do **not** set legacy `PairReentryHoldSeconds` to 15 as a standalone fix; its default stays 6.
Absent new keys means false/15 and requires no config-file change for a disabled installation. Startup emits one identity-free
`PAIR-REUNION-CONFIG enabled=... window_s=... legacy_hold_s=... cpu_partner_cancel_s=...` INFO line. The selected config must be loaded
by an idle-gated matchmaker restart; an edited file alone is not activation evidence. Preserve all private human-only/relay/auth guards,
unrelated config bytes and other servers. This source/document is not permission to deploy outside the separately approved operation.

Minimum experiment and acceptance criteria:

1. Establish an intact two-human team and a completed room. Both subsequent CPU-partner entries must reach this same local server.
   Repeat with a 7.6-second and a 9.0-second stagger; include an intact-duo control.
2. Observe `reunion/holding`, `reunion/reunited`, then ordinary `room-assigned` with four humans and the intended two on the same side.
   These establish server decisions only. `prior_pair` links the opportunity; the reunited event's ordinary `pair` tag links assignment,
   fetch and result events within this boot.
3. Require both distinct cabinets' `reunion-fetch/room-return-prepared` events and `both-room-fetch-requests`. This means both requests
   reached the server and room responses were prepared, **not** proof the responses arrived or the game accepted the replacement.
4. On both actual cabinets verify the human partner, correct teams, successful battle load/play and return from results without a hang.
   Correlate fresh result observations for both local members in that room, with human same-side partner links. Result diagnostics are
   incoming claims, not persistence acknowledgements or independent proof of a completed battle. Keep visual/operator confirmation and
   server evidence separate. A room commit, either fetch, practice traffic, or missing no-show alone is **not success**.
5. Also check >15-second expiry, explicit cancel, and a cross-server opponent with an unchanged peer. Partners entering different homes
   must not reunite. The stock federation harness proves server transport compatibility, not real-game acceptance.

`reunion-room-end/no-show` explicitly identifies a no-show decision for a reconstructed local unit. With relay off, ordinary team
no-show logic can count a leader fetch for the unit; absence of this event does not establish that the other cabinet fetched or played.
Diagnostics are bounded/best-effort: a missing line may be suppression or sink failure, never proof of cabinet behavior.

Rollback: set **only** `OnlineMatching.PairReunionEnabled` to `false` (or restore the exact backed-up config), wait for idle and restart
the matchmaker through the approved operation. Verify startup `enabled=False`, retained legacy hold 6 and unchanged CPU-cancel policy.
Do not force a restart or change other servers. Disabling restores legacy matching/CPU-cancellation behavior; no state/wire migration
is needed. If the game rejects replacement, leave the feature off: separately investigate an explicit Client/hook-supported transition
back into normal partner search/P2P pairing followed by a genuine leader team entry, rather than relabelling a rejected CPU roster.

## Post-result pair diagnostics

See [server pair diagnostics](docs/PAIR-DIAGNOSTICS.md) for private-safe,
boot/session-scoped transition records, truthful request-vs-heuristic provenance,
known limits, and the operator export request. This is observational only; it
does not authorize deployment or change matchmaking/CPU policy.
