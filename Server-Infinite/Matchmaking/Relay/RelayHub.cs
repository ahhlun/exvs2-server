using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ServerInfinite.RelayFallback;

using ServerInfinite.Matchmaking;

/// <summary>[2026-12-09 relay fallback] One human seat of a relay room. Addresses are what the cab reported to the
/// matchmaker (the ones the game dials); they only go into that room's grants, never into logs.</summary>
public sealed record RelayMember(int Slot, uint NodeId, string GlobalIp, uint GlobalPort, string LocalIp, uint LocalPort, bool Hard, bool Unreachable);

/// <summary>[2026-12-09 fast room fail] A seat (<paramref name="ReporterSlot"/>) of a hosted room cannot hear these seats before the
/// battle; Reporters = how many different seats of the room have named that seat so far.</summary>
public sealed record RelayDeadReport(uint RoomId, int ReporterSlot, IReadOnlyList<(int Slot, int Reporters)> Dead, int Reason);

/// <summary>
/// [2026-12-09 relay fallback] Relay sessions, one per room. The host of a room (this server for a local room, the
/// hosting server for a cross-server room) owns the session and forwards datagrams; the other servers of a cross-server
/// room only hand their own cabs the grant the host sent with the commit. Thread safe.
/// </summary>
public sealed class RelayHub
{
    private readonly byte[] _secret;
    private readonly object _gate = new();
    private readonly Dictionary<uint, Room> _rooms = new();
    private readonly Dictionary<ulong, Room> _bySession = new();
    private readonly Func<long> _unix;

    public IPEndPoint? Public { get; }
    public int MaxSessions { get; init; } = 1024;
    public int SessionMaxSeconds { get; init; } = 1800;
    /// <summary>Forwarding budget per sending seat AND per destination seat (a seat that relays to three peers has three
    /// budgets, so a room's traffic no longer shares one bucket): datagrams and bytes per second, one second of burst.</summary>
    public int PacketsPerSecondPerLeg { get; init; } = 300;
    public int BytesPerSecondPerLeg { get; init; } = 98304;
    /// <summary>Control datagrams (HELLO, KEEPALIVE, punch requests, probes, BYE) never draw on a peer's budget; they have
    /// their own small one per seat.</summary>
    public const int ControlPacketsPerSecond = 50, ControlBytesPerSecond = 8192;
    /// <summary>Least time between two "throttled" warnings for the same seat of a room (s).</summary>
    public const double ThrottleLogEverySeconds = 10;
    /// <summary>[2026-12-11] Relay.ForwardData: false = signaling only; relayed game datagrams (DATA) are dropped, while
    /// HELLO/KEEPALIVE, punch coordination, probes, IPv6 exchange, DEAD reports and BYE keep working.</summary>
    public bool ForwardData { get; init; } = false;
    public bool OneOnOneStartFail { get; init; }
    public bool PredictFirst { get; init; } = true;
    /// <summary>Coordinate hole punches (Relay.HolePunch) for cabs that say they can.</summary>
    public bool PunchEnabled { get; init; } = true;
    /// <summary>Probe port told to cabs (0 = none).</summary>
    public int ProbePort { get; init; }
    public int SprayPorts { get; init; } = 16;
    public int PunchDelayMs { get; init; } = 150;
    /// <summary>Punch tries per pair per room, and the least time between two.</summary>
    public const int MaxPunchesPerPair = 4;   // [2026-12-12] raised from 2: the hook re-punches a direct pair that goes quiet mid-session
    public const double PunchEverySeconds = 3;
    /// <summary>[2026-12-10] Relay.Ipv6Signal: pass IPv6 candidates between the cabs of a room (V6_GO).</summary>
    public bool Ipv6Signal { get; init; } = true;
    public Action<string>? Log { get; init; }
    /// <summary>[2026-12-09 fast room fail] A seat of a hosted room reported seats it cannot hear (new reports only). Called
    /// outside the relay lock, on the relay thread.</summary>
    public Action<RelayDeadReport>? DeadSeats { get; set; }
    /// <summary>Grants can be handed out for rooms hosted here (a public address is known).</summary>
    public bool CanHost => Public != null;

    public long Forwarded, Dropped, BadMac;

    public RelayHub(byte[] secret, IPEndPoint? publicEndpoint, Func<long>? unixNow = null)
    {
        if (secret.Length < 16) throw new ArgumentException("relay secret too short", nameof(secret));
        _secret = secret;
        Public = publicEndpoint;
        _unix = unixNow ?? (() => DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private sealed class Bucket
    {
        public double At, Packets, Bytes;
        public long Authenticated, AuthenticatedBytes, Admitted, AdmittedBytes;
        public long Forwarded, ForwardedBytes, QueuedEgress, QueuedEgressBytes;
        public long Dropped, DroppedBytes, Replay, Other;
        public long PacketsOnly, BytesOnly, Both;
    }

    private sealed class Leg
    {
        public IPEndPoint? Ep;
        public double LastRx;
        public ulong RxTop, RxWin;
        public uint TxSeq;
        /// <summary>One bucket per destination seat; the last one is the seat's control budget.</summary>
        public readonly Bucket[] Budget = Enumerable.Range(0, RelayWire.MaxSlots + 1).Select(_ => new Bucket()).ToArray();
        public long Fwd, Drops, Throttled;
        public double LastThrottleLog = double.NegativeInfinity;
        public long ThrottledAtLastLog;
        public bool CanPunch;
        public IPEndPoint? ProbeEp;
        /// <summary>[IPv6 direct] the seat's IPv6 candidate (16 bytes + port; null = none) and the seats whose V6_GO it holds.</summary>
        public byte[]? V6;
        public ushort V6Port;
        public uint V6Have;
    }

    private sealed class Room
    {
        public uint RoomId;
        public ulong Session;
        public bool Hosted;
        public double Created, Expires;
        public long ExpiresUnix;
        public string Endpoint = "";
        public RelayMember[] Members = Array.Empty<RelayMember>();
        public byte[]?[] Keys = new byte[]?[RelayWire.MaxSlots];
        public uint[] First = new uint[RelayWire.MaxSlots];
        public Leg[] Legs = Enumerable.Range(0, RelayWire.MaxSlots).Select(_ => new Leg()).ToArray();
        public HashSet<(int A, int B)> RelayedPairs = new();
        /// <summary>[2026-12-16 partner store] Signaling only for this session, whatever ForwardData says.</summary>
        public bool SignalOnly;
        /// <summary>When (relay clock) game data last went through the relay for each directed pair.</summary>
        public Dictionary<(int From, int To), double> RelayedAt = new();
        public uint Registered;
        public Dictionary<(int, int), (double At, int Count)> PunchTries = new();
        public int Punches;
        /// <summary>[IPv6 direct] seats that ever sent a candidate, and pairs that got a V6_GO.</summary>
        public uint V6Seats;
        public HashSet<(int A, int B)> V6Pairs = new();
        public int CheckpointRank;
        public OneOnOneStart? Start;
        /// <summary>[fast room fail] dead seat -> mask of the seats that reported it.</summary>
        public uint[] DeadBy = new uint[RelayWire.MaxSlots];
        /// <summary>[2026-12-13] Seats a cab only passed on as dead (peer-said): not counted as reporters.</summary>
        public uint[] DeadSaid = new uint[RelayWire.MaxSlots];
    }

    public static byte[] DeriveKey(byte[] secret, ulong session, int slot) =>
        HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"exvs2-relay-v1|{session:x16}|{slot}"))[..16];

    // ---------------- prediction ----------------

    /// <summary>Seat with no usable public address, or a carrier-grade NAT / private address as its public one.</summary>
    public static bool IsUnreachable(string? globalIp, uint globalPort)
    {
        var s = NetDiag.Norm(globalIp);
        if (globalPort == 0 || !IPAddress.TryParse(s, out var a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return true;
        var b = a.GetAddressBytes();
        return b[0] == 0 || b[0] == 10 || b[0] == 127 || (b[0] == 100 && (b[1] & 0xC0) == 64) || (b[0] == 172 && (b[1] & 0xF0) == 16) ||
               (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>Pairs that start on the relay: either seat unreachable, or both behind port-changing NATs. Cabs behind the
    /// same public address (same LAN) are never relay first.</summary>
    public static uint FirstMaskFor(RelayMember self, IReadOnlyList<RelayMember> all)
    {
        uint m = 0;
        foreach (var o in all)
        {
            if (o.Slot == self.Slot) continue;
            if (PairNeedsRelay(self, o)) m |= 1u << o.Slot;
        }
        return m;
    }

    /// <summary>[2026-12-10] Would this pair start on the relay (see <see cref="FirstMaskFor"/>)?</summary>
    public static bool PairNeedsRelay(RelayMember a, RelayMember b)
    {
        var sameLan = !a.Unreachable && !b.Unreachable && NetDiag.Norm(a.GlobalIp) == NetDiag.Norm(b.GlobalIp);
        return !sameLan && (a.Unreachable || b.Unreachable || (a.Hard && b.Hard));
    }

    // ---------------- sessions ----------------

    /// <summary>Host side: the relay session of a room (created on first call; later calls return the same).</summary>
    public bool EnsureHosted(uint roomId, IReadOnlyList<RelayMember> members, double now)
        => EnsureHosted(roomId, members, now, null);

    internal bool EnsureHosted(uint roomId, IReadOnlyList<RelayMember> members, double now, OneOnOneStart? start)
    {
        if (!CanHost || members.Count < 2 || members.Any(m => m.Slot < 0 || m.Slot >= RelayWire.MaxSlots)) return false;
        lock (_gate)
        {
            if (_rooms.ContainsKey(roomId)) return true;
            Evict(now);
            var r = new Room
            {
                RoomId = roomId, Hosted = true, Created = now, Expires = now + SessionMaxSeconds, ExpiresUnix = _unix() + SessionMaxSeconds,
                Endpoint = $"{Public!.Address}:{Public.Port}", Members = members.OrderBy(m => m.Slot).ToArray(), Start = start,
            };
            do r.Session = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8)); while (r.Session == 0 || _bySession.ContainsKey(r.Session));
            foreach (var m in r.Members)
            {
                r.Keys[m.Slot] = DeriveKey(_secret, r.Session, m.Slot);
                r.First[m.Slot] = PredictFirst ? FirstMaskFor(m, r.Members) : 0;
            }
            _rooms[roomId] = r;
            _bySession[r.Session] = r;
            var first = r.Members.Count(m => r.First[m.Slot] != 0);
            Log?.Invoke($"RELAY session room={roomId} seats={r.Members.Length} relay-first seats={first}");
            return true;
        }
    }

    /// <summary>
    /// [2026-12-16 partner store] A session that only sets up the direct path (hole punch, port probe, IPv6 candidates);
    /// game data sent to it is dropped even when <see cref="ForwardData"/> is on. Every seat is told to punch first
    /// (first= every other slot), because the address the game dials for the other seat is a stand-in that only names
    /// it. Lasts <paramref name="seconds"/> (capped at 4 hours). False when it can't be hosted or the room id is taken.
    /// </summary>
    public bool EnsureHostedSignalOnly(uint roomId, IReadOnlyList<RelayMember> members, double now, int seconds)
    {
        if (!CanHost || members.Count < 2 || members.Any(m => m.Slot < 0 || m.Slot >= RelayWire.MaxSlots)) return false;
        seconds = Math.Clamp(seconds, 60, 4 * 3600);
        lock (_gate)
        {
            if (_rooms.ContainsKey(roomId)) return false;
            Evict(now);
            var r = new Room
            {
                RoomId = roomId, Hosted = true, Created = now, Expires = now + seconds, ExpiresUnix = _unix() + seconds, SignalOnly = true,
                Endpoint = $"{Public!.Address}:{Public.Port}", Members = members.OrderBy(m => m.Slot).ToArray(),
            };
            do r.Session = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(8)); while (r.Session == 0 || _bySession.ContainsKey(r.Session));
            var all = r.Members.Aggregate(0u, (m, x) => m | 1u << x.Slot);
            foreach (var m in r.Members)
            {
                r.Keys[m.Slot] = DeriveKey(_secret, r.Session, m.Slot);
                r.First[m.Slot] = all & ~(1u << m.Slot);
            }
            _rooms[roomId] = r;
            _bySession[r.Session] = r;
            Log?.Invoke($"RELAY signal-only session room={roomId} seats={r.Members.Length}");
            return true;
        }
    }

    /// <summary>Host side: what one home of a cross-server room needs for its own seats (their keys only).</summary>
    public JsonObject? ExportFor(uint roomId, Func<uint, bool> ownNode)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r) || !r.Hosted) return null;
            var seats = new JsonArray();
            foreach (var m in r.Members)
            {
                var s = new JsonObject
                {
                    ["slot"] = m.Slot, ["node"] = m.NodeId, ["gip"] = m.GlobalIp, ["gport"] = m.GlobalPort, ["lip"] = m.LocalIp, ["lport"] = m.LocalPort,
                };
                if (ownNode(m.NodeId)) { s["key"] = Convert.ToHexString(r.Keys[m.Slot]!).ToLowerInvariant(); s["first"] = r.First[m.Slot]; }
                seats.Add(s);
            }
            return new JsonObject { ["v"] = 1, ["endpoint"] = r.Endpoint, ["session"] = r.Session.ToString("x16"), ["expires"] = r.ExpiresUnix, ["seats"] = seats };
        }
    }

    /// <summary>Home side: keep the host's relay info for this room's own seats. Bad or partial info is ignored (direct play).</summary>
    public bool Adopt(uint roomId, JsonObject o, double now)
        => Adopt(roomId, o, now, out _);

    internal bool Adopt(uint roomId, JsonObject o, double now, out string reason)
    {
        reason = "invalid-header";
        if ((int?)o["v"] != 1 || (string?)o["endpoint"] is not { } ep || !IPEndPoint.TryParse(ep, out var iep) ||
            iep.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || iep.Port == 0 ||
            !ulong.TryParse((string?)o["session"], System.Globalization.NumberStyles.HexNumber, null, out var session) || session == 0 ||
            o["seats"] is not JsonArray arr || arr.Count is < 2 or > RelayWire.MaxSlots)
            return false;
        var exp = (long?)o["expires"] ?? 0;
        var nowU = _unix();
        if (exp <= nowU) { reason = "expired"; return false; }
        var r = new Room { RoomId = roomId, Session = session, Hosted = false, Created = now, Endpoint = $"{iep.Address}:{iep.Port}" };
        r.ExpiresUnix = Math.Min(exp, nowU + SessionMaxSeconds);
        r.Expires = now + (r.ExpiresUnix - nowU);
        var members = new List<RelayMember>();
        reason = "invalid-seat";
        foreach (var n in arr)
        {
            if (n is not JsonObject s || (int?)s["slot"] is not int slot || slot < 0 || slot >= RelayWire.MaxSlots || members.Any(m => m.Slot == slot)) return false;
            members.Add(new RelayMember(slot, (uint?)s["node"] ?? 0, (string?)s["gip"] ?? "", (uint?)s["gport"] ?? 0, (string?)s["lip"] ?? "", (uint?)s["lport"] ?? 0, false, false));
            if ((string?)s["key"] is { Length: 32 } k)
            {
                try { r.Keys[slot] = Convert.FromHexString(k); } catch (FormatException) { reason = "invalid-key"; return false; }
                r.First[slot] = (uint?)s["first"] ?? 0;
            }
        }
        r.Members = members.OrderBy(m => m.Slot).ToArray();
        lock (_gate)
        {
            Evict(now);
            if (_rooms.TryGetValue(roomId, out var old) && old.Hosted) { reason = "host-conflict"; return false; }
            _rooms[roomId] = r;
        }
        reason = r.Keys.Any(k => k != null) ? "adopted" : "no-seat-key";
        return true;
    }

    /// <summary>
    /// The grant text a seat's Client writes for its hook (format: the hook's relay_core.c), or null when this room has no
    /// relay for that seat. Peers without a usable IPv4 address are left out (that pair stays direct).
    /// </summary>
    public string? GrantText(uint roomId, uint nodeId, double now)
        => GrantText(roomId, nodeId, now, long.MaxValue);

    /// <summary>Narrow only the serialized hook expiry; never extend or rotate the hub authorization.</summary>
    public string? GrantText(uint roomId, uint nodeId, double now, long expiresNoLaterThanUnix)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r) || now > r.Expires) return null;
            var expires = Math.Min(r.ExpiresUnix, expiresNoLaterThanUnix);
            if (expiresNoLaterThanUnix != long.MaxValue && expires <= _unix()) return null;
            var me = r.Members.FirstOrDefault(m => m.NodeId == nodeId);
            if (me is null || r.Keys[me.Slot] is not { } key) return null;
            var sb = new StringBuilder();
            sb.Append("v=1\n").Append("relay=").Append(r.Endpoint).Append('\n')
              .Append("session=").Append(r.Session.ToString("x16")).Append('\n')
              .Append("slot=").Append(me.Slot).Append('\n')
              .Append("key=").Append(Convert.ToHexString(key).ToLowerInvariant()).Append('\n')
              .Append("expires=").Append(expires).Append('\n');
            var first = Enumerable.Range(0, RelayWire.MaxSlots).Where(i => (r.First[me.Slot] >> i & 1) != 0).ToList();
            if (first.Count > 0) sb.Append("first=").Append(string.Join(',', first)).Append('\n');
            foreach (var p in r.Members)
            {
                if (p.Slot == me.Slot || !V4(p.GlobalIp, p.GlobalPort, out var g)) continue;
                sb.Append("peer=").Append(p.Slot).Append(',').Append(p.NodeId).Append(',').Append(g);
                if (V4(p.LocalIp, p.LocalPort, out var l) && l != g) sb.Append(',').Append(l);
                sb.Append('\n');
            }
            return sb.ToString();
        }
    }

    private static bool V4(string? ip, uint port, out string text)
    {
        text = "";
        var s = NetDiag.Norm(ip);
        if (port is 0 or > 65535 || !IPAddress.TryParse(s, out var a) || a.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || s is "0.0.0.0") return false;
        text = $"{a}:{port}";
        return true;
    }

    // ---------------- [2026-12-10 no-show seat] who has registered ----------------

    private readonly HashSet<uint> _everRegistered = new();
    private const int EverRegisteredMax = 4096;

    /// <summary>Call under _gate: remember that this node's hook registered at the relay (it speaks the relay).</summary>
    private void NoteRegistered(Room r, int slot)
    {
        var m = r.Members.FirstOrDefault(x => x.Slot == slot);
        if (m is null || m.NodeId == 0) return;
        if (_everRegistered.Count >= EverRegisteredMax) _everRegistered.Clear();
        _everRegistered.Add(m.NodeId);
    }

    /// <summary>The seats of a room hosted here that have registered (bit = slot), or null when this hub does not host the room.</summary>
    public uint? RegisteredMask(uint roomId)
    {
        lock (_gate) return _rooms.TryGetValue(roomId, out var r) && r.Hosted ? r.Registered : null;
    }

    /// <summary>Has this node's hook registered at this relay in any room so far (since the process started)? A seat that did
    /// before and does not now is a seat that is not there; a node that never did may simply run a hook without the relay.</summary>
    public bool HasEverRegistered(uint nodeId)
    {
        lock (_gate) return _everRegistered.Contains(nodeId);
    }

    /// <summary>[bench hook] Did this seat's game traffic go through the relay in this room (either direction)?</summary>
    public bool WasRelayed(uint roomId, uint nodeId)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r)) return false;
            var me = r.Members.FirstOrDefault(m => m.NodeId == nodeId);
            return me != null && r.RelayedPairs.Any(p => p.A == me.Slot || p.B == me.Slot);
        }
    }

    /// <summary>A seat counts as "on the relay" while game data to or from it went through the relay this recently (s).</summary>
    public const double RelayedLiveSeconds = 10;

    /// <summary>[relay indicator] The seat's slot in this room's relay session (hosted here or adopted from the host), or null.</summary>
    public int? SlotOf(uint roomId, uint nodeId)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r)) return null;
            var m = r.Members.FirstOrDefault(x => x.NodeId == nodeId);
            return m?.Slot;
        }
    }

    /// <summary>
    /// [relay indicator] Is this seat using the relay right now (game data to or from it went through the relay within
    /// <see cref="RelayedLiveSeconds"/>)? Null = this server can't tell: the room's relay is hosted elsewhere, or there is
    /// no relay session for it. False = this server carries the room's relay and the seat has none (direct).
    /// </summary>
    public bool? SeatUsesRelay(uint roomId, uint nodeId, double now)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r) || !r.Hosted) return null;
            var me = r.Members.FirstOrDefault(m => m.NodeId == nodeId);
            if (me is null) return null;
            return r.RelayedAt.Any(kv => (kv.Key.From == me.Slot || kv.Key.To == me.Slot) && now - kv.Value <= RelayedLiveSeconds && now >= kv.Value);
        }
    }

    /// <summary>[bench hook] Did traffic between these two seats go through the relay in this room?</summary>
    public bool PairRelayed(uint roomId, uint nodeA, uint nodeB)
    {
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r)) return false;
            var a = r.Members.FirstOrDefault(m => m.NodeId == nodeA); var b = r.Members.FirstOrDefault(m => m.NodeId == nodeB);
            return a != null && b != null && (r.RelayedPairs.Contains((a.Slot, b.Slot)) || r.RelayedPairs.Contains((b.Slot, a.Slot)));
        }
    }

    public int SessionCount { get { lock (_gate) return _rooms.Count; } }

    /// <summary>
    /// IPv6 candidates the relay already holds, copied for a signed-in operator. Not called from
    /// <see cref="Handle"/>. Addresses are not written to the log.
    /// </summary>
    public List<(uint NodeId, string Address, int Port)> CopyV6()
    {
        lock (_gate)
        {
            var list = new List<(uint, string, int)>();
            foreach (var room in _rooms.Values)
            {
                var n = Math.Min(room.Members.Length, room.Legs.Length);
                for (var i = 0; i < n; i++)
                {
                    var raw = room.Legs[i].V6;
                    var port = room.Legs[i].V6Port;
                    if (raw is not { Length: 16 } || port == 0 || !IsGlobalV6(raw) || room.Members[i].NodeId == 0) continue;
                    list.Add((room.Members[i].NodeId, new IPAddress(raw).ToString(), port));
                }
            }
            return list;
        }
    }

    /// <summary>Drops expired sessions (one log line each, counts only).</summary>
    public void Sweep(double now)
    {
        lock (_gate)
        {
            foreach (var r in _rooms.Values.Where(r => now > r.Expires).ToList()) End(r);
        }
    }

    private void Evict(double now)
    {
        foreach (var r in _rooms.Values.Where(r => now > r.Expires).ToList()) End(r);
        if (_rooms.Count >= MaxSessions)
            foreach (var r in _rooms.Values.OrderBy(r => r.Created).Take(_rooms.Count - MaxSessions + 1).ToList()) End(r);
    }

    private void End(Room r)
    {
        _rooms.Remove(r.RoomId);
        _bySession.Remove(r.Session);
        if (r.Hosted && Log != null)
        {
            var fwd = r.Legs.Sum(l => l.Fwd);
            var reg = System.Numerics.BitOperations.PopCount(r.Registered);
            var drops = r.Legs.Select((l, i) => (l, i)).Where(x => x.l.Drops > 0).Select(x => $"{x.i}:{x.l.Drops}");
            var thr = r.Legs.Sum(l => l.Throttled);
            Log($"RELAY end room={r.RoomId} seats={r.Members.Length} registered={reg} relayed pairs={r.RelayedPairs.Count} forwarded={fwd} punches={r.Punches} v6seats={System.Numerics.BitOperations.PopCount(r.V6Seats)} v6pairs={r.V6Pairs.Count} dropped={r.Legs.Sum(l => l.Drops)} throttled={thr}" +
                (r.Legs.Any(l => l.Drops > 0) ? $" dropped-by-seat={string.Join(',', drops)}" : "") +
                " final=true cumulative=true");
            LogCounters(r, final: true);
        }
    }

    /// <summary>A cumulative observation on a new, stronger cause; never expires or changes the session.</summary>
    internal void Checkpoint(uint roomId, string cause)
    {
        if (Log is null) return;
        var rank = cause switch { "drop" => 1, "dead" => 2, "ended" => 3, "failed" => 4, "noshow" => 5, "played" => 6, _ => 0 };
        if (rank == 0) throw new ArgumentOutOfRangeException(nameof(cause));
        lock (_gate)
        {
            if (!_rooms.TryGetValue(roomId, out var r) || !r.Hosted || rank <= r.CheckpointRank) return;
            r.CheckpointRank = rank;
            Log($"RELAY checkpoint room={roomId} reason={cause} final=false cumulative=true");
            LogCounters(r, final: false);
        }
    }

    private void LogCounters(Room r, bool final)
    {
        var buckets = r.Legs.SelectMany(l => l.Budget).ToArray();
        Log?.Invoke($"RELAY totals room={r.RoomId} phase={(final ? "final" : "checkpoint")} cumulative=true" +
            $" authenticated={buckets.Sum(b => b.Authenticated)} authenticatedBytes={buckets.Sum(b => b.AuthenticatedBytes)}" +
            $" admitted={buckets.Sum(b => b.Admitted)} admittedBytes={buckets.Sum(b => b.AdmittedBytes)}" +
            $" forwarded={buckets.Sum(b => b.Forwarded)} forwardedBytes={buckets.Sum(b => b.ForwardedBytes)}" +
            $" queuedEgress={buckets.Sum(b => b.QueuedEgress)} queuedEgressBytes={buckets.Sum(b => b.QueuedEgressBytes)}" +
            $" dropped={buckets.Sum(b => b.Dropped)} droppedBytes={buckets.Sum(b => b.DroppedBytes)}" +
            $" replay={buckets.Sum(b => b.Replay)} other={buckets.Sum(b => b.Other)}" +
            $" packetsOnly={buckets.Sum(b => b.PacketsOnly)} bytesOnly={buckets.Sum(b => b.BytesOnly)} both={buckets.Sum(b => b.Both)}");
        for (var seat = 0; seat < r.Legs.Length; seat++)
            for (var dst = 0; dst < r.Legs[seat].Budget.Length; dst++)
            {
                var b = r.Legs[seat].Budget[dst];
                if (b.Dropped == 0) continue;
                Log?.Invoke($"RELAY counters room={r.RoomId} phase={(final ? "final" : "checkpoint")} cumulative=true seat={seat} " +
                    (dst == RelayWire.MaxSlots ? "budget=control" : $"budget=data to={dst}") +
                    $" authenticated={b.Authenticated} authenticatedBytes={b.AuthenticatedBytes} admitted={b.Admitted} admittedBytes={b.AdmittedBytes}" +
                    $" forwarded={b.Forwarded} forwardedBytes={b.ForwardedBytes} queuedEgress={b.QueuedEgress} queuedEgressBytes={b.QueuedEgressBytes}" +
                    $" dropped={b.Dropped} droppedBytes={b.DroppedBytes} replay={b.Replay} other={b.Other}" +
                    $" packetsOnly={b.PacketsOnly} bytesOnly={b.BytesOnly} both={b.Both}");
            }
    }

    private static Bucket Traffic(Leg leg, int type, int dst) =>
        leg.Budget[type == RelayWire.Data && dst < RelayWire.MaxSlots ? dst : RelayWire.MaxSlots];

    private static void CountDrop(Bucket b, int bytes)
    {
        b.Dropped++;
        b.DroppedBytes += bytes;
    }

    // ---------------- datagrams ----------------

    /// <summary>
    /// One datagram received on the relay port. Returns the datagrams to send (none for anything that isn't valid,
    /// fresh, for a live session and inside the rate limits).
    /// </summary>
    public List<(byte[] Data, IPEndPoint To)> Handle(ReadOnlySpan<byte> d, IPEndPoint from, double now)
    {
        var outQ = new List<(byte[], IPEndPoint)>(1);
        RelayDeadReport? dead = null;
        if (RelayWire.Parse(d) is not { } h || h.Src >= RelayWire.MaxSlots) { Interlocked.Increment(ref Dropped); return outQ; }
        lock (_gate)
        {
            if (!_bySession.TryGetValue(h.Session, out var r) || !r.Hosted || now > r.Expires || r.Keys[h.Src] is not { } kSrc)
            { Dropped++; return outQ; }
            if (!RelayWire.Verify(d, kSrc)) { BadMac++; return outQ; }
            var leg = r.Legs[h.Src];
            var traffic = Traffic(leg, h.Type, h.Dst);
            traffic.Authenticated++;
            traffic.AuthenticatedBytes += d.Length;
            if (!Fresh(leg, h.Seq))
            {
                Dropped++; leg.Drops++;
                traffic.Replay++; CountDrop(traffic, d.Length);
                return outQ;
            }
            if (!Admit(r, leg, h.Src, h.Type, h.Dst, d.Length, now)) { Dropped++; return outQ; }
            leg.LastRx = now;
            switch (h.Type)
            {
                case RelayWire.Hello:
                case RelayWire.KeepAlive:
                    leg.Ep = from;   // MAC + fresh seq: this is the seat (a NAT rebinding moves it)
                    r.Registered |= 1u << h.Src;
                    NoteRegistered(r, h.Src);
                    leg.CanPunch = h.PayloadLength >= 1 && (d[RelayWire.Header] & 1) != 0;   // older hooks send no flags
                    // registered | relay flags (bit 0: punches) | probe port | seats that can punch (older hooks read the first 4 bytes)
                    Span<byte> ans = stackalloc byte[15];
                    BinaryPrimitives.WriteUInt32BigEndian(ans, r.Registered);
                    ans[4] = (byte)(PunchEnabled ? 1 : 0);
                    if (r.Start is { } start)
                        ans[4] |= start.Observe(h.Src, h.PayloadLength > 0 ? d[RelayWire.Header] : (byte)0, now, OneOnOneStartFail, r.Registered == 3);
                    BinaryPrimitives.WriteUInt16BigEndian(ans[5..], (ushort)(PunchEnabled ? ProbePort : 0));
                    BinaryPrimitives.WriteUInt32BigEndian(ans[7..], PunchEnabled ? PunchMask(r) : 0);
                    var fail = (ans[4] & RelayWire.StartFail) != 0;
                    if (fail) BinaryPrimitives.WriteUInt32BigEndian(ans[11..], h.Seq);
                    outQ.Add((RelayWire.Build(h.Type == RelayWire.Hello ? RelayWire.HelloAck : RelayWire.KeepAlive, RelayWire.CtrlSlot, h.Src,
                        r.Session, ++leg.TxSeq, ans[..(fail ? 15 : 11)], kSrc), from));
                    if (Ipv6Signal) V6Exchange(r, h.Src, d.Slice(RelayWire.Header, h.PayloadLength), outQ);
                    break;
                case RelayWire.PunchReq:
                    leg.Ep = from;
                    if (!PunchEnabled || h.Dst >= RelayWire.MaxSlots || h.Dst == h.Src || r.Keys[h.Dst] is not { } kPeer || r.Legs[h.Dst] is not { Ep: not null } pl ||
                        !leg.CanPunch || !pl.CanPunch)
                    {
                        Dropped++; leg.Drops++;
                        traffic.Other++; CountDrop(traffic, d.Length);
                        break;
                    }
                    var pair = (Math.Min(h.Src, h.Dst), Math.Max(h.Src, h.Dst));
                    if (r.PunchTries.TryGetValue(pair, out var tr) && (tr.Count >= MaxPunchesPerPair || now - tr.At < PunchEverySeconds)) break;   // one go answers both cabs' requests
                    r.PunchTries[pair] = (now, tr.Count + 1);
                    r.Punches++;
                    var goId = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4)) | 1;
                    var kPair = HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes($"exvs2-punch-v1|{r.Session:x16}|{pair.Item1}|{pair.Item2}|{goId:x8}"))[..16];
                    outQ.Add((Go(r, h.Src, h.Dst, goId, kPair, kSrc), leg.Ep));
                    outQ.Add((Go(r, h.Dst, h.Src, goId, kPair, kPeer), pl.Ep));
                    break;
                case RelayWire.Data:
                    if (!ForwardData || r.SignalOnly)
                    {
                        // signaling only: never forward game traffic, and never count it as relayed
                        Dropped++; leg.Drops++;
                        traffic.Other++; CountDrop(traffic, d.Length);
                        break;
                    }
                    if (h.Dst >= RelayWire.MaxSlots || h.Dst == h.Src || r.Keys[h.Dst] is not { } kDst || r.Legs[h.Dst].Ep is not { } to)
                    {
                        Dropped++; leg.Drops++;
                        traffic.Other++; CountDrop(traffic, d.Length);
                        break;
                    }
                    leg.Ep = from;
                    r.Registered |= 1u << h.Src;
                    NoteRegistered(r, h.Src);
                    var fwd = d.ToArray();
                    RelayWire.Sign(fwd, kDst);
                    outQ.Add((fwd, to));
                    r.RelayedPairs.Add((h.Src, h.Dst));
                    r.RelayedAt[(h.Src, h.Dst)] = now;
                    leg.Fwd++;
                    Forwarded++;
                    traffic.Forwarded++;
                    traffic.ForwardedBytes += fwd.Length;
                    if (r.Start != null && traffic.Forwarded == 1) r.Start.Forwarded(now);
                    break;
                case RelayWire.Dead:
                    if (h.PayloadLength < RelayWire.DeadLength)
                    {
                        Dropped++;
                        traffic.Other++; CountDrop(traffic, d.Length);
                        break;
                    }
                    leg.Ep = from;
                    uint seats = 0;
                    foreach (var m in r.Members) seats |= 1u << m.Slot;
                    var mask = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(RelayWire.Header, 4)) & seats & ~(1u << h.Src);
                    Span<byte> took = stackalloc byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(took, mask);
                    outQ.Add((RelayWire.Build(RelayWire.Dead, RelayWire.CtrlSlot, h.Src, r.Session, ++leg.TxSeq, took, kSrc), from));
                    var fresh = new List<(int Slot, int Reporters)>();
                    var reason = d[RelayWire.Header + 4];
                    // [2026-12-13 room disconnect v2] a cab passing on another cab's report (peer-said) is not one more reporter
                    var firstHand = reason != RelayWire.DeadPeerSaid;
                    for (var s = 0; s < RelayWire.MaxSlots; s++)
                    {
                        if ((mask & (1u << s)) == 0 || ((r.DeadBy[s] | r.DeadSaid[s]) & (1u << h.Src)) != 0) continue;
                        if (firstHand) r.DeadBy[s] |= 1u << h.Src; else r.DeadSaid[s] |= 1u << h.Src;
                        fresh.Add((s, System.Numerics.BitOperations.PopCount(r.DeadBy[s])));
                    }
                    if (fresh.Count == 0) break;
                    Log?.Invoke($"RELAY dead room={r.RoomId} from seat {h.Src} seats=[{string.Join(",", fresh.Select(f => $"{f.Slot}x{f.Reporters}"))}] " +
                                $"reason={RelayWire.DeadReasonText(reason)}");
                    dead = new RelayDeadReport(r.RoomId, h.Src, fresh, reason);
                    break;
                case RelayWire.Bye:
                    if (leg.Ep != null && leg.Ep.Equals(from)) { leg.Ep = null; leg.V6 = null; leg.V6Have = 0; r.Registered &= ~(1u << h.Src); }
                    break;
                default:
                    Dropped++; leg.Drops++;
                    traffic.Other++; CountDrop(traffic, d.Length);
                    break;
            }
            traffic.QueuedEgress += outQ.Count;
            foreach (var packet in outQ) traffic.QueuedEgressBytes += packet.Item1.Length;
        }
        if (dead != null && DeadSeats is { } cb)
            try { cb(dead); } catch (Exception) { }
        return outQ;
    }

    /// <summary>[2026-12-10 IPv6 direct] Global unicast (2000::/3), not Teredo (2001::/32), 6to4 (2002::/16) or the
    /// documentation prefix (2001:db8::/32). Only such addresses are passed between cabs.</summary>
    public static bool IsGlobalV6(ReadOnlySpan<byte> a)
    {
        if (a.Length != 16 || (a[0] & 0xE0) != 0x20) return false;
        if (a[0] == 0x20 && a[1] == 0x01 && a[2] == 0x00 && a[3] == 0x00) return false;   // Teredo
        if (a[0] == 0x20 && a[1] == 0x02) return false;                                    // 6to4
        if (a[0] == 0x20 && a[1] == 0x01 && a[2] == 0x0d && a[3] == 0xb8) return false;   // documentation
        return true;
    }

    /// <summary>[IPv6 direct] A registration from seat <paramref name="src"/> (payload <paramref name="p"/>): record its
    /// candidate; send it a V6_GO for every other seat with a candidate that it does not hold yet, and when its candidate
    /// is new or changed, send every such seat a V6_GO about it, so both cabs of a pair start at about the same time.
    /// Addresses are never logged.</summary>
    private void V6Exchange(Room r, int src, ReadOnlySpan<byte> p, List<(byte[], IPEndPoint)> outQ)
    {
        var leg = r.Legs[src];
        if (p.Length < RelayWire.Hello6Length || (p[0] & RelayWire.FlagHasV6) == 0 || !IsGlobalV6(p.Slice(1, 16)) ||
            BinaryPrimitives.ReadUInt16BigEndian(p[17..]) == 0)
        {
            leg.V6 = null; leg.V6Port = 0; leg.V6Have = 0;   // an older hook, Ipv6Direct=0, or no usable IPv6 now
            return;
        }
        var addr = p.Slice(1, 16).ToArray();
        var port = BinaryPrimitives.ReadUInt16BigEndian(p[17..]);
        var changed = leg.V6 is null || !leg.V6.AsSpan().SequenceEqual(addr) || leg.V6Port != port;
        leg.V6 = addr; leg.V6Port = port;
        leg.V6Have = BinaryPrimitives.ReadUInt32BigEndian(p[19..]);
        r.V6Seats |= 1u << src;
        for (var o = 0; o < RelayWire.MaxSlots; o++)
        {
            if (o == src || r.Legs[o] is not { V6: not null, Ep: not null } ol || r.Keys[o] is not { } kO || r.Keys[src] is not { } kS) continue;
            if (changed || (leg.V6Have & (1u << o)) == 0) outQ.Add((V6GoFor(r, src, o, kS), leg.Ep!));
            if (changed) outQ.Add((V6GoFor(r, o, src, kO), ol.Ep!));
            r.V6Pairs.Add((Math.Min(src, o), Math.Max(src, o)));
        }
    }

    /// <summary>[IPv6 direct] V6_GO for seat <paramref name="to"/> about seat <paramref name="peer"/>. The go id and pair key
    /// depend only on the session and the pair, so a repeated V6_GO is the same check, not a new one.</summary>
    private byte[] V6GoFor(Room r, int to, int peer, byte[] kTo)
    {
        int a = Math.Min(to, peer), b = Math.Max(to, peer);
        var mat = HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes($"exvs2-v6-v1|{r.Session:x16}|{a}|{b}"));
        var goId = BinaryPrimitives.ReadUInt32BigEndian(mat.AsSpan(16)) | 1;
        var pl = r.Legs[peer];
        var p = new byte[RelayWire.V6GoLength];
        p[0] = (byte)peer;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)PunchDelayMs);
        pl.V6!.CopyTo(p.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(20), pl.V6Port);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(22), goId);
        var d = RelayWire.Build(RelayWire.V6Go, RelayWire.CtrlSlot, to, r.Session, ++r.Legs[to].TxSeq, p, kTo);
        var pad = RelayWire.GoPad(kTo, d);
        for (var i = 0; i < 16; i++) d[RelayWire.Header + 26 + i] = (byte)(mat[i] ^ pad[i]);
        RelayWire.Sign(d, kTo);
        return d;
    }

    private static uint PunchMask(Room r)
    {
        uint m = 0;
        for (var i = 0; i < RelayWire.MaxSlots; i++) if (r.Legs[i].CanPunch && r.Legs[i].Ep != null) m |= 1u << i;
        return m;
    }

    /// <summary>How the router of a seat picks outside ports, from its main and probe ports: 0 = keeps the port (or
    /// unknown / random: no guessing), +-1 for small steps (other traffic may sit between the two), else the step up to 64.</summary>
    public static int PortStep(IPEndPoint? main, IPEndPoint? probe)
    {
        if (main is null || probe is null || !main.Address.Equals(probe.Address)) return 0;
        var raw = probe.Port - main.Port;
        if (raw == 0 || raw is > 64 or < -64) return 0;
        return raw is >= -3 and <= 3 ? Math.Sign(raw) : raw;
    }

    /// <summary>PUNCH_GO for seat <paramref name="to"/> about seat <paramref name="peer"/>, signed with and pair key hidden for <paramref name="kTo"/>.</summary>
    private byte[] Go(Room r, int to, int peer, uint goId, byte[] kPair, byte[] kTo)
    {
        var pl = r.Legs[peer];
        var step = PortStep(pl.Ep, pl.ProbeEp);
        var p = new byte[RelayWire.GoLength];
        p[0] = (byte)peer;
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)PunchDelayMs);
        pl.Ep!.Address.TryWriteBytes(p.AsSpan(4, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(8), (ushort)pl.Ep.Port);
        BinaryPrimitives.WriteInt16BigEndian(p.AsSpan(10), (short)step);
        p[12] = (byte)(step != 0 ? SprayPorts : 0);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(14), goId);
        var d = RelayWire.Build(RelayWire.PunchGo, RelayWire.CtrlSlot, to, r.Session, ++r.Legs[to].TxSeq, p, kTo);
        var pad = RelayWire.GoPad(kTo, d);
        for (var i = 0; i < 16; i++) d[RelayWire.Header + 18 + i] = (byte)(kPair[i] ^ pad[i]);
        RelayWire.Sign(d, kTo);
        return d;
    }

    /// <summary>A datagram on the probe port: a valid PROBE from a registered seat records the outside address it came
    /// from. Never answered (so the port can't be used to bounce traffic).</summary>
    public bool HandleProbe(ReadOnlySpan<byte> d, IPEndPoint from, double now)
    {
        if (RelayWire.Parse(d) is not { Type: RelayWire.Probe } h || h.Src >= RelayWire.MaxSlots) { Interlocked.Increment(ref Dropped); return false; }
        lock (_gate)
        {
            if (!_bySession.TryGetValue(h.Session, out var r) || !r.Hosted || now > r.Expires || r.Keys[h.Src] is not { } k) { Dropped++; return false; }
            if (!RelayWire.Verify(d, k)) { BadMac++; return false; }
            var leg = r.Legs[h.Src];
            var traffic = Traffic(leg, h.Type, h.Dst);
            traffic.Authenticated++;
            traffic.AuthenticatedBytes += d.Length;
            if (!Fresh(leg, h.Seq))
            {
                Dropped++;
                traffic.Replay++; CountDrop(traffic, d.Length);
                return false;
            }
            if (!Admit(r, leg, h.Src, h.Type, h.Dst, d.Length, now)) { Dropped++; return false; }
            leg.ProbeEp = from;
            return true;
        }
    }

    /// <summary>64-entry replay window per sending seat (seq 0 is never valid).</summary>
    private static bool Fresh(Leg l, uint seq)
    {
        ulong q = seq;
        if (q == 0) return false;
        if (q > l.RxTop) { var sh = q - l.RxTop; l.RxWin = sh >= 64 ? 0 : l.RxWin << (int)sh; l.RxWin |= 1; l.RxTop = q; return true; }
        var back = l.RxTop - q;
        if (back >= 64 || (l.RxWin >> (int)back & 1) != 0) return false;
        l.RxWin |= 1UL << (int)back;
        return true;
    }

    /// <summary>
    /// Token buckets: datagrams and bytes per second (one second of burst) per sending seat and per destination seat, so a
    /// seat that relays to several peers is not squeezed into one budget. Control datagrams use the seat's own small control
    /// bucket and never take budget from game data. Over-budget datagrams are counted per seat; the first one in a while
    /// logs one throttled warning (room and seat only).
    /// </summary>
    private bool Admit(Room r, Leg l, int src, int type, int dst, int bytes, double now)
    {
        var data = type == RelayWire.Data && dst < RelayWire.MaxSlots;
        var b = Traffic(l, type, dst);
        var pps = data ? PacketsPerSecondPerLeg : ControlPacketsPerSecond;
        var bps = data ? BytesPerSecondPerLeg : ControlBytesPerSecond;
        if (b.At == 0) { b.At = now; b.Packets = pps; b.Bytes = bps; }
        var dt = Math.Max(0, now - b.At);
        b.At = now;
        b.Packets = Math.Min(pps, b.Packets + dt * pps);
        b.Bytes = Math.Min(bps, b.Bytes + dt * bps);
        var packetsLow = b.Packets < 1;
        var bytesLow = b.Bytes < bytes;
        if (packetsLow || bytesLow)
        {
            l.Drops++; l.Throttled++;
            CountDrop(b, bytes);
            if (packetsLow && bytesLow) b.Both++;
            else if (packetsLow) b.PacketsOnly++;
            else b.BytesOnly++;
            if (Log != null && r.Hosted && now - l.LastThrottleLog >= ThrottleLogEverySeconds)
            {
                var reason = packetsLow && bytesLow ? "BOTH" : packetsLow ? "PACKETS_ONLY" : "BYTES_ONLY";
                Log(FormattableString.Invariant($"RELAY throttled room={r.RoomId} seat={src} {(data ? "to=" + dst : "control")} dropped={l.Throttled - l.ThrottledAtLastLog} reason={reason} packetsLeft={b.Packets:0.###} bytesLeft={b.Bytes:0.###} datagramBytes={bytes} pps={pps} bps={bps}"));
                l.LastThrottleLog = now; l.ThrottledAtLastLog = l.Throttled;
            }
            return false;
        }
        b.Packets -= 1; b.Bytes -= bytes;
        b.Admitted++;
        b.AdmittedBytes += bytes;
        return true;
    }
}
