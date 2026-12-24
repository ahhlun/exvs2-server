using System.Text.Json.Nodes;
using ServerInfinite.RelayFallback;

namespace ServerInfinite.Matchmaking;

// One record per public cross-server 1on1, shared by the matchmaker and UDP thread.
// Never call either owner while holding this lock.
internal sealed class OneOnOneStart(double at, bool host, string peer, string offer)
{
    internal const int Window = 65;
    private readonly object _gate = new();
    private readonly double?[] _registered = new double?[2], _reported = new double?[2],
        _sent = new double?[2], _received = new double?[2], _waiting = new double?[2], _last = new double?[2];
    private double? _fetch, _commit, _drop, _data, _signal, _adopt, _candidate, _end;
    private int? _otherFetch;
    private int _copies;
    private bool _peerEnabled;
    private string _source = "-", _cause = "-", _relay = "unknown", _mode = "unknown", _grant = "unknown";
    private int _named;
    internal double At => at;
    internal bool Host => host;
    internal string Peer => peer;
    internal string Offer => offer;
    internal string RelayStatus { get { lock (_gate) return _relay; } }
    internal string Mode { get { lock (_gate) return _mode; } }

    internal void Relay(string status, string mode)
    {
        lock (_gate) { _relay = status; _mode = mode; }
    }

    internal void Adoption(string result, double now)
    {
        lock (_gate) { _grant = result; _adopt ??= now; }
    }

    internal void Commit(double now) { lock (_gate) _commit ??= now; }
    internal void Fetch(double now) { lock (_gate) { _fetch ??= now; _copies = 2; } }
    internal void Forwarded(double now) { lock (_gate) { _data ??= now; _copies = 2; } }
    internal void End(double now) { lock (_gate) { _end ??= now; _copies = 2; } }

    // Piggyback only changed milestones on two signed ticket exchanges. An older or
    // unreachable peer leaves the remote measurements unknown and cannot arm failure.
    private int Offset(double? time) => time.HasValue ? Math.Clamp((int)Math.Round((time.Value - at) * 1000), 0, Window * 1000) : -1;

    internal JsonObject? TakeUpdate(uint room, bool enabled)
    {
        lock (_gate)
        {
            if (_copies == 0 || _commit == null) return null;
            _copies--;
            var update = new JsonObject { ["room"] = room, ["offer"] = offer, ["fetch"] = Offset(_fetch) };
            if (host)
                update["ms"] = new JsonArray(Offset(_registered[0]), Offset(_registered[1]), Offset(_reported[0]), Offset(_reported[1]),
                    Offset(_sent[0]), Offset(_sent[1]), Offset(_received[0]), Offset(_received[1]), Offset(_data), Offset(_candidate), Offset(_signal));
            else update["enabled"] = enabled && _end == null && _drop == null;
            return update;
        }
    }

    internal void ReceiveUpdate(JsonObject update)
    {
        lock (_gate)
        {
            if (update["fetch"] is JsonValue f && f.TryGetValue<int>(out var ms) && ms is >= 0 and <= Window * 1000)
                _otherFetch ??= ms;
            if (host)
            {
                _peerEnabled = update["enabled"] is JsonValue e && e.TryGetValue<bool>(out var on) && on;
                return;
            }
            if (update["ms"] is not JsonArray { Count: 11 } values) return;
            double? AtIndex(int i) => values[i] is JsonValue v && v.TryGetValue<int>(out var t) && t is >= 0 and <= Window * 1000
                ? at + t / 1000.0 : null;
            for (var i = 0; i < 2; i++)
            {
                _registered[i] ??= AtIndex(i);
                _reported[i] ??= AtIndex(i + 2);
                _sent[i] ??= AtIndex(i + 4);
                _received[i] ??= AtIndex(i + 6);
            }
            _data ??= AtIndex(8);
            _candidate ??= AtIndex(9);
            _signal ??= AtIndex(10);
        }
    }

    internal void Drop(bool peer, string cause, int named, double now)
    {
        lock (_gate)
        {
            if (_drop != null) return;
            _drop = now;
            _copies = 2;
            _source = peer ? "peer" : "local";
            _cause = cause;
            _named = named;
        }
    }

    internal byte Observe(int seat, byte flags, double now, bool enabled, bool bothRegistered)
    {
        lock (_gate)
        {
            if (seat > 1 || now - at >= Window || _drop != null || _end != null) return 0;
            void First(ref double? t)
            {
                if (t != null) return;
                t = now;
                _copies = 2;
            }
            First(ref _registered[seat]);
            if ((flags & RelayWire.StartReport) == 0)
            {
                _waiting[seat] = null;
                return RelayWire.StartReport;
            }
            First(ref _reported[seat]);
            if ((flags & RelayWire.StartTx) != 0) First(ref _sent[seat]);
            if ((flags & RelayWire.StartRx) != 0) First(ref _received[seat]);
            if (_received[0] != null && _received[1] != null && _sent[0] != null && _sent[1] != null) return 0;

            // Silence alone is not evidence. Require sustained, fresh reports from both
            // games that they are in the connection wait and actively trying to send.
            var active = bothRegistered && (flags & (RelayWire.StartWaiting | RelayWire.StartTx)) == (RelayWire.StartWaiting | RelayWire.StartTx);
            if (!active || now - _last[seat] > 1.75) _waiting[seat] = null;
            _last[seat] = now;
            if (active) _waiting[seat] ??= now;
            if (_commit != null && _fetch != null && _otherFetch != null && _grant == "adopted" && _data == null &&
                _received[0] == null && _received[1] == null && now - _last[1 - seat] <= 1.5 &&
                now - _waiting[0] >= 10 && now - _waiting[1] >= 10)
            {
                First(ref _candidate);
                if (!enabled || !_peerEnabled) return RelayWire.StartReport;
                First(ref _signal);
                return RelayWire.StartReport | RelayWire.StartFail;
            }
            return RelayWire.StartReport;
        }
    }

    internal string Summary()
    {
        lock (_gate)
        {
            string Ms(double? t) => t.HasValue ? Math.Round((t.Value - at) * 1000).ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "-";
            string Pair(double?[] t) => $"{Ms(t[0])}/{Ms(t[1])}";
            var both = _received[0] is double a && _received[1] is double b ? Ms(Math.Max(a, b)) : "-";
            var traffic = $" reg={Pair(_registered)} report={Pair(_reported)} tx={Pair(_sent)} rx={Pair(_received)}" +
                $" bothRx={both} forwarded={Ms(_data)} candidate={Ms(_candidate)} signal={Ms(_signal)}";
            return $"ROOM-START fes-1on1 role={(host ? "host" : "home")} relativeMs commit={Ms(_commit)} fetch={Ms(_fetch)} " +
                $"peerFetch={_otherFetch?.ToString() ?? "-"} relay={_relay} mode={_mode} grant={_grant}@{Ms(_adopt)}{traffic} end={Ms(_end)} drop={Ms(_drop)} source={_source} cause={_cause} named={_named}";
        }
    }
}

public sealed partial class Matchmaker
{
    private readonly Dictionary<uint, OneOnOneStart> _starts = new();

    private OneOnOneStart? BeginStart(uint room, double now, bool host, string peer, string offer)
    {
        lock (_gate)
        {
            if (_starts.TryGetValue(room, out var existing)) return existing;
            if (_starts.Count >= CurrentRoomMax) return null;
            return _starts[room] = new OneOnOneStart(now, host, peer, offer);
        }
    }

    internal JsonArray? StartUpdates(string peer)
    {
        lock (_gate)
        {
            JsonArray? updates = null;
            foreach (var (room, start) in _starts)
            {
                if (start.Peer != peer || start.TakeUpdate(room, Relay?.OneOnOneStartFail == true) is not { } update) continue;
                (updates ??= new JsonArray()).Add(update);
                if (updates.Count == 16) break;
            }
            return updates;
        }
    }

    internal OneOnOneStart? StartFor(uint room)
    {
        lock (_gate) return _starts.GetValueOrDefault(room);
    }

    internal void FlushStarts(double now)
    {
        lock (_gate)
        {
            foreach (var (id, start) in _starts.Where(x => now - x.Value.At >= OneOnOneStart.Window).ToArray())
            {
                _starts.Remove(id);
                Log?.Invoke(start.Summary());
            }
        }
    }
}
