using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

public sealed partial class Matchmaker
{
    /// <summary>Legacy first-cab hold (0 = off). Config default 6 seconds; unchanged when reunion is disabled.</summary>
    public double PairReentryHoldSeconds { get; set; }

    /// <summary>Experimental CPU-to-human partner reconstruction; requires controlled cabinet validation. Default off.</summary>
    public bool PairReunionEnabled { get; set; }
    /// <summary>One-shot experimental reunion window from the first accepted re-entry. Used only when enabled.</summary>
    public double PairReunionWindowSeconds { get; set; } = 15;

    private readonly Dictionary<uint, (uint Mate, uint Room, double At)> _legacyPairMateByNode = new();
    private sealed record PairSeat(uint Node, uint Pilot, string Serial, string Global, string? Source);
    private sealed class PreviousPair
    {
        public required PairSeat A, B;
        public uint Room;
        public double At;
        public double? FirstEntry;
        public bool Used;
        public PairSeat Seat(uint node) => A.Node == node ? A : B;
        public uint Mate(uint node) => A.Node == node ? B.Node : A.Node;
    }

    // Both nodes reference the same one-shot window; retries cannot start another window for this room.
    private readonly Dictionary<uint, PreviousPair> _pairMateByNode = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Unit, Dictionary<uint, uint>> _reunionApplies = new();

    public int PairReentryHoldCount { get; private set; }
    public int PairReentryHoldExpiredCount { get; private set; }

    private void NotePairMates(Unit u, Room room)
    {
        if (!PairReunionEnabled)
        {
            NoteLegacyPairMates(u, room);
            return;
        }
        foreach (var n in u.NodeIds) InvalidateReunion(n);
        if (PairReunionWindowSeconds <= 0 || u.Remote != null || u.Pair || u.OneOnOne ||
            u.Slots != TeamSlots || !u.Clients.All(Unit.IsHuman)) return;
        var a = u.Clients[0]; var b = u.Clients[1];
        if (a.NodeId == 0 || b.NodeId == 0 || a.NodeId == b.NodeId || room.IsForeign(a) || room.IsForeign(b) ||
            AmOf(u, a) == 0 || AmOf(u, b) == 0 || AmOf(u, a) == AmOf(u, b) ||
            string.IsNullOrEmpty(a.PcbSerial) || string.IsNullOrEmpty(b.PcbSerial) ||
            string.IsNullOrEmpty(NetDiag.Norm(a.GlobalIpaddress)) || string.IsNullOrEmpty(NetDiag.Norm(b.GlobalIpaddress))) return;
        var side = room.Clients.Where(rc => u.NodeIds.Contains(rc.Client.NodeId)).ToList();
        if (side.Count != 2 || side[0].GroupId != side[1].GroupId) return;
        PairSeat Seat(Client c) => new(c.NodeId, AmOf(u, c), c.PcbSerial, NetDiag.Norm(c.GlobalIpaddress),
            u.SourceByNode.GetValueOrDefault(c.NodeId));
        var pair = new PreviousPair { A = Seat(a), B = Seat(b), Room = room.RoomId, At = room.At };
        _pairMateByNode[a.NodeId] = _pairMateByNode[b.NodeId] = pair;
        if (_pairMateByNode.Count > LastRoomMax)
            foreach (var k in _pairMateByNode.OrderBy(kv => kv.Value.At).Take(_pairMateByNode.Count - LastRoomMax)
                         .Select(kv => kv.Key).ToList())
            {
                _pairMateByNode[k].Used = true;
                _pairMateByNode.Remove(k);
            }
    }

    private void InvalidateReunion(uint node)
    {
        if (_pairMateByNode.TryGetValue(node, out var pair)) pair.Used = true;
    }

    private static bool BrokenPairEntry(Unit u) =>
        u.Remote == null && !u.Pair && !u.OneOnOne && u.Slots == TeamSlots && u.HasCpuPartner &&
        u.Humans.Count() == 1 && u.Entry != null;

    private bool PairSeatMatches(Unit u, PreviousPair pair)
    {
        var c = u.Humans.Single();
        var s = pair.Seat(c.NodeId);
        return c.NodeId == s.Node && AmOf(u, c) == s.Pilot && c.PcbSerial == s.Serial &&
            NetDiag.Norm(c.GlobalIpaddress) == s.Global &&
            (s.Source == null || u.SourceByNode.GetValueOrDefault(c.NodeId) == s.Source) &&
            _lastSideByNode.TryGetValue(c.NodeId, out var last) && last.Room == pair.Room &&
            _byNode.TryGetValue(c.NodeId, out var owner) && ReferenceEquals(owner, u);
    }

    private bool ReunionEligible(Unit u, double now) =>
        u.Room == null && u.Reserved == null && _queue.Contains(u) && BrokenPairEntry(u) &&
        now >= u.Created && now - u.Created < u.Timeout && now - u.LastSeen <= StaleAfter &&
        !u.SeenByNode.Values.Any(at => now - at > StaleAfter) &&
        !Lagging(u, now) && !IsQuarantinedUnit(u, now) && NetcodeGateOf(u) == NetcodeRefusal.None;

    // Called only for accepted entries, before any matching/export. Invalid shapes consume the old opportunity too.
    private void NoteReunionEntry(Unit u, double now)
    {
        if (!PairReunionEnabled) return;
        foreach (var c in u.Humans)
        {
            foreach (var old in _pairMateByNode.Values.Distinct())
                if ((old.A.Node != c.NodeId && old.A.Serial == c.PcbSerial && old.A.Global == NetDiag.Norm(c.GlobalIpaddress)) ||
                    (old.B.Node != c.NodeId && old.B.Serial == c.PcbSerial && old.B.Global == NetDiag.Norm(c.GlobalIpaddress)))
                    old.Used = true;
            if (!_pairMateByNode.TryGetValue(c.NodeId, out var pair) || pair.Used) continue;
            if (!BrokenPairEntry(u) || !PairSeatMatches(u, pair) || now < pair.At || now - pair.At > ContinuePairWindow)
            {
                pair.Used = true;
                continue;
            }
            pair.FirstEntry ??= now;
        }
    }

    private bool HeldForTeammate(Unit t, double now)
    {
        if (!PairReunionEnabled) return LegacyHeldForTeammate(t, now);
        if (!double.IsFinite(PairReunionWindowSeconds) || PairReunionWindowSeconds <= 0 || !BrokenPairEntry(t) ||
            !_pairMateByNode.TryGetValue(t.LeaderNode, out var pair) || pair.Used || pair.FirstEntry is not double start)
            return false;
        if (now < start || now - start >= PairReunionWindowSeconds)
        {
            pair.Used = true;
            PairReentryHoldExpiredCount++;
            ReunionDiagnostic(t, pair, now, "expired");
            return false;
        }
        if (!ReunionEligible(t, now) || !PairSeatMatches(t, pair))
        {
            pair.Used = true;
            ReunionDiagnostic(t, pair, now, "ineligible");
            return false;
        }
        if (_byNode.TryGetValue(pair.Mate(t.LeaderNode), out var mate) && mate.Room == null &&
            (!ReunionEligible(mate, now) || !PairSeatMatches(mate, pair) ||
             t.Key != mate.Key || t.CustomRoomId != mate.CustomRoomId || !Compatible(t, mate, now)))
        {
            pair.Used = true;
            ReunionDiagnostic(t, pair, now, "incompatible");
            return false;
        }
        if (t.ReentryHold == 0)
        {
            t.ReentryHold = 1;
            PairReentryHoldCount++;
            ReunionDiagnostic(t, pair, now, "holding");
        }
        return true;
    }

    private void TryReunitePairs(double now)
    {
        if (!PairReunionEnabled) return;
        foreach (var a in _queue.ToList())
        {
            if (!HeldForTeammate(a, now) || !_pairMateByNode.TryGetValue(a.LeaderNode, out var pair) ||
                !_byNode.TryGetValue(pair.Mate(a.LeaderNode), out var b) || !ReunionEligible(b, now) ||
                !PairSeatMatches(b, pair) || a.Key != b.Key || a.CustomRoomId != b.CustomRoomId ||
                !Compatible(a, b, now) || NetDiag.SameCabinet(a.Clients[0], b.Clients[0])) continue;

            // Build a real all-human team ticket, not a CPU ticket with a changed node set. The MMS answer
            // identifies each requester by node and carries its own apply counter; no leader field is on the wire.
            var entry = ProtoBuf.Serializer.DeepClone(a.Entry!);
            entry.Groups.Clear();
            entry.Groups.Add(new Request.EntryMatching.Group
            {
                Client = ProtoBuf.Serializer.DeepClone(b.Clients[0]),
                Player = ProtoBuf.Serializer.DeepClone(b.Players[0]),
            });
            entry.BlBanapassportAmIds = a.BlAm.Union(b.BlAm).ToArray();
            entry.BlLocIds.Clear();
            entry.BlLocIds.AddRange(a.BlLoc.Union(b.BlLoc));
            var team = Unit.From(entry, Math.Min(a.Created, b.Created));
            team.LastSeen = Math.Min(a.LastSeen, b.LastSeen);
            team.Timeout = Math.Min(a.Created + a.Timeout, b.Created + b.Timeout) - team.Created;
            team.Realms.UnionWith(a.Realms);
            team.Realms.UnionWith(b.Realms);
            team.ShopTag = a.ShopTag;
            team.RoomGone = a.RoomGone || b.RoomGone;
            // Entry() adds store scoping after Unit.From.
            team.Key = a.Key;
            team.MergeKey = a.MergeKey;
            team.PracticeFrom = Math.Max(a.PracticeFrom, b.PracticeFrom);
            team.RecentTeammates = true;
            team.ContinuePair = true;
            team.AfterCpuRoom = IsAfterCpuRoom(team, now);
            foreach (var u in new[] { a, b })
            {
                team.SeenByNode[u.LeaderNode] = u.SeenByNode.GetValueOrDefault(u.LeaderNode, u.LastSeen);
                foreach (var kv in u.SourceByNode) team.SourceByNode[kv.Key] = kv.Value;
            }
            pair.Used = true;
            _reunionApplies.Add(team, new() { [a.LeaderNode] = a.ApplyId, [b.LeaderNode] = b.ApplyId });
            var index = _queue.IndexOf(a);
            _queue.Remove(a);
            _queue.Remove(b);
            _queue.Insert(Math.Min(index, _queue.Count), team);
            foreach (var n in team.NodeIds) _byNode[n] = team;
            ReunionDiagnostic(team, pair, now, "reunited");
        }
    }

    private uint ApplyFor(Unit u, uint node) =>
        _reunionApplies.TryGetValue(u, out var applies) ? applies.GetValueOrDefault(node, u.ApplyId) : u.ApplyId;

    private bool TryResumeReunion(Unit incoming, double now, out ErrorCode code)
    {
        code = ErrorCode.Success;
        if (!PairReunionEnabled || !_byNode.TryGetValue(incoming.LeaderNode, out var old) || !_reunionApplies.TryGetValue(old, out _) ||
            (old.Room != null && RoomIsTornDown(old.Room))) return false;
        var node = incoming.LeaderNode;
        if (BindNodesToSource && old.SourceByNode.TryGetValue(node, out var source) &&
            incoming.SourceByNode.GetValueOrDefault(node) is string received && received != source)
        {
            DiagUnit("source-guard", "EntryMatching", "refused-source-mismatch", old, now, node, once: true);
            code = ErrorCode.ErrDuplicateEntry;
            return true;
        }
        if (incoming.ApplyId != ApplyFor(old, node) || !BrokenPairEntry(incoming) ||
            incoming.Key != old.Key || incoming.CustomRoomId != old.CustomRoomId ||
            old.Humans.All(c => c.NodeId != node || c.PcbSerial != incoming.Clients[0].PcbSerial ||
                NetDiag.Norm(c.GlobalIpaddress) != NetDiag.Norm(incoming.Clients[0].GlobalIpaddress) ||
                AmOf(old, c) != AmOf(incoming, incoming.Clients[0]))) return false;
        old.LastSeen = now;
        old.SeenByNode[node] = now;
        return true;
    }

    private void ReunionDiagnostic(Unit u, PreviousPair pair, double now, string outcome)
    {
        if (Log == null || !_pairDiagOnce.GetOrCreateValue(u).Add("reunion:" + outcome)) return;
        DiagWrite(new()
        {
            ["event"] = "reunion", ["request"] = "none", ["evidence"] = "exact-local-prior-team-roster",
            ["decision"] = outcome,
            ["prior_pair"] = DiagTag("prior-team", pair.Room.ToString(), pair.A.Node.ToString(), pair.B.Node.ToString()),
            ["pair"] = outcome == "reunited" ? DiagPair(u.Humans) : "unknown",
            ["previous_room"] = pair.Room, ["human_count"] = u.Humans.Count(),
            ["elapsed_s"] = pair.FirstEntry is double start ? DiagSeconds(now - start) : null,
            ["window_s"] = DiagSeconds(PairReunionWindowSeconds),
        }, now);
    }

    private void DiagReunionFetch(Unit u, uint caller, double now)
    {
        if (!_reunionApplies.TryGetValue(u, out _)) return;
        DiagUnit("reunion-fetch", "CheckMatching", "room-return-prepared", u, now, caller, once: true);
        if (u.Room != null && _rooms.TryGetValue(u.Room.RoomId, out var tr) && u.NodeIds.All(tr.Fetched.ContainsKey))
            DiagUnit("reunion-fetch", "none", "both-room-fetch-requests", u, now, once: true);
    }

    private void DiagReunionNoShow(Unit u, double now)
    {
        if (_reunionApplies.TryGetValue(u, out _))
            DiagUnit("reunion-room-end", "none", "no-show", u, now, once: true);
    }

    private void NoteLegacyPairMates(Unit u, Room room)
    {
        if (PairReentryHoldSeconds <= 0 || u.Remote != null || u.Pair || u.OneOnOne || u.Slots != TeamSlots || !u.Clients.All(Unit.IsHuman)) return;
        var a = u.Clients[0].NodeId; var b = u.Clients[1].NodeId;
        if (a == 0 || b == 0 || a == b) return;
        _legacyPairMateByNode[a] = (b, room.RoomId, room.At);
        _legacyPairMateByNode[b] = (a, room.RoomId, room.At);
        if (_legacyPairMateByNode.Count > LastRoomMax)
            foreach (var k in _legacyPairMateByNode.OrderBy(kv => kv.Value.At).Take(_legacyPairMateByNode.Count - LastRoomMax).Select(kv => kv.Key).ToList())
                _legacyPairMateByNode.Remove(k);
    }

    private bool LegacyHeldForTeammate(Unit t, double now)
    {
        if (PairReentryHoldSeconds <= 0 || t.ReentryHold == 2) return false;
        if (t.Room != null || t.Remote != null || t.Pair || t.OneOnOne || t.Slots != TeamSlots || !t.HasCpuPartner) return false;
        var humans = t.Humans.ToList();
        if (humans.Count != 1) return false;
        var me = humans[0].NodeId;
        if (!_legacyPairMateByNode.TryGetValue(me, out var pm) || now < pm.At || now - pm.At > ContinuePairWindow) return false;
        var entered = (_reentryByNode.TryGetValue(pm.Mate, out var re) && re.Room == pm.Room) ||
            _queue.Any(u => u.Room == null && u.NodeIds.Contains(pm.Mate));
        var waited = now - t.Created;
        if (!entered && waited < PairReentryHoldSeconds)
        {
            if (t.ReentryHold == 0)
            {
                t.ReentryHold = 1;
                PairReentryHoldCount++;
                Log?.Invoke($"PAIR-HOLD node={me} apply={t.ApplyId} room={pm.Room}: searching alone with a CPU partner right after a team room, " +
                            $"teammate node={pm.Mate} has not entered yet; not placed for up to {PairReentryHoldSeconds:0.#}s (still searching, nothing cancelled)");
            }
            return true;
        }
        if (t.ReentryHold == 1)
        {
            t.ReentryHold = 2;
            _legacyPairMateByNode.Remove(me);
            if (entered)
                Log?.Invoke($"PAIR-HOLD-END node={me} apply={t.ApplyId} room={pm.Room} after {waited:0.#}s: teammate entered; matching as usual");
            else
            {
                PairReentryHoldExpiredCount++;
                Log?.Invoke($"PAIR-HOLD-END node={me} apply={t.ApplyId} room={pm.Room} after {waited:0.#}s: no teammate within " +
                            $"{PairReentryHoldSeconds:0.#}s; matching as usual");
            }
        }
        return false;
    }
}
