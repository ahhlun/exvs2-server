using nue.protocol.mms;

namespace ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-10 no-show seat] A room whose seat never shows up is let go early, so the players who did show up search again
/// at once instead of waiting out the game's own connect timeout (about 35 s). Taipei, Dec 10: a room was committed with a
/// cab that was still signing in to its card; the other three cabs loaded, found nobody and gave up after 34-48 s.
/// <list type="bullet">
/// <item><b>Fetch rule</b> (<see cref="NoShowSeatSeconds"/> after the room was made): a local unit whose cabs have not
/// fetched the room (a team is fetched by its leader) while another seat has. Cabs poll every ~3 s, so this is not slowness.</item>
/// <item><b>Relay rule</b> (<see cref="NoShowRelaySeconds"/>): a seat that never registered at this server's relay while at
/// least two other seats did, and whose own hook registered at the relay in an earlier room. This is the only sign of a team
/// partner or another server's cab, which never poll here. A hook that never used the relay is never judged by it.</item>
/// <item><b>What happens:</b> the room is dissolved. The cabs that were in the room and showed up lose nothing: they are
/// taken out of the room and their next search goes to the front of the queue with the wait they already had. The no-show unit
/// goes back to the queue behind them (its wait starts over) and is not matched again until its cab polls. Other servers'
/// units are told through the existing abort message (an extra "dead" / "noshow" field that older servers ignore).</item>
/// <item>Only 4-human rooms of the public queues are judged (not custom rooms, pair rooms or 1on1). Nothing here changes who
/// may be matched with whom, never fills a seat with a CPU and writes nothing to stats or leaderboards.</item>
/// </list>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Seconds after a room is made before a seat that has not fetched it is a no-show (0 = off). Off here (tests); config default 8.</summary>
    public double NoShowSeatSeconds { get; set; }
    /// <summary>Seconds after a room is made before a seat that has not registered at the relay is a no-show (0 = off). Off here (tests); config default 20.</summary>
    public double NoShowRelaySeconds { get; set; }
    /// <summary>How long a room is judged after its threshold; later the usual flows take over.</summary>
    public double NoShowJudgeWindowSeconds { get; set; } = 30;
    /// <summary>The longest wait a released seat carries into its next search.</summary>
    public double NoShowPriorityMaxSeconds { get; set; } = 60;
    public int NoShowRoomCount { get; private set; }

    private readonly Dictionary<uint, (double Created, double Until)> _noShowPriority = new();

    /// <summary>Under _gate, from Sweep: judge the rooms that are old enough.</summary>
    private void NoShowCheck(double now)
    {
        if (NoShowSeatSeconds <= 0 && NoShowRelaySeconds <= 0) return;
        var first = Math.Min(NoShowSeatSeconds > 0 ? NoShowSeatSeconds : double.MaxValue, NoShowRelaySeconds > 0 ? NoShowRelaySeconds : double.MaxValue);
        foreach (var tr in _rooms.Values.Where(t => now - t.Room.At >= first && now - t.Room.At <= Math.Max(NoShowSeatSeconds, NoShowRelaySeconds) + NoShowJudgeWindowSeconds).ToList())
        {
            if (tr.NoShowDone || RoomIsTornDown(tr.Room)) continue;
            try { JudgeNoShow(tr, now); }
            catch (Exception ex) { tr.NoShowDone = true; Log?.Invoke($"NO-SHOW room={tr.Room.RoomId}: check failed ({ex.GetType().Name}); room left as it is"); }
        }
    }

    private void JudgeNoShow(RoomTrack tr, double now)
    {
        var room = tr.Room;
        var age = now - room.At;
        // only 4-human rooms of the public queues: never custom rooms, pair / 1on1 rooms or humans-vs-CPU rooms
        if (room.Clients.Count != 4 || room.Clients.Any(rc => !Unit.IsHuman(rc.Client)) || IsCustomRoomWorld(room.World))
        { tr.NoShowDone = true; return; }
        // a cross-server room is judged by the server that hosts it; a home only reacts to the host's notice
        CrossProposal? prop = null;
        if (room.FedOffer != null && (!_proposals.TryGetValue(room.FedOffer, out prop) || prop.State != "committed" || prop.CustomRoomId > 0))
            return;
        var hub = Relay;
        var mask = hub?.RegisteredMask(room.RoomId);
        var units = _byNode.Values.Distinct().Where(u => u.Room?.RoomId == room.RoomId).ToList();
        if (units.Any(u => u.CustomRoomId > 0)) { tr.NoShowDone = true; return; }
        int SlotOf(Client c) { for (var i = 0; i < room.Clients.Count; i++) if (ReferenceEquals(room.Clients[i].Client, c)) return i; return -1; }
        bool Reg(int slot) => mask is uint m && slot >= 0 && (m & (1u << slot)) != 0;
        // [2026-12-10 team partner] the room seat of the leader of the team this seat belongs to (-1 = the seat is no team partner).
        // A team partner never polls or fetches here (only its leader does), so its own relay registration is the only per-seat sign.
        int LeaderSlotOf(Client c)
        {
            var tu = units.FirstOrDefault(x => x.Clients.Any(y => ReferenceEquals(y, c))) ?? prop?.Remote.FirstOrDefault(x => x.Clients.Any(y => ReferenceEquals(y, c)));
            if (tu == null || tu.Clients.Count < 2 || ReferenceEquals(tu.Clients[0], c)) return -1;
            return SlotOf(tu.Clients[0]);
        }
        // [2026-12-10 relay support] the seats that registered speak the relay: never "no relay support" (also clears an old mark)
        if (mask != null && RelayUnsupportedRememberSeconds > 0)
            for (var i = 0; i < room.Clients.Count; i++)
                if (Reg(i) && Unit.IsHuman(room.Clients[i].Client) && RelayCabKey(tr, room.Clients[i].Client) is { } rk) NoteRelayRegistered(rk);

        // ---- fetch rule ----
        var absentUnits = new List<Unit>();
        var absentNodes = new List<uint>();
        string why = "";
        if (NoShowSeatSeconds > 0 && age >= NoShowSeatSeconds && age <= NoShowSeatSeconds + NoShowJudgeWindowSeconds)
        {
            var ackedUnits = 0;
            foreach (var u in units)
            {
                // a poll since the room was made returns the room (the check that is running right now fetches it after this sweep)
                var fetched = u.NodeIds.Any(tr.Fetched.ContainsKey) || u.SeenByNode.Values.Any(s => s >= room.At) || u.Humans.Any(c => Reg(SlotOf(c)));
                if (fetched) ackedUnits++; else absentUnits.Add(u);
            }
            // remote units: their fetches are seen by their own server; a registered relay seat counts as seen
            var remoteAcked = room.Clients.Count(rc => room.IsForeign(rc.Client) && Reg(SlotOf(rc.Client)));
            if (absentUnits.Count > 0 && ackedUnits + remoteAcked > 0)
            {
                absentNodes.AddRange(absentUnits.SelectMany(u => u.Humans.Select(c => c.NodeId)));
                why = $"not fetched {age:0.#}s after the room was made (the other seats did)";
            }
            else absentUnits.Clear();
        }

        var byFetch = absentNodes.Count > 0;   // [2026-12-11 room issues] the fetch rule found the absent seat(s)

        // ---- relay rule ----
        var absentRemote = new List<Client>();
        var noRelay = new List<Client>();   // [2026-12-10 relay support] absent because its hook has no relay support
        var partnerNoShow = false;           // [2026-12-10 team partner] a team partner whose leader's seat registered but its own did not
        if (absentUnits.Count == 0 && hub != null && mask != null && NoShowRelaySeconds > 0 &&
            age >= NoShowRelaySeconds && age <= NoShowRelaySeconds + NoShowJudgeWindowSeconds)
        {
            var seats = room.Clients.Select((rc, i) => (rc.Client, Slot: i)).ToList();
            foreach (var (c, slot) in seats)
            {
                if (Reg(slot)) continue;
                var others = seats.Count(x => x.Slot != slot && Reg(x.Slot));
                var key = RelayCabKey(tr, c);
                var used = hub.HasEverRegistered(c.NodeId) || (key != null && _relayCapable.Contains(key));
                if (used) { if (others < 2) continue; }
                else if (RelayUnsupportedRememberSeconds > 0 && key != null && others >= seats.Count - 1)
                    noRelay.Add(c);   // a hook that never used the relay, while every other seat registered: it has no relay support
                else if (LeaderSlotOf(c) is var ls && ls >= 0 && Reg(ls) && others >= 2)
                    partnerNoShow = true;   // a team partner is judged on its own seat: its leader's seat registered and it did not
                else continue;
                if (room.IsForeign(c)) absentRemote.Add(c);
                else if (units.FirstOrDefault(u => u.Humans.Any(h => ReferenceEquals(h, c))) is { } u && !absentUnits.Contains(u)) absentUnits.Add(u);
                absentNodes.Add(c.NodeId);
            }
            if (absentNodes.Count > 0)
                why = noRelay.Count > 0
                    ? $"never reached the relay {age:0.#}s after the room was made (its hook has no relay support as far as this server can tell; every other seat did)"
                    : partnerNoShow
                    ? $"a team partner's seat never reached the relay {age:0.#}s after the room was made (its leader's seat and {mask.Value.ToString("b4").Count(ch => ch == '1')} seats in all did)"
                    : $"never reached the relay {age:0.#}s after the room was made (its hook has used the relay before; {mask.Value.ToString("b4").Count(ch => ch == '1')} other seats did)";
        }
        if (absentNodes.Count == 0) { if (age > Math.Max(NoShowSeatSeconds, NoShowRelaySeconds)) tr.NoShowDone = true; return; }
        DropNoShowRoom(tr, prop, units, absentUnits, absentRemote, absentNodes, why, now, noRelay, byFetch);
    }

    /// <summary>Under _gate: dissolve a room with an absent seat (see the class remarks).</summary>
    private void DropNoShowRoom(RoomTrack tr, CrossProposal? prop, List<Unit> units, List<Unit> absentUnits, List<Client> absentRemote,
        List<uint> absentNodes, string why, double now, List<Client>? noRelay = null, bool byFetch = false)
    {
        var room = tr.Room;
        var roomId = room.RoomId;
        tr.NoShowDone = true;
        NoShowRoomCount++;
        foreach (var u in units) DiagReunionNoShow(u, now);
        var back = units.Where(u => !absentUnits.Contains(u)).SelectMany(u => u.NodeIds).Distinct().OrderBy(n => n).ToList();
        Log?.Invoke($"NO-SHOW room={roomId} {tr.WorldName}{(room.FedOffer != null ? " (cross-server, hosted here)" : "")} age={now - room.At:0.#}s " +
                    $"seats=[{string.Join(",", absentNodes.Distinct())}] {why}: room dropped; local cabs [{string.Join(",", back)}] search again first");

        // a cross-server room: tell the other homes (the existing abort message, with the room marked dead and the absent tickets named)
        if (prop != null)
        {
            prop.RoomDead = true;
            prop.NoShowTickets = prop.Remote.Where(u => u.Clients.Any(c => absentRemote.Contains(c)) && u.Remote != null)
                .Select(u => u.Remote!.TicketId).ToHashSet();
            // [2026-12-10 relay support] which seat of a ticket (its index among the ticket's clients) has no relay support: its home tells its Client
            prop.NoRelaySeats = noRelay == null ? new HashSet<string>()
                : prop.Remote.Where(u => u.Remote != null).SelectMany(u => u.Clients.Select((c, i) => (u, c, i)))
                    .Where(x => noRelay.Contains(x.c)).Select(x => $"{x.u.Remote!.TicketId}/{x.i}").ToHashSet();
            // [2026-12-10 team partner] which seat of a ticket (index among the ticket's clients) did not show up: its home strikes that seat only
            prop.NoShowSeats = prop.Remote.Where(u => u.Remote != null).SelectMany(u => u.Clients.Select((c, i) => (u, c, i)))
                .Where(x => absentRemote.Contains(x.c)).Select(x => $"{x.u.Remote!.TicketId}/{x.i}").ToHashSet();
            _yieldAborts.Enqueue(prop);
        }
        if (noRelay != null)
            foreach (var c in noRelay)
            {
                var key = RelayCabKey(tr, c);
                if (key == null) continue;
                uint am = 0;
                var unit = units.FirstOrDefault(u => u.Clients.Any(x => ReferenceEquals(x, c)));
                if (unit != null)
                {
                    var idx = unit.Clients.ToList().FindIndex(x => ReferenceEquals(x, c));
                    if (idx >= 0 && idx < unit.Players.Count) am = (uint)unit.Players[idx].BanapassportAmId;
                }
                MarkRelayUnsupported(c, key, am, now);
            }
        // [2026-12-10] the absent seat's cab: a failed room for it (a no-show again and again is held like a repeat failure)
        foreach (var c in room.Clients.Select(rc => rc.Client).Where(c => Unit.IsHuman(c) && absentNodes.Contains(c.NodeId)).Distinct())
        {
            if (room.IsForeign(c)) NoteRemoteNoShow(tr, c, now);
            else NoteNoShowStrike(c, roomId, tr.WorldName, now);
        }
        // [2026-12-10 team hold] a paired team whose seat did not show up is not sent to other servers for a short time (it still matches here)
        foreach (var tu in absentUnits) NoteTeamFail(tu, now, $"its seat never showed up in room {roomId}");
        NoteNoShowIssues(tr, absentNodes, noRelay, byFetch, now);   // [2026-12-11 room issues] which seat, and why (before the room view is forgotten)
        NoteRoomOutcome(roomId, "noshow", now);   // [2026-12-10 room outcome]
        ForgetDeadRoomState(room);
        foreach (var u in units)
        {
            if (absentUnits.Contains(u)) RequeueNoShowUnit(u, now);
            else ReleaseDeadRoomUnit(u, now, keepQueued: false);
        }
        TryMatch(now);
    }

    /// <summary>Under _gate: every map that points at a room that is no longer a room (the same clean-up as an unfetched cancel).</summary>
    private void ForgetDeadRoomState(Room room)
    {
        var roomId = room.RoomId;
        foreach (var rc in room.Clients)
        {
            if (!Unit.IsHuman(rc.Client)) continue;
            _lastSideByNode.Remove(rc.Client.NodeId);
            _lastRoomByNode.Remove(rc.Client.NodeId);
            if (!string.IsNullOrEmpty(rc.Client.GlobalIpaddress) && rc.Client.GlobalIpaddress != "0.0.0.0")
                _lastRoomByIp.Remove(NetDiag.Norm(rc.Client.GlobalIpaddress));
        }
        _pvpRoomIds.Remove(roomId);
        RememberEndedRoom(roomId);
        _rooms.Remove(roomId);
        CurForget(roomId);
        _evRooms.Remove(roomId);
        _fetchedRooms.Remove(roomId);
        _humansVsCpuRoomAt.Remove(roomId);
        _cpuRooms.RemoveAll(r => r.RoomId == roomId);
        _roomFirstReentry.Remove(roomId);
        foreach (var k in _statusInMatch.Where(kv => kv.Value.Room == roomId).Select(kv => kv.Key).ToList()) _statusInMatch.Remove(k);
    }

    /// <summary>Under _gate: the unit whose seat did not show up searches again, behind the others, and is held out of matching
    /// until one of its cabs polls (a cab that is not polling must not be put into the next room as a ghost).</summary>
    private void RequeueNoShowUnit(Unit u, double now)
    {
        u.Room = null;
        u.Created = now;
        u.NoShowHold = true;
        foreach (var n in u.NodeIds) { _lastRoomByNode.Remove(n); _ended.Remove(n); }
        if (!_queue.Contains(u)) _queue.Add(u);
        foreach (var c in u.Humans) StatusContact(c, now, searching: true);
        Log?.Invoke($"NO-SHOW requeue nodes=[{string.Join(",", u.NodeIds)}] apply={u.ApplyId}: searching again from now, matched once its cab polls");
    }

    /// <summary>Under _gate: a unit that did show up. Its cabs are loading a room that will not start and do not poll; they search
    /// again on their own within a few seconds. The unit is removed (so that search is a fresh one and is not "kept" in the dead
    /// room) and its wait is remembered for that search, which goes to the front of the queue.</summary>
    private void ReleaseDeadRoomUnit(Unit u, double now, bool keepQueued)
    {
        var carried = Math.Max(u.Created, now - NoShowPriorityMaxSeconds);
        foreach (var n in u.NodeIds) _noShowPriority[n] = (carried, now + 90);
        if (_noShowPriority.Count > 512)
            foreach (var k in _noShowPriority.Where(kv => kv.Value.Until < now).Select(kv => kv.Key).ToList()) _noShowPriority.Remove(k);
        u.Room = null;
        if (keepQueued) return;
        _queue.Remove(u);
        foreach (var k in _byNode.Where(kv => ReferenceEquals(kv.Value, u)).Select(kv => kv.Key).ToList()) _byNode.Remove(k);
        foreach (var k in _exported.Where(kv => ReferenceEquals(kv.Value, u)).Select(kv => kv.Key).ToList()) _exported.Remove(k);
        foreach (var n in u.NodeIds) _ended[n] = now;   // a stray poll is answered "canceled" and the cab searches again
        StatusSearchEnded(u);
        Log?.Invoke($"NO-SHOW release nodes=[{string.Join(",", u.NodeIds)}] apply={u.ApplyId}: its next search goes first (waited {now - u.Created:0.#}s)");
    }

    /// <summary>Under _gate, from EntryMatching: a cab released from a dead room searches with the wait it had, at the front of the queue.</summary>
    private bool ApplyNoShowPriority(Unit t, double now)
    {
        var any = false;
        foreach (var n in t.NodeIds)
        {
            if (!_noShowPriority.Remove(n, out var p) || p.Until < now) continue;
            if (p.Created < t.Created) t.Created = p.Created;
            any = true;
        }
        return any;
    }

    /// <summary>Home side of a cross-server room, from the host's abort message that names the room dead: release this server's
    /// seat (the no-show seat searches again held back, the others go first). False when there is nothing of ours to release.</summary>
    private bool HomeRoomDead(Unit? u, Room room, bool noShow, double now, IReadOnlyCollection<int>? noRelaySeats = null,
        IReadOnlyCollection<int>? noShowSeats = null)
    {
        if (u == null || u.Room == null || u.Room.RoomId != room.RoomId) return false;
        NoShowRoomCount++;
        DiagReunionNoShow(u, now);
        Log?.Invoke($"NO-SHOW room={room.RoomId} (home): the host dropped the room{(noShow ? "; this seat is the one that did not show up" : "")}");
        NoteRoomOutcome(room.RoomId, "noshow", now);   // [2026-12-10 room outcome] the host dropped the room: a seat never showed up
        foreach (var am in u.AmIds) if (am != 0) _lastRoomByAm[am] = room.RoomId;
        ForgetDeadRoomState(room);
        // [2026-12-10] our cab was the one that did not show up: a failed room for it here too (held after repeated no-shows)
        // [2026-12-10 team partner] the host names the seat(s) of this ticket that did not show up: only those cabs are struck (a team's
        // leader that showed up is not blamed); an older host names none, then every human of the ticket is struck as before
        if (noShow)
        {
            var named = noShowSeats?.Where(i => i >= 0 && i < u.Clients.Count && Unit.IsHuman(u.Clients[i])).ToList();
            if (named is { Count: > 0 }) foreach (var i in named) NoteNoShowStrike(u.Clients[i], room.RoomId, u.WorldName, now);
            else foreach (var c in u.Humans) NoteNoShowStrike(c, room.RoomId, u.WorldName, now);
            NoteTeamFail(u, now, $"its seat never showed up in room {room.RoomId}");   // [2026-12-10 team hold]
        }
        // [2026-12-10 relay support] the host says this seat's hook has no relay support: its Client is told (only that seat's card)
        if (noShow && noRelaySeats != null)
            foreach (var i in noRelaySeats)
                if (i >= 0 && i < u.Clients.Count && Unit.IsHuman(u.Clients[i]))
                    MarkRelayUnsupported(u.Clients[i], StatusKey(u.Clients[i]), i < u.Players.Count ? (uint)u.Players[i].BanapassportAmId : 0, now);
        if (noShow) RequeueNoShowUnit(u, now);
        else ReleaseDeadRoomUnit(u, now, keepQueued: false);
        return true;
    }
}
