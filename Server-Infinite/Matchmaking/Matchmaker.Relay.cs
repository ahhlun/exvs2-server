using System.Text.Json.Nodes;
using nue.protocol.mms;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

/// <summary>A relay grant for one card's seat: the room, the seat's per-room serial key (the Client finds the cab folder
/// with it) and the grant text the Client writes for that cab's hook.</summary>
public sealed record RelayGrant(uint RoomId, string Sk, string Grant);

/// <summary>
/// [2026-12-09 relay fallback] Rooms get a relay session (docs/RELAY-FALLBACK.md). Local rooms: when the room forms here.
/// Cross-server rooms: the host makes it at commit time when every home of the room supports the relay (fed-relay-v1),
/// and sends each home its own seats' part; otherwise the room has no relay and plays direct, as before.
/// </summary>
public sealed partial class Matchmaker
{
    /// <summary>Null = relay off (no grants, the descriptor doesn't advertise it).</summary>
    public RelayHub? Relay
    {
        get => _relay;
        set
        {
            _relay = value;
            if (value != null) value.DeadSeats = rep => ReportDeadSeats(rep, RelayClock());   // [2026-12-09 fast room fail]
        }
    }
    private RelayHub? _relay;

    /// <summary>The human seats of a room in room order; slot = index among the room's clients.</summary>
    public static List<RelayMember> RelayMembers(IReadOnlyList<RoomClient> clients)
    {
        var list = new List<RelayMember>();
        for (var i = 0; i < clients.Count && i < RelayWire.MaxSlots; i++)
        {
            var c = clients[i].Client;
            if (!Unit.IsHuman(c)) continue;
            var unreachable = RelayHub.IsUnreachable(c.GlobalIpaddress, c.GlobalPort);
            var hard = c.NatMappingType == NatMappingType.NmAddressAndPortDependent;
            list.Add(new RelayMember(i, c.NodeId, NetDiag.Norm(c.GlobalIpaddress), c.GlobalPort, NetDiag.Norm(c.LocalIpaddress), c.LocalPort, hard, unreachable));
        }
        return list;
    }

    /// <summary>Call under _gate (RememberRoom). Local rooms only; a cross-server room's session comes with the commit.</summary>
    private void RelayNoteRoom(Room room)
    {
        if (Relay is not { CanHost: true } hub || room.FedOffer != null) return;
        try { hub.EnsureHosted(room.RoomId, RelayMembers(room.Clients), room.At); } catch (Exception) { }
    }

    /// <summary>
    /// Host side of a cross-server room, just before the commit: the relay part for each home (server id -> JSON), or
    /// null when this room has no relay (relay off here, or a home that doesn't support it).
    /// </summary>
    public Dictionary<string, JsonObject>? RelayForCommit(CrossProposal pr, Func<string, bool> homeSupportsRelay, double now)
    {
        var start = pr.World == 20 && pr.CustomRoomId == 0 && pr.Homes.Count == 1 && pr.Clients.Count == 2 && pr.Clients.All(c => Unit.IsHuman(c.Client))
            ? BeginStart(pr.RoomId, now, true, pr.Homes.Keys.Single(), pr.OfferId) : null;
        var mode = Relay == null ? "off" : Relay.ForwardData ? "forward" : "signal";
        Dictionary<string, JsonObject>? Skip(string reason) { start?.Relay(reason, mode); return null; }
        if (Relay == null) return Skip("disabled");
        if (Relay is not { CanHost: true } hub) return Skip("no-endpoint");
        if (pr.Homes.Count == 0 || !pr.Homes.Keys.All(homeSupportsRelay)) return Skip("unsupported-home");
        var homeOf = new Dictionary<uint, string>();
        foreach (var u in pr.Remote)
            if (u.Remote is { } r)
                foreach (var c in u.Clients) homeOf[c.NodeId] = r.Home;
        if (!hub.EnsureHosted(pr.RoomId, RelayMembers(pr.Clients), now, start)) return Skip("session-failed");
        var parts = new Dictionary<string, JsonObject>();
        foreach (var home in pr.Homes.Keys)
            if (hub.ExportFor(pr.RoomId, node => homeOf.TryGetValue(node, out var h) && h == home) is { } x) parts[home] = x;
        if (parts.Count != pr.Homes.Count) return Skip("export-failed");
        start?.Relay("exported", mode);
        return parts;
    }

    /// <summary>Home side: the host's relay part for our seats of a cross-server room (ignored when relay is off here).</summary>
    public string RelayAdopt(uint roomId, JsonObject part, double now)
    {
        if (Relay == null) return "disabled";
        try
        {
            Relay.Adopt(roomId, part, now, out var reason);
            return reason;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException or System.Text.Json.JsonException)
        {
            return "invalid-fields";
        }
    }

    /// <summary>GET /tag/relay/{pilotId}: the relay grant for this card's seat in its current room, or null.</summary>
    public RelayGrant? RelayGrantFor(uint pilotId, double now)
    {
        if (Relay is not { } hub || pilotId == 0) return null;
        uint roomId, node; string serial;
        lock (_gate)
        {
            if (!_curByAm.TryGetValue(pilotId, out roomId) || !_curRooms.TryGetValue(roomId, out var cr)) return null;
            var seat = cr.Seats.FirstOrDefault(s => s.AmId == pilotId && !s.Foreign && s.Human);
            if (seat is null) return null;
            node = seat.NodeId; serial = seat.Serial;
        }
        bool? cardIn = null;
        try { cardIn = CardIn?.Invoke(pilotId, now); } catch (Exception) { }
        if (cardIn == false) return null;
        return hub.GrantText(roomId, node, now) is { } g ? new RelayGrant(roomId, SeatSerialKey(roomId, serial), g) : null;
    }

    /// <summary>
    /// [relay indicator] The seat's slot in the room's relay session (the number the hook's relay state file counts from,
    /// plus one) and whether the seat is using the relay right now, as far as this server can tell. Slot null = no relay
    /// session here; Relayed false when unknown or direct. Never throws.
    /// </summary>
    public (int? Slot, bool Relayed) RelaySeatInfo(uint roomId, uint nodeId, double now)
    {
        try
        {
            if (Relay is not { } hub || roomId == 0) return (null, false);
            return (hub.SlotOf(roomId, nodeId), hub.SeatUsesRelay(roomId, nodeId, now) == true);
        }
        catch (Exception) { return (null, false); }
    }

    /// <summary>Is this seat on the relay according to the cabs' own reports (the seat is a reporting cab, or a peer one of them reaches
    /// through the relay)? Works for rooms whose relay another server hosts, which this server's hub can't see.</summary>
    private static bool RelayReported((HashSet<string> Sks, HashSet<int> Slots) reports, string? sk, int? slot) =>
        (sk is not null && reports.Sks.Contains(sk)) || (slot is int sl && reports.Slots.Contains(sl));

    /// <summary>Call under _gate: is this local card's seat in its current room using the relay right now?</summary>
    private bool UsesRelayNow(uint pilotId, double now)
    {
        if (pilotId == 0 || !_curByAm.TryGetValue(pilotId, out var roomId) || !_curRooms.TryGetValue(roomId, out var cr)) return false;
        var seat = cr.Seats.FirstOrDefault(s => s.AmId == pilotId && !s.Foreign && s.Human);
        if (seat is null) return false;
        var (slot, hub) = RelaySeatInfo(roomId, seat.NodeId, now);
        return hub || RelayReported(RelayReports(roomId, now), seat.Serial.Length > 0 ? SeatSerialKey(roomId, seat.Serial) : null, slot);
    }

    /// <summary>
    /// [bench hook] True when this cab's traffic in this room went through the relay: a short room then says nothing
    /// about the cab's own connection, so the repeat-failure bench doesn't count it.
    /// </summary>
    public Func<uint, uint, bool>? RelayedInRoom { get; set; }

    private bool BenchIgnoresRelayed(uint roomId, uint node)
    {
        try { return RelayedInRoom is { } f ? f(roomId, node) : Relay?.WasRelayed(roomId, node) == true; }
        catch (Exception) { return false; }
    }
}
