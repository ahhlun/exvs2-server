using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    // Independent from public boot/config identifiers and legacy (potentially identifying) event streams.
    private readonly byte[] _pairDiagKey = RandomNumberGenerator.GetBytes(32);
    private readonly string _pairDiagBoot = Guid.NewGuid().ToString("N");
    private const int PairDiagMax = 8192;
    private const int PairDiagWindowLimit = 256;
    private const double PairDiagWindowSeconds = 60;
    private double? _pairDiagWindowStart;
    private int _pairDiagWindowLines;
    private long _pairDiagSuppressed;
    private readonly Dictionary<uint, string> _pairDiagEpochs = new();
    private readonly Dictionary<uint, (ErrorCode Code, uint Room)> _pairDiagChecks = new();
    private readonly Dictionary<(uint Room, uint Node), (double At, string Cab)> _pairDiagResults = new();
    private readonly Dictionary<string, (string Session, uint Room)> _pairDiagLastSeats = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Unit, HashSet<string>> _pairDiagOnce = new();

    private string DiagTag(string domain, params string[] parts)
    {
        // Length framing prevents tuple collisions even with separators/control characters in supplied identities.
        var framed = domain + string.Concat(parts.Select(p => $"{p.Length}:{p}"));
        return Convert.ToHexString(HMACSHA256.HashData(_pairDiagKey, Encoding.UTF8.GetBytes(framed)))[..24];
    }

    private string DiagEpoch(uint node) => node == 0 ? "unknown" :
        _pairDiagEpochs.TryGetValue(node, out var epoch) ? epoch : DiagTag("unregistered-node", node.ToString());

    private string DiagSessionKind(uint node) => node == 0 ? "unknown" :
        _pairDiagEpochs.ContainsKey(node) ? "issued-batch" : "node-surrogate";

    private string DiagCab(Client? c)
    {
        // No serial-only/source-IP fallback: shared NATs and default serials are not exact cabinet identity.
        if (c == null || string.IsNullOrEmpty(c.PcbSerial) ||
            !System.Net.IPAddress.TryParse(NetDiag.Norm(c.GlobalIpaddress), out var ip) ||
            ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any))
            return "unknown";
        return DiagTag("cab", c.PcbSerial, ip.ToString());
    }

    private string DiagPair(IEnumerable<Client> clients)
    {
        var tags = clients.Select(DiagCab).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        return tags.Length == 2 && tags.All(t => t != "unknown") && tags[0] != tags[1]
            ? DiagTag("pair", tags) : "unknown";
    }

    private void DiagWrite(Dictionary<string, object?> fields, double now)
    {
        var sink = Log;
        if (sink == null) return;
        // All callers hold _gate. Use their server monotonic time, never an incoming payload clock.
        var at = double.IsFinite(now) ? now : _pairDiagWindowStart ?? 0;
        if (_pairDiagWindowStart is not double start)
            _pairDiagWindowStart = at;
        else if (at - start >= PairDiagWindowSeconds)
        {
            var suppressed = _pairDiagSuppressed;
            var attempted = _pairDiagWindowLines;
            _pairDiagWindowStart = at;
            _pairDiagWindowLines = 0;
            _pairDiagSuppressed = 0;
            if (suppressed > 0)
                DiagWrite(new()
                {
                    ["event"] = "suppression-summary", ["request"] = "none", ["evidence"] = "server-state",
                    ["decision"] = "event-budget-exceeded", ["suppressed"] = suppressed,
                    ["previous_window_start_s"] = DiagSeconds(start), ["attempted_lines"] = attempted,
                    ["window_seconds"] = PairDiagWindowSeconds, ["line_limit"] = PairDiagWindowLimit,
                }, now);
        }
        if (_pairDiagWindowLines >= PairDiagWindowLimit)
        {
            if (_pairDiagSuppressed < long.MaxValue) _pairDiagSuppressed++;
            return;
        }
        // Failed sink attempts and the rollover summary consume the same budget; never retry or replay.
        _pairDiagWindowLines++;
        fields["v"] = 1;
        fields["boot"] = _pairDiagBoot;
        fields["received_utc"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        fields["at_s"] = double.IsFinite(now) ? Math.Round(now, 3) : null;
        fields["game_reason"] = "unknown";
        fields["pair_practice_search"] = PairPracticeSearch;
        fields["pair_never_cpu"] = PairNeverCpu;
        fields["hold_pairs_without_cpu"] = HoldPairsWithoutCpu;
        fields["no_cpu_partner"] = NoCpuPartner;
        fields["pair_reunion_enabled"] = PairReunionEnabled;
        fields["pair_reunion_window_s"] = DiagSeconds(PairReunionWindowSeconds);
        fields["pair_reentry_hold_s"] = DiagSeconds(PairReentryHoldSeconds);
        fields["cpu_partner_cancel_s"] = DiagSeconds(CpuPartnerCancelSeconds);
        fields["continue_policy"] = ContinuePairMode.ToString();
        fields["continue_scope"] = ContinuePairScope.ToString();
        fields["continue_seconds"] = DiagSeconds(ContinuePairSeconds);
        fields["continue_after_cpu_seconds"] = DiagSeconds(ContinuePairAfterCpuSeconds);
        var line = "PAIR-DIAG " + JsonSerializer.Serialize(fields);
        // Only the diagnostics sink is isolated. Never hide exceptions from the matchmaker's business logic.
        try { sink(line); }
        catch (Exception) { /* Best effort; do not recurse into a failing logger. */ }
    }

    private static double? DiagSeconds(double value) => double.IsFinite(value) ? Math.Round(value, 3) : null;

    private double? DiagSinceResult(uint room, uint node, string cab, double now) =>
        cab != "unknown" && _pairDiagResults.TryGetValue((room, node), out var result) && result.Cab == cab
            ? DiagSeconds(Math.Max(0, now - result.At)) : null;

    private void DiagUnit(string ev, string request, string decision, Unit t, double now, uint caller = 0,
        bool once = false)
    {
        if (Log == null || (once && !_pairDiagOnce.GetOrCreateValue(t).Add($"{ev}:{request}:{decision}:{caller}"))) return;
        var humans = t.Humans.ToList();
        var me = humans.FirstOrDefault(c => c.NodeId == caller);
        var oldRooms = humans.Select(c => _lastSideByNode.TryGetValue(c.NodeId, out var old) && old.Room != t.Room?.RoomId &&
                _rooms.TryGetValue(old.Room, out var tr) && tr.Humans.Any(h => h.NodeId == c.NodeId &&
                    DiagCab(h) != "unknown" && DiagCab(h) == DiagCab(c)) ? old.Room : 0)
            .Where(r => r != 0).Distinct().ToArray();
        DiagWrite(new()
        {
            ["event"] = ev, ["request"] = request, ["decision"] = decision,
            ["evidence"] = request == "none" ? "server-state" : "incoming-request",
            ["cab"] = DiagCab(me), ["session"] = DiagEpoch(caller),
            ["session_kind"] = DiagSessionKind(caller),
            ["role"] = me == null ? "unknown" : humans.Count == 1 ? "solo" : caller == t.LeaderNode ? "leader" : "member",
            ["pair"] = DiagPair(humans), ["human_count"] = humans.Count,
            ["partner"] = t.HasCpuPartner ? "cpu" : humans.Count == 2 ? "human" : "missing",
            ["members"] = humans.Select(c =>
            {
                var cab = DiagCab(c);
                var hasOld = cab != "unknown" && _pairDiagLastSeats.TryGetValue(cab, out var lastSeat) &&
                    lastSeat.Room != t.Room?.RoomId;
                var old = hasOld ? _pairDiagLastSeats[cab] : default;
                var resultRoom = _lastSideByNode.TryGetValue(c.NodeId, out var side) ? side.Room : 0;
                return new
                {
                    cab, session = DiagEpoch(c.NodeId), session_kind = DiagSessionKind(c.NodeId),
                    previous_session = hasOld ? old.Session : "unknown",
                    previous_room = hasOld ? (uint?)old.Room : null,
                    previous_link = hasOld ? "exact-serial-global-tuple" : "unknown",
                    since_result_s = DiagSinceResult(resultRoom, c.NodeId, cab, now),
                };
            }).ToArray(),
            ["room"] = t.Room?.RoomId, ["old_rooms"] = oldRooms, ["world"] = t.World,
            ["elapsed_s"] = DiagSeconds(Math.Max(0, now - t.Created)),
            ["timeout_s"] = DiagSeconds(t.Timeout), ["continue_pair"] = t.ContinuePair,
            ["recent_teammates"] = t.RecentTeammates, ["after_cpu_room"] = t.AfterCpuRoom,
        }, now);
    }

    private void DiagRememberRoom(Unit u, Room room)
    {
        if (Log == null) return;
        DiagUnit("room-assigned", "none", "matched", u, room.At);
        if (_pairDiagLastSeats.Count + u.Humans.Count() > PairDiagMax) _pairDiagLastSeats.Clear();
        foreach (var c in u.Humans)
        {
            var cab = DiagCab(c);
            if (cab != "unknown") _pairDiagLastSeats[cab] = (DiagEpoch(c.NodeId), room.RoomId);
        }
    }

    private void DiagIssued(IReadOnlyList<uint> ids, double now)
    {
        if (Log == null) return;
        if (_pairDiagEpochs.Count + ids.Count > PairDiagMax) _pairDiagEpochs.Clear();
        var epoch = ids.Count == 0 ? "unknown" : DiagTag("issued-batch", ids[0].ToString());
        foreach (var id in ids.Take(PairDiagMax)) _pairDiagEpochs[id] = epoch;
        DiagWrite(new()
        {
            ["event"] = "registration", ["request"] = "IssueNodeId", ["evidence"] = "incoming-request",
            ["session"] = epoch, ["cab"] = "unknown", ["decision"] = "issued", ["count"] = ids.Count,
        }, now);
    }

    private void DiagAbandoned(RoomTrack tr, Client h, IReadOnlyList<uint> ids, double now)
    {
        if (Log == null) return;
        DiagWrite(new()
        {
            ["event"] = "registration-old-seat", ["request"] = "IssueNodeId",
            ["evidence"] = "source-address-heuristic", ["decision"] = "abandoned-reregister",
            ["cab"] = DiagCab(h), ["old_session"] = DiagEpoch(h.NodeId),
            ["new_session"] = ids.Count == 0 ? "unknown" : DiagEpoch(ids[0]),
            ["room"] = tr.Room.RoomId, ["elapsed_s"] = DiagSeconds(Math.Max(0, now - tr.Room.At)),
            ["identity_link"] = "unknown", ["human_count"] = tr.Humans.Count,
        }, now);
    }

    // Called at the incoming result boundary, not a claim that persistence or a game button was observed.
    internal void NotePairResult(nue.protocol.exvs.Request.SaveVsmOnResult save, double now)
    {
        if (Log == null || save?.Result == null) return;
        lock (_gate)
        {
            var r = save.Result;
            _rooms.TryGetValue(r.RoomId, out var tr);
            var matches = tr?.Humans.Where(h => save.PilotId != 0 &&
                tr.AmByNode.GetValueOrDefault(h.NodeId) == save.PilotId).ToList();
            var me = matches?.Count == 1 ? matches[0] : null;
            var node = me?.NodeId ?? 0;
            if (node != 0)
            {
                if (_pairDiagResults.ContainsKey((r.RoomId, node))) return;
                if (_pairDiagResults.Count >= PairDiagMax) _pairDiagResults.Clear();
                _pairDiagResults[(r.RoomId, node)] = (now, DiagCab(me));
            }
            var group = tr?.Room.Clients.FirstOrDefault(c => c.Client.NodeId == node)?.GroupId;
            var side = tr?.Room.Clients.Where(c => group != null && c.GroupId == group && Unit.IsHuman(c.Client))
                .Select(c => c.Client).ToArray() ?? Array.Empty<Client>();
            var partnerMatches = tr?.Humans.Where(h => h.NodeId != node && r.Partner is { CpuFlag: 0 } &&
                r.Partner.PilotId != 0 && tr.AmByNode.GetValueOrDefault(h.NodeId) == r.Partner.PilotId &&
                side.Any(c => c.NodeId == h.NodeId)).Count() ?? 0;
            _byNode.TryGetValue(node, out var unit);
            DiagWrite(new()
            {
                ["event"] = "result", ["request"] = "SaveVsmOnResult", ["evidence"] = "incoming-result-claim",
                ["decision"] = "observed-not-persistence-ack", ["room"] = r.RoomId,
                ["cab"] = DiagCab(me), ["session"] = DiagEpoch(node),
                ["session_kind"] = DiagSessionKind(node),
                ["role"] = me == null || unit == null ? "unknown" : unit.Humans.Count() == 1
                    ? "solo" : node == unit.LeaderNode ? "leader" : "member",
                ["identity_link"] = me == null ? "unknown" : "unique-room-pilot-claim",
                ["pair"] = me == null ? "unknown" : DiagPair(side),
                ["partner"] = r.Partner == null ? "missing" : r.Partner.CpuFlag != 0 ? "cpu" : "human",
                ["partner_link"] = me != null && partnerMatches == 1 ? "same-side-room-pilot-claim" : "unknown",
                ["win"] = r.WinFlag, ["human_count"] = tr?.Humans.Count,
                ["elapsed_s"] = tr == null ? null : DiagSeconds(Math.Max(0, now - tr.Room.At)),
            }, now);
        }
    }

    private void DiagSeatEnd(RoomTrack tr, uint node, double now, string reason)
    {
        if (Log == null) return;
        var h = tr.Humans.FirstOrDefault(c => c.NodeId == node);
        var (decision, request, evidence) = reason switch
        {
            "abandoned-reregister" => ("abandoned-reregister", "IssueNodeId", "source-address-heuristic"),
            _ when reason.StartsWith("reentry", StringComparison.Ordinal) => ("reentry", "EntryMatching", "lifecycle-inference"),
            _ when reason.StartsWith("cancel", StringComparison.Ordinal) => ("incoming-cancel", "CancelMatching", "incoming-request"),
            _ when reason.StartsWith("timeout", StringComparison.Ordinal) => ("room-retention-timeout", "none", "server-state"),
            _ => ("other-seat-end", "none", "server-state"),
        };
        DiagWrite(new()
        {
            ["event"] = "seat-end", ["request"] = request, ["evidence"] = evidence, ["decision"] = decision,
            ["cab"] = DiagCab(h), ["session"] = DiagEpoch(node), ["room"] = tr.Room.RoomId,
            ["elapsed_s"] = DiagSeconds(Math.Max(0, now - tr.Room.At)),
            ["since_result_s"] = DiagSinceResult(tr.Room.RoomId, node, DiagCab(h), now),
        }, now);
    }

    private void DiagCheck(uint node, double now, (ErrorCode Code, Room? Room, uint ApplyId) answer)
    {
        if (Log == null) return;
        lock (_gate)
        {
            var value = (answer.Code, answer.Room?.RoomId ?? 0);
            if (_pairDiagChecks.TryGetValue(node, out var old) && old == value) return;
            if (_pairDiagChecks.Count >= PairDiagMax) _pairDiagChecks.Clear();
            _pairDiagChecks[node] = value;
            var decision = answer.Room != null ? "room-returned" : answer.Code == ErrorCode.Success ? "wait" :
                answer.Code == ErrorCode.MatchCanceled ? "match-canceled" : "no-entry";
            if (_byNode.TryGetValue(node, out var t))
                DiagUnit("check-transition", "CheckMatching", decision, t, now, node);
            else
                DiagWrite(new()
                {
                    ["event"] = "check-transition", ["request"] = "CheckMatching", ["evidence"] = "server-state",
                    ["decision"] = decision, ["session"] = DiagEpoch(node), ["cab"] = "unknown",
                    ["role"] = "unknown", ["room"] = answer.Room?.RoomId,
                }, now);
        }
    }

    private void DiagDrop(Unit t, double now, string? reason)
    {
        var decision = reason switch
        {
            "matching timeout" => "matching-timeout",
            "stopped polling (stale)" => "stale",
            "replaced by re-entry" => "reentry-replaced",
            "same cabinet entered again" => "cabinet-reentry-replaced",
            null => "retention-expired",
            _ when reason.StartsWith("cancelled", StringComparison.Ordinal) => "incoming-cancel",
            _ when reason.StartsWith("continue pair: no free", StringComparison.Ordinal) ||
                   reason.StartsWith("held pair: no free", StringComparison.Ordinal) => "no-free-cpu-standin-node",
            _ when reason.StartsWith("continue pair:", StringComparison.Ordinal) => "continue-pair-timeout",
            _ when reason.StartsWith("CPU-partner entry:", StringComparison.Ordinal) => "cpu-partner-timeout",
            _ when reason.StartsWith("netcode check:", StringComparison.Ordinal) => "netcode-guard",
            _ => "other-server-drop",
        };
        DiagUnit("unit-end", "none", decision, t, now);
    }
}
