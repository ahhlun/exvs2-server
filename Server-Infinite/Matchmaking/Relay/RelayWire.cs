using System.Buffers.Binary;

namespace ServerInfinite.RelayFallback;

using ServerInfinite.Matchmaking;

/// <summary>
/// [2026-12-09 relay fallback] Relay datagram format, shared with the cab hook (big endian):
/// E5 | ver&lt;&lt;4|type | src slot | dst slot | u64 session | u32 seq | payload | SipHash-2-4 MAC (8 bytes, over everything before it).
/// The MAC key is the sending cab's per-room key on the way in and the receiving cab's key on the way out, so a cab
/// knows only its own key. Relay answers (HELLO_ACK, KEEPALIVE) use src slot 0xFF and carry a u32 mask of the slots
/// registered with the relay.
/// </summary>
public static class RelayWire
{
    public const byte Magic = 0xE5, Version = 1, CtrlSlot = 0xFF;
    public const int Header = 16, Mac = 8, Overhead = Header + Mac, MaxSlots = 8, MaxDatagram = 4096;
    public const int Hello = 1, HelloAck = 2, Data = 3, KeepAlive = 4, Bye = 5, Err = 6;
    /// <summary>Hole punch (the hook's HolePunch=1): PUNCH / PUNCH_ACK go cab to cab, signed with a pair key; PUNCH_REQ
    /// asks the relay to coordinate one; PUNCH_GO tells both cabs when and where; PROBE goes to the probe port.</summary>
    public const int Punch = 7, PunchAck = 8, PunchReq = 9, PunchGo = 10, Probe = 11;
    /// <summary>PUNCH_GO payload: peer slot | flags | u16 delay ms | u32 peer ip | u16 peer port | i16 port step | u8 spray |
    /// u8 0 | u32 go id | 16-byte pair key XOR pad.</summary>
    public const int GoLength = 34;

    /// <summary>[2026-12-09 fast room fail] DEAD: before the battle starts, a cab tells the relay which seats of its room it
    /// cannot hear (seat to relay only, signed with its own key). Payload: u32 dead seat mask | u8 reason. The relay answers
    /// with a DEAD back (u32 mask it took) so the hook stops repeating it.</summary>
    public const int Dead = 12, DeadLength = 5;

    /// <summary>[2026-12-10 IPv6 direct] A cab whose hook has Ipv6Direct=1 and a usable global IPv6 address adds it to its
    /// HELLO / KEEPALIVE payload: u8 flags (bit 0 = can punch, bit 1 = IPv6 candidate follows) | 16-byte IPv6 address |
    /// u16 port | u32 mask of the seats whose V6_GO it already holds (Hello6Length bytes in all). Older hooks send 0 or
    /// 1 byte and older relays read only the first byte, so either side can be older.</summary>
    public const int FlagCanPunch = 1, FlagHasV6 = 2, Hello6Length = 23;
    // Negotiated in the existing registration flags. StartFail is ACK-only.
    public const byte StartReport = 4, StartTx = 8, StartRx = 16, StartWaiting = 32, StartFail = 64;
    /// <summary>V6_GO (relay to cab, signed with the receiver's key): both seats of a pair have an IPv6 candidate, so they
    /// check the IPv6 path to each other at the same moment. Payload: peer slot | flags (0) | u16 delay ms |
    /// 16-byte peer IPv6 address | u16 peer port | u32 go id | 16-byte pair key XOR pad (same pad as PUNCH_GO).
    /// The cabs then send the existing signed PUNCH / PUNCH_ACK to each other over IPv6 with that pair key.</summary>
    public const int V6Go = 13, V6GoLength = 42;
    /// <summary>DEAD reasons (the hook's RL_DEAD_*): relayed but silent, went silent, dropped by the relay, another cab said so
    /// (second-hand), silent on the direct path (never sent here), never came, test silence.</summary>
    public const int DeadRelaySilent = 1, DeadWentSilent = 2, DeadRelayDropped = 3, DeadPeerSaid = 4, DeadDirectSilent = 5, DeadNeverCame = 6, DeadTest = 9;
    public static string DeadReasonText(int r) => r switch
    {
        DeadRelaySilent => "relayed-silent", DeadWentSilent => "went-silent", DeadRelayDropped => "relay-dropped", DeadPeerSaid => "peer-said",
        DeadDirectSilent => "direct-silent", DeadNeverCame => "never-came", DeadTest => "test-silence",
        _ => $"r{r}",
    };

    public readonly record struct Head(int Type, int Src, int Dst, ulong Session, uint Seq, int PayloadLength);

    /// <summary>Header fields of a datagram that looks like a relay datagram (MAC not checked yet), or null.</summary>
    public static Head? Parse(ReadOnlySpan<byte> d)
    {
        if (d.Length < Overhead || d.Length > MaxDatagram || d[0] != Magic || d[1] >> 4 != Version) return null;
        return new Head(d[1] & 15, d[2], d[3], BinaryPrimitives.ReadUInt64BigEndian(d[4..]), BinaryPrimitives.ReadUInt32BigEndian(d[12..]), d.Length - Overhead);
    }

    public static bool Verify(ReadOnlySpan<byte> d, ReadOnlySpan<byte> key) =>
        d.Length >= Overhead && BinaryPrimitives.ReadUInt64BigEndian(d[^Mac..]) == SipHash24(key, d[..^Mac]);

    /// <summary>Writes the MAC over d[..^8] into the last 8 bytes.</summary>
    public static void Sign(Span<byte> d, ReadOnlySpan<byte> key) =>
        BinaryPrimitives.WriteUInt64BigEndian(d[^Mac..], SipHash24(key, d[..^Mac]));

    public static byte[] Build(int type, int src, int dst, ulong session, uint seq, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> key)
    {
        var d = new byte[payload.Length + Overhead];
        d[0] = Magic; d[1] = (byte)(Version << 4 | (type & 15)); d[2] = (byte)src; d[3] = (byte)dst;
        BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(4), session);
        BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(12), seq);
        payload.CopyTo(d.AsSpan(Header));
        Sign(d, key);
        return d;
    }

    /// <summary>The pad that hides the pair key in PUNCH_GO: SipHash(receiver key, header || "pk0") || SipHash(.., "pk1"),
    /// big endian (the hook's go_pad).</summary>
    public static byte[] GoPad(ReadOnlySpan<byte> key, ReadOnlySpan<byte> header)
    {
        Span<byte> m = stackalloc byte[Header + 3];
        header[..Header].CopyTo(m); m[Header] = (byte)'p'; m[Header + 1] = (byte)'k';
        var pad = new byte[16];
        m[Header + 2] = (byte)'0'; BinaryPrimitives.WriteUInt64BigEndian(pad, SipHash24(key, m));
        m[Header + 2] = (byte)'1'; BinaryPrimitives.WriteUInt64BigEndian(pad.AsSpan(8), SipHash24(key, m));
        return pad;
    }

    /// <summary>SipHash-2-4, 64-bit tag (reference algorithm; key = 16 bytes, read little endian like the reference).</summary>
    public static ulong SipHash24(ReadOnlySpan<byte> key, ReadOnlySpan<byte> m)
    {
        ulong k0 = BinaryPrimitives.ReadUInt64LittleEndian(key), k1 = BinaryPrimitives.ReadUInt64LittleEndian(key[8..]);
        ulong v0 = 0x736f6d6570736575UL ^ k0, v1 = 0x646f72616e646f6dUL ^ k1, v2 = 0x6c7967656e657261UL ^ k0, v3 = 0x7465646279746573UL ^ k1;
        var end = m.Length - m.Length % 8;
        for (var i = 0; i < end; i += 8)
        {
            var w = BinaryPrimitives.ReadUInt64LittleEndian(m[i..]);
            v3 ^= w; Round(ref v0, ref v1, ref v2, ref v3); Round(ref v0, ref v1, ref v2, ref v3); v0 ^= w;
        }
        var b = (ulong)m.Length << 56;
        for (var i = m.Length - 1; i >= end; i--) b |= (ulong)m[i] << (8 * (i - end));
        v3 ^= b; Round(ref v0, ref v1, ref v2, ref v3); Round(ref v0, ref v1, ref v2, ref v3); v0 ^= b;
        v2 ^= 0xff;
        for (var i = 0; i < 4; i++) Round(ref v0, ref v1, ref v2, ref v3);
        return v0 ^ v1 ^ v2 ^ v3;
    }

    private static void Round(ref ulong v0, ref ulong v1, ref ulong v2, ref ulong v3)
    {
        v0 += v1; v1 = ulong.RotateLeft(v1, 13); v1 ^= v0; v0 = ulong.RotateLeft(v0, 32);
        v2 += v3; v3 = ulong.RotateLeft(v3, 16); v3 ^= v2;
        v0 += v3; v3 = ulong.RotateLeft(v3, 21); v3 ^= v0;
        v2 += v1; v1 = ulong.RotateLeft(v1, 17); v1 ^= v2; v2 = ulong.RotateLeft(v2, 32);
    }
}
