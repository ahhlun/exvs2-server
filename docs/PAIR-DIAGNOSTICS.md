# Post-result pair diagnostics (server)

`PAIR-DIAG ` messages contain one JSON object (`v: 1`) on the existing matchmaker
log sink. They are observational: no queue, timeout, CPU, identity, friend,
response, or configuration policy is changed. No new network destination, file,
database table, endpoint, or configuration switch is introduced. Exceptions from
**these diagnostic sink calls only** are swallowed without recursively logging.
This does not retrofit failure isolation or privacy onto older log streams.

Installing this source is not authorization to deploy/activate diagnostics.
Agree on a compatible server/client deployment separately; a stock build without
this instrumentation cannot produce these records. Do not change human-only or
relay policy merely to obtain a trace.

## Correlation and evidence

* `boot` is a random matchmaker-instance scope (normally the singleton's process
  lifetime). `at_s` is monotonic server time; `received_utc` is server observation
  time, **not** game time or proof that a response reached a cabinet.
* `cab` is a 96-bit, process-keyed HMAC of the length-framed **serial + normalized
  advertised global IP tuple**. The random key stays only in memory. Missing
  serial/address yields `unknown`; there is no serial-only, source-IP, nearby
  timestamp, pilot-neighbour, or opponent fallback. The tuple is an observed
  cabinet descriptor, not authentication or proof of a physical person. Cloned
  descriptors behind one NAT cannot be distinguished; changed advertised IPs
  intentionally break cabinet continuity. Raw serials/IPs/IDs are never emitted
  by this stream, even if they contain separators/control characters.
* `session` is an opaque IssueNodeId **batch epoch**, not a card login/session
  token or a credit counter. `session_kind: issued-batch` means its batch was
  observed; `node-surrogate` means only an opaque node correlation is available.
  No raw node/apply/card/pilot ID or game session token is output. `unknown` is
  explicit where correlation is unavailable.
* `pair` is a keyed, order-independent short correlation of exactly two distinct
  known human cabinet tags. It is not the game's tag/team ID or an identity
  credential. `members` contains each human's opaque cabinet/session, previous
  room/session (if the exact tuple was seen), and optional `since_result_s`.
  `previous_link: exact-serial-global-tuple` describes descriptor equality only,
  **not** why a new IssueNodeId was requested.
* `old_rooms` uses node + exact cabinet tuple against retained room seats. Result
  identity requires a **unique** nonzero incoming pilot claim in that recorded
  room's local roster; `identity_link: unique-room-pilot-claim` and
  `evidence: incoming-result-claim` deliberately do not say authenticated/persisted.
  `partner_link` additionally requires a unique reported human partner on the
  **same side**, never an opponent. Unknown/duplicate claims stay unknown.
* `role` is `leader`/`member` of a known two-human **entry**, `solo` for a single
  human entry, otherwise `unknown`. It is not a guess about a game button or the
  eventual leader of a solo partner-recruit search.
* Every record has `game_reason: unknown`. The protocol does not tell this server
  which continue/quit/new-credit button was pressed, whether someone deliberately
  abandoned a cabinet, or the game's internal partner-continuation timeout.

## Boundaries and fields

| `event` | Meaning |
|---|---|
| `result` | Incoming SaveVsmOnResult, both win and loss, including practice/unknown rooms. `win`/`partner` are reported claims. `observed-not-persistence-ack` does not replace the unchanged empty Success response or persistence validation. |
| `entry` / `entry-answer` | Incoming EntryMatching and queued/room-assigned answer path. `human_count`, `partner: human/cpu/missing`, `pair`, `members`, `world`, `old_rooms`, and `room` distinguish intact-duo, CPU-partner and solo entries. |
| `entry-guard` | Zero node, foreign cabinet owning node, invalid pair/1on1 team, room retry, loading-room hold, netcode refusal, cancel-grace resume or existing-search merge. These are actual code branches, not inferred game actions. |
| `registration` | Incoming IssueNodeId: new opaque batch epoch and count, cabinet unknown. |
| `registration-old-seat` | Existing abandoned-reregister branch, with `room`, `old_session`, `new_session`, old seat's `cab`, elapsed room time. **`evidence: source-address-heuristic`, `identity_link: unknown`**: source matching can implicate multiple seats on one NAT; it does not identify which old cabinet requested the new batch. A subsequent exact-tuple entry is separate evidence. |
| `cancel` | Incoming CancelMatching: leader/member, old-apply rejection, grace swallow, search drop, unfetched-room dissolution, fetched-seat end, or no active unit. `unit-end` alone is not proof of an incoming cancel; use this event. |
| `source-guard` | CheckMatching/CancelMatching refused by the existing source-binding guard; no source address is output. |
| `check-transition` | First/changed CheckMatching answer: wait, room returned, canceled, no entry. Not each poll. A canceled/no-entry answer alone cannot identify its cause. |
| `partner-wait` / `policy-guard` | Existing partner-wait threshold and human-only hold overriding CPU fallback, or actual continue-pair CPU fallback branch. Not evidence of a game-side timeout. |
| `reunion` | Opt-in exact local previous-team opportunity: `holding` (attempt), `reunited`, `expired`, `ineligible` or `incompatible`. `previous_room`, `elapsed_s`, `window_s`, and `human_count` describe the bounded server decision. `prior_pair` uses a separate keyed previous-team domain (room + retained nodes); a reunited event also supplies the ordinary cabinet `pair` tag for assignment/fetch/result correlation. No raw identities are emitted. `reunited` is Unit/ticket synthesis, not game acceptance or battle success. |
| `reunion-fetch` | `room-return-prepared` once per reconstructed poller; `both-room-fetch-requests` once both local members have requested the assigned room. This observes requests and prepared responses, not network delivery, partner-state acceptance or battle completion. |
| `reunion-room-end` | `no-show`: existing room no-show logic dropped a room involving this reconstructed unit. No missing line proves success (the stream is best effort; with relay off a normal team leader fetch can count for its unit). |
| `unit-end` / `seat-end` | Server stale/timeout/reentry/cancel/retention decisions, fixed safe reason labels and elapsed time. `other-server-drop`/`other-seat-end` means no more specific diagnostic label was available. |
| `suppression-summary` | Diagnostic-only global event budget exhausted in the previous fixed window: suppressed log-attempt count, previous window start, attempted lines, 60-second window and 256-line limit. No request identities or payload fields. |

`request` names the triggering incoming command or `none` for server lifecycle
observations; `evidence` separates incoming requests/claims, server state, and
heuristics. A downstream `unit-end` is a server action; the separate `cancel`
record establishes its incoming-request provenance. Timers use seconds:
`elapsed_s`, `timeout_s`, optional `since_result_s`. Nonfinite values become null.
Configuration snapshots include `pair_practice_search`, `pair_never_cpu`,
`hold_pairs_without_cpu`, `no_cpu_partner`, `continue_policy`, `continue_scope`,
`continue_seconds`, `continue_after_cpu_seconds`, `pair_reunion_enabled`,
`pair_reunion_window_s`, `pair_reentry_hold_s`, `cpu_partner_cancel_s`. These report policy, not a
change to it: a configured CPU fallback does not imply it ran when human-only
policy overrode it.

Repeated unchanged polls are suppressed. Threshold/hold decisions are once per
unit/caller/decision; duplicate identified room-seat results are suppressed.
Incoming entries/cancels/registrations are boundaries, not periodic summaries.
The entire new stream additionally permits **256 sink attempts per fixed
60-second window per Matchmaker**, including unknown results and changed requests.
Windows begin on the first diagnostic attempt, use server-supplied monotonic time
(never a request payload clock), and advance on the first subsequent attempt at
least 60 seconds later. Older/nonfinite event times cannot rewind/reset the budget.
Excess diagnostic events are discarded, never business requests. On rollover,
one `suppression-summary` is attempted if the preceding window suppressed events;
it consumes a slot in the new window, followed by the triggering event. Failed
sink attempts also consume slots. There is no timer, retry, deferred replay, new
configuration, or change to business rate limits. Normal traffic below the cap
is unchanged; a busy stream can lose otherwise important boundary records and
deduplicated events are not later replayed. Summary counts saturate at Int64.MaxValue.
Diagnostic maps are capped at 8192 entries and reset at capacity; unit-once state
is weakly held. Correlation/deduplication can therefore reset after sustained
churn. Records are best effort and unavailable before installation, without a
sink, after sink failures, after restart, or outside retained room/batch history.
Result logging does not extend business room retention. No missing record proves
that a cabinet did not act. The separately authorized bounded reunion feature
can synthesize an intact team only from exact retained local roster evidence and
two eligible incoming entries; diagnostics cannot supply missing identity or a
not-reported game reason.

## Operator export request

After an explicitly approved compatible deployment, request a short window of
**only validated PAIR-DIAG JSON message objects**, starting before the result and
ending after the next entry/registration/cancel or observed gap. Preserve version,
boot, room, UTC, opaque cabinet/session/pair fields, outcomes and policy snapshots.
Include a normal continuation for comparison if available. Ask for build/version,
clock synchronization/UTC offset uncertainty and whether logs were incomplete.
Do not request names, cards, pilot IDs, tokens, addresses or payloads.

Filter the *logical log message* beginning `PAIR-DIAG `, parse its JSON and verify
`v: 1` and the schema above. Never export surrounding request/NET/ROOM-END logs,
full log lines with host metadata, multiline payload blocks, screenshots, config
files or a mere nearby-text match. Those older streams can contain private data
and untrusted control characters. Keep originals local; review the projected
JSON before sharing privately with authorized operators. Do not upload incident
logs/screenshots or real cabinet descriptors to a source issue/PR.

Client `post-match observationv1` has independent local boot/cab/session/episode
counters. **Only room ID + UTC observation window** may join cross-host evidence;
never compare client counters to server opaque tags. Allow clock skew and request
transit delay; retain ambiguous joins rather than assigning a nearby opponent.
This joins room-level observations only; it cannot assign a client-local cabinet
to a particular server cabinet tag or side.
Client AfterResultMs is a local duration. Its first register/preload/load/charge,
practice-result/communication and error-to-success observations do not observe
MMS IssueNodeId or a Continue button. Missing optional fields/reasons remain
unknown. Room IDs can repeat across server boots, so retain server boot and time.

## Local verification

Run `dotnet test Tests\Matchmaking.Tests\Matchmaking.Tests.csproj` and
`dotnet test Tests\Server.Tests\Server.Tests.csproj --filter FullyQualifiedName~OnlineResultSaveTests`
(add `-p:LinuxHost=true` for a non-Windows host). Tests use synthetic descriptors,
cover result/continue correlation and privacy, ambiguous registration vs later
exact tuple linkage, cancel/stale/timeout/guard separation, bounded polls and
throwing diagnostic sinks. No real cabinet or external service is needed.
