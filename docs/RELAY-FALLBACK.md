# Relay fallback

Some cabs can't reach each other directly: a player behind carrier-grade NAT (many mobile and some fiber ISPs), or
two players both behind NATs that change ports. Those rooms used to end before the match loaded. With the relay
fallback, the matchmaker runs a small UDP relay and only the pairs that can't connect directly send their game
traffic through it. Everyone else stays direct, so ping is unchanged for them.

## How it works

1. A room forms. The server hosting the room creates a relay session for it with a random session id and one key per
   seat (derived from `relay-secret.bin`).
2. Each card's Client gets its seat's grant with the room view it already polls (`GET /tag/room/{pilotId}`, field
   `relay`; also on its own at `GET /tag/relay/{pilotId}`, same `/tag` secret and card proof) and writes it into that
   cab's game folder (`xinput-hook-relay.txt`). It removes the file when the room is over.
3. The cab's hook registers with the relay from the game's own UDP socket and keeps every pair direct. A pair moves to
   the relay when its direct path fails, when the grant marks it "relay first" (predicted: CGNAT address, no public
   address, or both seats behind port-changing NATs), or when the other cab already relays to it. The relay must list
   the other cab as registered, so a cab with an older Client or hook is never switched.
4. The relay checks each datagram's MAC with the sender's key, re-signs it with the receiver's key and forwards it,
   only between seats of the same live session, within per-seat rate limits.

Cross-server rooms use the hosting server's relay, and only when every server in the room advertises `fed-relay-v1`;
the host sends each home its own seats' part with the commit. Otherwise the room plays direct, exactly as before.
Old servers (no `/tag/relay`), old Clients and old hooks all mean direct play.

## Config (`CardServerConfig.Relay`, on by default)

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Run the relay. |
| `PairTransportEnabled` | `false` | Opt into bounded queued-pair transport leases. Enable only with the matching Client consumer and a hook enforcing grant expiry on both send and receive; see [queued-pair transport](PAIR-TRANSPORT.md). No effect without a relay hub and hole-punch or IPv6 signaling. |
| `Port` | `28093` | UDP port. Open it for UDP in the firewall; without it every pair plays direct. |
| `PublicIp` | `""` | Address cabs send relay traffic to. Empty = `OnlineMatching.StunHost` when it is an IPv4 address. |
| `BindIp` | `""` | Local bind address (empty = any). |
| `SecretFile` | `relay-secret.bin` | Created on first run. |
| `ForwardData` | `false` (since 2026-12-17; was `true`) | Forward relayed game traffic between cabs. `false` = signaling only: the relay socket keeps hole punch coordination, port probing, IPv6 candidate exchange and fast dead-room reporting, but drops every relayed game datagram and never marks a seat "relay first" (`RelayFirstPrediction` has no effect). A pair that can't connect directly or through a hole punch then fails instead of playing through the relay. The startup log adds a `signaling only ... forward=off` line. |
| `RelayFirstPrediction` | `true` | Start predicted pairs on the relay at once. |
| `SessionMaxSeconds` | `1800` | A session ends this long after its room formed. |
| `MaxSessions` | `1024` | Oldest sessions are dropped beyond this. |
| `PacketsPerSecondPerLeg` / `BytesPerSecondPerLeg` | `300` / `98304` | Forwarding limits per sending seat **and per peer it relays to** (a seat that relays to three peers has three budgets). HELLO, KEEPALIVE, punch requests and probes use a separate small control budget and never take game-data budget. Over-budget datagrams are counted; the log shows one `RELAY throttled room=… seat=…` warning per seat at most every 10 s, and the `RELAY end` line carries `dropped=` and `throttled=`. |
| `LogSessions` | `true` | One line per session start and end (room id, seat counts; no addresses). |
| `HolePunch` | `true` | Coordinate hole punches for cabs whose hook has `HolePunch=1` (others are not affected). |
| `ProbePort` | `28094` | Second UDP port (never answers) where cabs send one probe so the relay sees whether their router changes ports. Open it for UDP too. 0 = none (punches without port guessing). |
| `PunchSprayPorts` | `16` | Predicted ports a cab tries for a peer whose router changes ports (0-32). |
| `PunchDelayMs` | `150` | Both cabs punch this long after the relay's go. |
| `Ipv6Signal` | `true` | Pass IPv6 candidates between the cabs of a room whose hooks have `Ipv6Direct=1` (others are not affected). The server needs no IPv6 address. |

## Federated Fes 1on1 starts

Public world 20 with two humans gets one `ROOM-START` summary per participating
server on the first federation tick after 65 seconds. No room, player, peer or
session identifiers, addresses or keys are printed. The matchmaker retains at
most `CurrentRoomMax` pending summaries. A missing value (`-` or `unknown`) is
not proof of failure. Older servers and hooks continue to work with fewer fields.

* `commit`, `fetch`, `end` and `drop` are local elapsed milliseconds from
  relay planning (host) or accepting the commit (home); `peerFetch` uses the
  peer's own origin. `source=local|peer` distinguishes receipt from `cause=report|cancel|unknown`.
  `named=0` means no seat was attributed in the first notice, not no connectivity.
* `relay` says whether export was possible, `mode` is the host's forwarding
  policy, and `grant` is home adoption and its time (acknowledgement time on the
  host). Adoption does not prove the Client installed a grant.
* `reg`, `report`, `tx` and `rx` are first observations for each slot on the
  host clock. `bothRx` is when both hooks had reported a game read. These are
  upper bounds, not exact packet times. `forwarded` is first DATA forwarded by
  the relay, not proof of delivery. Changed measurements ride up to two existing
  signed ticket exchanges, scoped to the committed peer, room and offer.
* The host asks for these observations with registration ACK flag 4. Supporting
  hooks reply approximately once a second until both sides have traffic or the
  window closes: 4 = report, 8 = sent, 16 = game read, 32 = actively sending
  during connection wait. Probes and control ACKs are not game reads.

`CardServerConfig.Relay.OneOnOneStartFail` defaults to **false**. Leave it off
to measure `candidate` without changing game waits. The experimental candidate
requires both homes to confirm fetch, successful grant adoption, both seats
registered and reporting active waits continuously for 10 seconds, no reported
game reads and no forwarded DATA. Missing reports do not count as silence.
Only with both servers opted in can `signal` be set: ACK flag 64 echoes the
current registration sequence in four extra bytes. The hook rechecks freshness,
local traffic and the connection wait before using the existing guarded failure
path. It does not report a dead opponent. No game timeouts, forwarding, queue
or penalty settings are changed. This does not cover an absent grant or hook.

Before enabling, compare successful and failed starts by route and forwarding
mode. Check high-percentile fetch, registration and `bothRx` delays and whether
any candidate later receives game traffic. A recovering candidate is a reason
to keep observation-only mode. Reverting the switch on either server disables
this path for new rooms after restart.

## IPv6 direct (hook `Ipv6Direct=1`)

A cab with a usable global IPv6 address (not Teredo or 6to4) opens a second, IPv6 socket in the game process on the
same port number and adds that address to its HELLO / KEEPALIVE (flags bit 1, 16-byte address, port, and a mask of
the V6_GO messages it already holds). When two cabs of a room both have one, the relay sends each a V6_GO (type 13)
with the other's IPv6 address, a shared start and a pair key (hidden the same way as in PUNCH_GO). Both cabs then
send signed checks to each other over IPv6; once a check is answered, the game's datagrams for that player go over
IPv6, still shown to the game as coming from the IPv4 address it dials. If IPv6 goes quiet, the pair falls back to
IPv4 direct, hole punch or relay exactly as before. No ports need opening (both sides send first, which opens home
firewalls), and the game itself keeps using IPv4. The relay never logs addresses; the session end line counts
`v6seats` and `v6pairs`.

## Hole punch (hook `HolePunch=1`)

Per pair the order is direct, then a coordinated hole punch (at most about 1 s), then the relay. When a pair would go
to the relay and both cabs said they can punch, the cab sends `PUNCH_REQ`; the relay sends `PUNCH_GO` to both cabs (at
most 2 per pair per room, 3 s apart) with a shared start, the other cab's outside address as the relay sees it, its
port step (from the probe port) and a per-pair key hidden with a pad from each cab's own key. Both cabs then send small
signed punch datagrams to each other from the game socket at the same moment, plus up to `PunchSprayPorts` predicted
ports for a router that changes ports. The punch datagrams never reach the game. No answer: the relay, as before.

It helps a port-changing router paired with an ordinary home router, and carrier-grade NAT that keeps one outside port
for every destination. It rarely helps two port-changing routers, and it doesn't help carrier-grade NAT or routers that
pick random ports when the other side also filters by port; those pairs stay on the relay.

## Showing who is on the relay

A seat counts as "on the relay" while game data to or from it went through the relay within the last 10 seconds, so the
mark clears by itself once the pair goes direct or the match is over. Only the server that carries the room's relay can
see this; for a room whose relay is hosted by another server, nothing is sent (absent means direct or unknown, never "no").

- `GET /tag/room/{pilotId}`: each human seat may carry `relayed: true` and `relaySlot` (0-based slot in the room's relay
  session; the hook's relay state names seats `slot + 1`). `relaySlot` is also sent for a room whose relay another server
  hosts, so a Client can match its own cab's relay state to seats.
- `GET /players`: a row may carry `relayed: true` while that player's seat in the current match uses the relay.

Both fields are left out when not true, so older Clients and peers ignore them. They are flags only: no addresses, keys or ids.

### Cabs' own relay reports (works across servers)

A server can only see the relay traffic it carries itself. So each Client also reports what its cabs' hooks say, in the
`self` list of `POST /tag/room/ping`: `{ "sk": <the cab's seat key>, "kind": "relay", "slots": [<relay slots of the peers it
reaches through the relay>] }`. An empty list clears the report at once; otherwise it counts for 10 seconds
(`RelayReportTtl`), so a Client sends it about once a second. The reporting cab and the peers named by `slots` show as
`relayed`, in the room view and on `/players`, on every server of the room.

- Only seats homed on the receiving server are accepted from its own Clients. A claim about another server's seat, or about a
  key that isn't a seat of the room, is ignored.
- Other servers of the room get the reports with the rest of the room's live data. A peer may speak for its own seats (or any
  seat when it is the room's host, which passes on the other homes' reports), never for a seat homed on the receiving
  server.
- The wire stays additive: an older server drops the unknown kind, an older Client never sends it, and nothing is sent when no
  cab has a relay grant.

## Repeat-failure bench

A short room whose cab's traffic went through the relay says nothing about that cab's own connection, so the bench
does not count it (`Matchmaker.RelayedInRoom`, defaulting to the relay's own record).

## Limiter diagnostics

With `Relay.LogSessions`, a throttled warning now identifies the **sampled datagram's** reason:
`PACKETS_ONLY`, `BYTES_ONLY`, or `BOTH`. It includes the pre-debit `packetsLeft`, `bytesLeft`,
`datagramBytes`, and the actual `pps` / `bps` of that bucket. Warnings retain the existing maximum of
one per sending seat per 10 seconds. `dropped=` is that seat's throttle count since its previous warning,
not the count for the sampled reason or direction; use the counters below for exact attribution.

```text
RELAY throttled room=42 seat=0 to=1 dropped=1 reason=BYTES_ONLY packetsLeft=275 bytesLeft=0 datagramBytes=124 pps=300 bps=98304
RELAY checkpoint room=42 reason=drop final=false cumulative=true
RELAY totals room=42 phase=checkpoint cumulative=true ...
RELAY counters room=42 phase=checkpoint cumulative=true seat=0 budget=data to=1 ...
```

`RELAY totals` always preserves aggregate counts and bytes, including healthy rooms. Detailed
`RELAY counters` rows are emitted only for buckets with drops, separately for each sending seat's
**data destination** and its **control** bucket. `packetsOnly`, `bytesOnly`, and `both` are mutually exclusive rejection counts. Unlike the
legacy per-seat `throttled` total, data and control reasons cannot be confused. `authenticated` and
`authenticatedBytes` count MAC-verified input, including replays; `admitted` / `admittedBytes` count
fresh input that passed both token tests, before destination/type validation. `dropped` / `droppedBytes`
include throttles, replays (`replay`) and subsequent destination/type rejections (`other`).
Malformed/unknown-session/bad-MAC input is not attributed to an authenticated seat.
DATA with an out-of-range destination retains the existing control-budget classification.

All byte counters count **whole relay datagrams, including their 16-byte header and 8-byte MAC**,
not just game payload and not IP/UDP overhead. `forwarded` / `forwardedBytes` count game DATA queued
to the peer. `queuedEgress` / `queuedEgressBytes` also include generated control replies; a punch
request can queue two replies. An admitted control message that intentionally has no reply is not a
drop. Neither queued output nor a registration/route flag proves UDP delivery or a played battle.
These are not Azure billing meters.

The first known matchmaker observation emits a non-final **checkpoint** with its actual cause:
`drop`, `dead`, `ended`, `failed`, `noshow`, or `played`. A partial/single-seat `drop` is only an
observation, not a whole-room end. A stronger later cause emits another checkpoint, in that order
(the outcome ordering matches the existing failed/noshow/played ranking); repeated or weaker
observations do not. This bounds checkpoints to at most six per session without adding settings.
Checkpoints apply only to relays hosted here, even when room-end text logging is off.
They neither expire the session nor change
forwarding: late/fallback traffic remains possible. Natural expiry or capacity eviction still emits
the final `RELAY end` and `phase=final` counters. Both phases are **cumulative from session creation**,
not additive windows: do not sum checkpoints and final totals. The first outcome may later be refined;
the checkpoint is an observation, not a success/fault verdict. Without a known room end, only the
existing expiry/eviction summary is available; expiry cleanup still runs on relay traffic/sweep,
not on a newly introduced timer.

Old logs that printed both configured limits with one shared throttle counter cannot retroactively
identify which limit fired. The new sampled token balances and per-bucket reason/byte counters make
future burst diagnosis possible without payload capture, addresses, identities or per-packet logs.
Packet and byte budgets, authentication, replay handling and control limits are unchanged.
