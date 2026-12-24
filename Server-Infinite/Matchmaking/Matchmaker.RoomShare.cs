namespace ServerInfinite.Matchmaking;

/// <summary>[2026-11-22 batch] One seat of a room a server tells a card's home about (partner rooms).</summary>
public sealed record PartnerSeat(uint Group, bool Cpu, string? Home, string? PilotKey, string? SerialKey, SeatProfile? Pub,
    PlayerConn Conn, bool Dropped, int? GamePingMs, int? GamePingMaxMs);

/// <summary>[2026-11-22 batch] A room held on another server that one of this server's cards is in (as a team partner).</summary>
public sealed record PartnerRoom(uint RoomId, uint World, string Mode, double AgeSeconds, bool Cross, string? Host,
    IReadOnlyList<PartnerSeat> Seats, string? Ended = null, double? EndedAgoSeconds = null, string? FirstDropPk = null);

/// <summary>[2026-11-22 batch] What this server asks a card's home about: the card (and the room it is in here, if any).</summary>
public sealed record PartnerQuery(int Block, uint Pilot, PartnerRoom? Room);

/// <summary>[2026-11-22 batch] A drop to tell the other servers of a cross-server room (or a partner room's holder).</summary>
public sealed record DropNotice(string To, uint RoomId, IReadOnlyList<string> PilotKeys, string? FirstDropPk = null, string? Cause = null);

/// <summary>
/// [2026-11-22 batch] Cross-server team partners and drops.
/// <para>Partners: when a team pair spans servers (the leader's cab searches on server B, the partner's card lives on
/// server A), B has no presence for the partner. B asks A (federation POST /fed/v1/partners) for that card's public
/// profile and connection (display only: matching keeps using what it always used) and tells A which room the card is
/// in, with B's view of every seat, so A's room view (GET /tag/room/{pilot}) shows the room to the card's own Client.</para>
/// <para>Drops: a seat is marked "dropped" when its cab cancels after the room was fetched (a load / hole-punch failure)
/// or a Client reports the game's failed-battle log for the room. A normal match end (the winners search again, the
/// losers card out and in again) is never a drop. Drops go to the other servers of the room over federation.</para>
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>A partner's profile from its home is used this long after the last answer (s).</summary>
    public double PartnerProfileTtl { get; set; } = 90;
    /// <summary>A partner room from another server is shown this long after its last update (s).</summary>
    public double PartnerRoomTtl { get; set; } = 30;
    /// <summary>A partner card is asked about again after this long (s).</summary>
    public double PartnerAskEvery { get; set; } = 4;

    private readonly Dictionary<uint, (SeatProfile? Pub, PlayerConn Conn, double At)> _partnerProfiles = new();
    private readonly Dictionary<uint, double> _partnerAsked = new();
    private readonly Dictionary<uint, (string From, PartnerRoom Room, double FirstSeen, double At)> _partnerRooms = new();
    private readonly List<DropNotice> _dropOut = new();

    /// <summary>A card of a federation peer (its wire block is a known peer's, not ours).</summary>
    public bool IsPeerCard(uint am)
    {
        if (am == 0 || FedRoomBlock == 0) return false;
        var b = (int)(am / (uint)PilotId.Block);
        if (b <= 0 || b == (int)FedRoomBlock) return false;
        try { return FedPeerBlocks?.Invoke()?.Contains(b) == true; } catch (Exception) { return false; }
    }

    /// <summary>A card of this server (our wire block).</summary>
    public bool IsOwnCard(uint am) => am != 0 && FedRoomBlock != 0 && am / (uint)PilotId.Block == FedRoomBlock;

    private bool HasLocalProfile(uint am, double now)
    {
        if (ProfileOf is null) return false;
        try { return ProfileOf(am, now) is not null; } catch (Exception) { return false; }
    }

    private (SeatProfile? Pub, PlayerConn Conn)? PartnerProfile(uint am, double now)
    {
        lock (_gate)
        {
            if (!IsPeerCard(am)) return null;
            if (!_partnerProfiles.TryGetValue(am, out var p) || now - p.At > PartnerProfileTtl) return null;
            return (p.Pub, p.Conn);
        }
    }

    // ---------------- partner side B (holds the team) ----------------

    /// <summary>Peer cards in local searches or local rooms here, due to be asked about, with their room (if any).</summary>
    public List<PartnerQuery> PartnerQueries(double now)
    {
        var list = new List<PartnerQuery>();
        lock (_gate)
        {
            if (!FedEnabled || FedRoomBlock == 0) return list;
            var pilots = new HashSet<uint>();
            foreach (var u in _queue.Where(u => u.Remote == null))
                for (var i = 0; i < u.Clients.Count && i < u.Players.Count; i++)
                    if (Unit.IsHuman(u.Clients[i]) && IsPeerCard(u.Players[i].BanapassportAmId)) pilots.Add(u.Players[i].BanapassportAmId);
            foreach (var kv in _curByAm)
                if (IsPeerCard(kv.Key) && _curRooms.TryGetValue(kv.Value, out var r) && r.Seats.Any(s => s.AmId == kv.Key && !s.Foreign))
                    pilots.Add(kv.Key);
            foreach (var k in _partnerAsked.Where(kv => now - kv.Value > 600).Select(kv => kv.Key).ToList()) _partnerAsked.Remove(k);
            foreach (var am in pilots.OrderBy(x => x).Take(64))
            {
                if (_partnerAsked.TryGetValue(am, out var at) && now - at < PartnerAskEvery) continue;
                _partnerAsked[am] = now;
                list.Add(new PartnerQuery((int)(am / (uint)PilotId.Block), am, PartnerRoomExport(am, now)));
            }
        }
        return list;
    }

    /// <summary>Call under _gate: this server's view of the room a (peer) card in a local team is in.</summary>
    private PartnerRoom? PartnerRoomExport(uint am, double now)
    {
        if (!_curByAm.TryGetValue(am, out var roomId) || !_curRooms.TryGetValue(roomId, out var cr)) return null;
        // searching again here: that room is over for this card
        if (_byNode.Values.Any(u => u.Room == null && u.AmIds.Contains(am))) return null;
        var seats = new List<PartnerSeat>();
        foreach (var s in cr.Seats.OrderBy(s => s.Group).ThenBy(s => cr.Seats.IndexOf(s)))
        {
            if (!s.Human) { seats.Add(new PartnerSeat(s.Group, true, null, null, null, null, PlayerConn.Default, false, null, null)); continue; }
            SeatProfile? pub; PlayerConn conn;
            if (!s.Foreign && s.AmId != 0) { pub = LocalProfile(s.AmId, now); conn = LocalConn(s.AmId, now); }
            else { pub = s.Pub; conn = s.Conn ?? PlayerConn.Default; }
            var sk = s.Serial.Length > 0 ? SeatSerialKey(cr.RoomId, s.Serial) : null;
            int? ping = s.GamePingMs is int gp && now - s.GamePingAt <= LivePingTtl ? gp : null;
            seats.Add(new PartnerSeat(s.Group, false, s.Home == "self" ? FedSelfId : s.Home, s.PilotKey, sk, pub, conn, s.Dropped, ping, ping is null ? null : s.GamePingMaxMs));
        }
        return new PartnerRoom(cr.RoomId, cr.World, cr.WorldName, Math.Round(Math.Max(0, now - cr.At), 1), cr.Cross,
            cr.Host is null or "self" ? FedSelfId : cr.Host, seats, cr.EndReason, cr.EndReason is null ? null : Math.Round(Math.Max(0, now - cr.EndedAt), 1), cr.FirstDropPk);
    }

    /// <summary>The card's home answered: its public profile and connection (only cards of that home's block count).</summary>
    public void NotePartnerProfile(int fromBlock, uint am, SeatProfile? pub, PlayerConn conn, double now)
    {
        if (fromBlock <= 0 || am / (uint)PilotId.Block != (uint)fromBlock) return;
        lock (_gate)
        {
            if (!IsPeerCard(am)) return;
            _partnerProfiles[am] = (pub, conn, now);
            if (_partnerProfiles.Count > 4096)
                foreach (var k in _partnerProfiles.OrderBy(kv => kv.Value.At).Take(_partnerProfiles.Count - 2048).Select(kv => kv.Key).ToList())
                    _partnerProfiles.Remove(k);
        }
    }

    // ---------------- home side A (the card's own server) ----------------

    /// <summary>A peer says one of our cards is in a team it holds; null room = not in a room there (any more).</summary>
    public bool NotePartnerRoom(string from, uint am, PartnerRoom? room, double now)
    {
        if (!IsOwnCard(am) || string.IsNullOrEmpty(from)) return false;
        lock (_gate)
        {
            if (room is null || room.Seats.Count is 0 or > 8)
            {
                if (_partnerRooms.TryGetValue(am, out var old) && old.From == from) _partnerRooms.Remove(am);
                return true;
            }
            var first = _partnerRooms.TryGetValue(am, out var had) && had.From == from && had.Room.RoomId == room.RoomId
                ? had.FirstSeen : now - Math.Clamp(room.AgeSeconds, 0, CurrentRoomMaxAge);
            _partnerRooms[am] = (from, room, first, now);
            if (_partnerRooms.Count > CurrentRoomMax)
                foreach (var k in _partnerRooms.OrderBy(kv => kv.Value.At).Take(_partnerRooms.Count - CurrentRoomMax).Select(kv => kv.Key).ToList())
                    _partnerRooms.Remove(k);
            return true;
        }
    }

    /// <summary>The public profile and connection of one of our cards, for a peer that holds its team.</summary>
    public (SeatProfile? Pub, PlayerConn Conn)? OwnCardForPeer(uint am, double now)
    {
        if (!IsOwnCard(am)) return null;
        lock (_gate)
        {
            if (ProfileOf is null) return null;
            SeatProfile? pub;
            try { pub = ProfileOf(am, now); } catch (Exception) { return null; }
            if (pub is null) return null;   // no presence here: nothing to say
            return (pub, LocalConn(am, now));
        }
    }

    /// <summary>Call under _gate: the room view from a peer holding this card's team, when it is newer than our own room.</summary>
    private CurrentRoomView? PartnerRoomView(uint pilotId, double? localAt, double now)
    {
        if (!_partnerRooms.TryGetValue(pilotId, out var pr)) return null;
        if (now - pr.At > PartnerRoomTtl) { _partnerRooms.Remove(pilotId); return null; }
        if (localAt is double la && la >= pr.FirstSeen) return null;
        var r = pr.Room;
        var myPk = SeatPilotKey(r.RoomId, pilotId);
        string? Name(string? id) { if (id is null) return null; try { return ServerName?.Invoke(id); } catch (Exception) { return null; } }
        var seats = new List<CurrentSeatView>();
        foreach (var s in r.Seats.Take(8))
        {
            if (s.Cpu) { seats.Add(new CurrentSeatView(s.Group, false, true, "cpu", null, null, false, null, 0, "unknown", "unknown", 0, 0, 0, null, null)); continue; }
            var you = s.PilotKey == myPk;
            var pub = you ? LocalProfile(pilotId, now) ?? s.Pub : s.Pub;
            var conn = you && HasLocalProfile(pilotId, now) ? LocalConn(pilotId, now) : s.Conn;
            var hidden = pub?.Hidden == true;
            var home = you || s.Home == FedSelfId ? "self" : s.Home is null ? "unknown" : "peer";
            int? serverRtt = hidden ? null : (conn.RttMs is double rr && rr is >= 0 and <= 5000 ? (int)Math.Round(rr) : null);
            seats.Add(new CurrentSeatView(s.Group, you, false, home, Name(you ? FedSelfId : s.Home),
                hidden ? null : TagInviteStore.CleanName(pub?.Name) is { Length: > 0 } n ? n : null, hidden,
                hidden ? null : conn.Region, Math.Clamp(conn.Bars, 0, 5), ConnectionFilter.Name(conn.Shown),
                PlayerPresenceStore.NormBadge(pub?.Quality, "stable", "unstable", "unknown"),
                hidden ? 0 : PresenceFlair.MsId(pub?.FavMsId ?? 0), hidden ? 0 : PresenceFlair.ClassId(pub?.ClassId ?? 0),
                hidden || PresenceFlair.ClassId(pub?.ClassId ?? 0) == 0 ? 0 : PresenceFlair.Grade(pub?.Grade ?? 0),
                s.PilotKey, s.SerialKey, s.GamePingMs, s.GamePingMs is null ? null : s.GamePingMaxMs, s.GamePingMs is null ? null : "game",
                serverRtt, s.Dropped)
            {
                FirstDrop = s.Dropped && s.PilotKey is not null && s.PilotKey == r.FirstDropPk,
                // [2026-12-06 room data] what the players' own Clients shared (reports outlive the partner room)
                Shared = SharedReportOf(r.RoomId, s.PilotKey), Live = SharedLiveOf(r.RoomId, s.SerialKey, now),
                Ipv6 = Ipv6Of(r.RoomId, s.SerialKey, now),
                Vpn = !hidden && conn.Vpn,
                LoadExit = LoadExitOf(r.RoomId, s.PilotKey, now),
                LoadExitCount = LoadExitCountOf(r.RoomId, s.PilotKey, you ? pilotId : 0,
                    hidden ? null : PlayerProfileStore.CleanKey(pub?.ProfileKey), now),
                PilotId = hidden || s.Cpu ? 0 : you ? pilotId : pub?.PilotId ?? 0,   // [2026-12-17 friend id]
            });
            // [2026-12-11 room issues] the seat's trouble words (a team's partner card sees them here)
            if (!s.Cpu && IssueWordsOf(r.RoomId, s.PilotKey, you) is var (pis, pdk, ppw) && pis is not null)
                seats[^1] = seats[^1] with { Issues = pis, DeadKind = pdk, PairWith = ppw };
        }
        var age = Math.Max(0, now - pr.FirstSeen);
        return new CurrentRoomView(r.RoomId, r.Mode, r.World, Math.Round(age, 1), true, Name(r.Host), seats,
            r.Ended, r.Ended is null ? null : r.EndedAgoSeconds is double ea ? Math.Round(ea + (now - pr.At), 1) : null);
    }

    // ---------------- drops ----------------

    /// <summary>
    /// A Client reports that the game ended this room's battle as failed (SaveFailedBattleLogOn) and which seats were at
    /// fault (per-room pilot keys; none = unknown who). The reporter must be a seat of the room. Returns false for an
    /// unknown room or reporter.
    /// </summary>
    public bool NoteRoomDrop(uint roomId, IReadOnlyCollection<string> droppedPks, string reporterPk, double now)
    {
        if (roomId == 0 || !Hex16(reporterPk)) return false;
        var pks = droppedPks.Where(Hex16).Distinct().Take(8).ToList();
        lock (_gate)
        {
            if (RetryRoomView(roomId, now) is { } cr)
            {
                if (!cr.Seats.Any(s => s.PilotKey == reporterPk)) return false;
                if (MarkDrop(cr, cr.Seats.Where(s => s.PilotKey is not null && pks.Contains(s.PilotKey)), now, "report"))
                    QueueDrop(cr, null, "report");
                return true;
            }
            // a room a peer holds for one of our cards: mark our copy and tell the holder
            foreach (var kv in _partnerRooms.Where(kv => kv.Value.Room.RoomId == roomId).ToList())
            {
                if (!kv.Value.Room.Seats.Any(s => s.PilotKey == reporterPk)) continue;
                var next = WithDrops(kv.Value.Room, pks);
                _partnerRooms[kv.Key] = kv.Value with { Room = next };
                _dropOut.Add(new DropNotice(kv.Value.From, roomId, pks, next.FirstDropPk));
                return true;
            }
            return false;
        }
    }

    /// <summary>Call under _gate: a cab cancelled after it fetched its room (a load / hole-punch failure).</summary>
    private void CurNoteNodeDrop(uint roomId, uint nodeId, double now)
    {
        if (!_curRooms.TryGetValue(roomId, out var cr)) return;
        var seats = cr.Seats.Where(s => s.NodeId == nodeId && s.Human && !s.Foreign).ToList();
        if (seats.Count == 0) return;
        if (MarkDrop(cr, seats, now, $"cancel-after-match node={nodeId}")) QueueDrop(cr, null, "cancel");
    }

    /// <summary>A peer of the room says these seats dropped (only a server with a seat in the room, or its host).</summary>
    public bool ApplyPeerDrop(string from, int fromBlock, uint roomId, IReadOnlyCollection<string> pks, double now, string? firstDropPk = null, string? cause = null)
    {
        var keys = pks.Where(Hex16).Distinct().Take(8).ToList();
        var hint = Hex16(firstDropPk) ? firstDropPk : null;
        lock (_gate)
        {
            // the host, a home with a seat, or the home of a partner card in a team here
            if (RetryRoomView(roomId, now) is { } cr && (cr.Host == from || cr.Seats.Any(s => s.Home == from) ||
                fromBlock > 0 && cr.Seats.Any(s => !s.Foreign && s.AmId / (uint)PilotId.Block == (uint)fromBlock && IsPeerCard(s.AmId))))
            {
                var origin = cause is "report" or "cancel" ? cause : "unknown";
                if (MarkDrop(cr, cr.Seats.Where(s => s.PilotKey is not null && keys.Contains(s.PilotKey)), now, $"peer {Short(from)}", hint, origin))
                    QueueDrop(cr, from, origin);   // the other homes of the room too (not back to the sender)
                return true;
            }
            var hit = false;
            foreach (var kv in _partnerRooms.Where(kv => kv.Value.From == from && kv.Value.Room.RoomId == roomId).ToList())
            {
                _partnerRooms[kv.Key] = kv.Value with { Room = WithDrops(kv.Value.Room, keys, hint) };
                hit = true;
            }
            return hit;
        }
    }

    /// <summary>Drops to send to other servers (taken once).</summary>
    public List<DropNotice> TakeDropNotices()
    {
        lock (_gate)
        {
            var l = _dropOut.ToList();
            _dropOut.Clear();
            return l;
        }
    }

    /// <summary>Call under _gate. True when anything changed.</summary>
    /// <param name="firstHint">A peer's first-drop key, when it already decided who dropped first.</param>
    private bool MarkDrop(CurRoom cr, IEnumerable<CurSeat> seats, double now, string why, string? firstHint = null, string? origin = null)
    {
        var list = seats.ToList();
        var changed = false;
        foreach (var s in list) if (!s.Dropped) { s.Dropped = true; changed = true; }
        if (cr.EndReason is null) { cr.EndReason = "drop"; cr.EndedAt = now; changed = true; }
        if (cr.FirstDropPk is null)
        {
            var named = list.Where(s => s.PilotKey is not null).Select(s => s.PilotKey!).Distinct().ToList();
            var pick = firstHint is not null && named.Contains(firstHint) ? firstHint
                : named.Count == 1 ? named[0] : null;
            if (pick is not null) { cr.FirstDropPk = pick; changed = true; }
        }
        if (changed)
        {
            if (RetryRoomTrack(cr.RoomId, now) is { } failedRoom)
            {
                var excluded = failedRoom.Room.Clients.Select((rc, i) => (rc, i))
                    .Where(x => list.Any(s => s.NodeId == x.rc.Client.NodeId)).Select(x => x.i).ToArray();
                if (excluded.Length > 0)
                    FailedRoomRetry(failedRoom, excluded, excluded.SelectMany(i => Enumerable.Range(0, failedRoom.Room.Clients.Count)
                        .Where(j => !excluded.Contains(j)).Select(j => (i, j))).ToArray(), now, allowLatePairEvidence: true);
            }
            PairTransportRevokeRoom(cr.RoomId);
            StartFor(cr.RoomId)?.Drop(origin != null, origin ?? (why == "report" ? "report" : "cancel"), list.Count, now);
            Relay?.Checkpoint(cr.RoomId, "drop");
            Log?.Invoke($"ROOM-DROP room={cr.RoomId} {cr.WorldName} {why} dropped={cr.Seats.Count(s => s.Dropped)}/{cr.Seats.Count(s => s.Human)} first={(cr.FirstDropPk ?? "-")}");
        }
        return changed;
    }

    /// <summary>Call under _gate: tell every other server with a seat in the room (and the host).</summary>
    private void QueueDrop(CurRoom cr, string? except, string cause)
    {
        if (!FedEnabled || string.IsNullOrEmpty(FedSelfId)) return;
        foreach (var st in cr.Seats.Where(st => !st.Foreign && IsPeerCard(st.AmId))) _partnerAsked.Remove(st.AmId);
        var pks = cr.Seats.Where(s => s.Dropped && s.PilotKey is not null).Select(s => s.PilotKey!).ToList();
        var to = cr.Seats.Select(s => s.Home).Append(cr.Host)
            .Where(h => h is { Length: > 0 } && h != "self" && h != FedSelfId && h != except).Distinct().ToList();
        foreach (var h in to) _dropOut.Add(new DropNotice(h!, cr.RoomId, pks, cr.FirstDropPk, StartFor(cr.RoomId) != null ? cause : null));
        // (a peer card of a team here gets the room again, with the drop, on the next partner round: asked at once above)
    }

    private static PartnerRoom WithDrops(PartnerRoom r, IReadOnlyCollection<string> pks, string? firstHint = null)
    {
        var seats = r.Seats.Select(s => s.PilotKey is not null && pks.Contains(s.PilotKey) ? s with { Dropped = true } : s).ToList();
        var first = r.FirstDropPk;
        if (first is null)
        {
            var named = pks.Where(Hex16).Distinct().ToList();
            if (firstHint is not null && named.Contains(firstHint)) first = firstHint;
            else if (named.Count == 1) first = named[0];
        }
        return r with
        {
            Seats = seats,
            Ended = "drop", EndedAgoSeconds = r.Ended is null ? 0 : r.EndedAgoSeconds,
            FirstDropPk = first,
        };
    }

    private static bool Hex16(string? s) => s is { Length: 16 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
