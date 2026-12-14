using nue.protocol.mms;
using ServerInfinite.Matchmaking;
using Xunit;

namespace Matchmaking.Tests;

/// <summary>
/// [2026-12-12 pair re-entry hold] A cab that left a team room and searches alone with the game's CPU partner is held for a few seconds
/// until its teammate's search arrives, instead of being placed at once with that CPU partner. Fake entries only.
/// </summary>
public class PairReentryHoldTests
{
    private const uint Mix = 23;
    // team: nodes 1001 + 1003 (one search), solos 1011 and 1013 make the first 4-human room
    private const uint A = 1001, B = 1003, C = 1011, D = 1013, E = 1021, F = 1023;

    private static Client Cl(uint node, bool human = true)
    {
        var c = new Client
        {
            NodeId = node, PcbSerial = human ? $"P{node}" : Matchmaker.NpcSerial, LocId = $"L{node}", PrefCode = 13,
            GlobalIpaddress = "203.0.113.1", NatMappingType = NatMappingType.NmEndpointIndependent,
            NatFilteringType = NatFilteringType.NfEndpointIndependent
        };
        c.Properties.Add(new Client.Property { PropertyId = 0, PropertyValue = human ? "Y" : "N" });
        return c;
    }

    /// <summary>A search by <paramref name="me"/>: alone, with a human <paramref name="mate"/>, or with the game's CPU partner.</summary>
    private static Request.EntryMatching Entry(uint me, uint apply = 1, uint? mate = null, bool cpu = false)
    {
        var e = new Request.EntryMatching
        {
            ApplyId = apply, Myclient = Cl(me), MatchingTimeout = 150, Myplayer = new Player { BanapassportAmId = me },
            World = new World { MuchaGameId = "GIB1", Version = 1, WorldId = Mix }
        };
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 1, parameter = 0 });
        e.Myplayer.Parameters.Add(new Player.Parameter { AttributeId = 2, parameter = 0 });
        if (mate != null)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(mate.Value), Player = new Player { BanapassportAmId = mate.Value } });
        else if (cpu)
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(me + 500, false), Player = new Player { BanapassportAmId = 0 } });
        return e;
    }

    private static Matchmaker New(List<string> log, double hold = 6) => new(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1)
    {
        StaleAfter = 1e6, MaxFillWait = 90, InStoreFillAfter = 60, InStoreMaxFillWait = 120,
        NoCpuPartner = true, PlaceCpuPartnerTeams = true, CpuPartnerCancelSeconds = 5,
        Log = log.Add, PairReentryHoldSeconds = hold,
    };

    private static Matchmaker.Room? RoomOf(Matchmaker mm, uint node, double t) => mm.Check(node, t).Room;

    /// <summary>The team A+B and the solos C and D play one room at t=0; A and B are its teammates, E and F then wait as solos.</summary>
    private static void PlayTeamRoom(Matchmaker mm, bool asTeam = true)
    {
        if (asTeam) mm.Entry(Entry(A, mate: B), 0);
        else { mm.Entry(Entry(A), 0); mm.Entry(Entry(B), 0); }
        mm.Entry(Entry(C), 1);
        mm.Entry(Entry(D), 1);
        foreach (var n in new[] { A, C, D }) Assert.NotNull(RoomOf(mm, n, 2));
        if (!asTeam) Assert.NotNull(RoomOf(mm, B, 2));
    }

    private static void SoloWaiters(Matchmaker mm, double t)
    {
        mm.Entry(Entry(E), t);
        mm.Entry(Entry(F), t);
    }

    [Fact]
    public void WithoutTheHold_TheFirstCabIsPlacedAtOnceWithItsCpuPartner()
    {
        var log = new List<string>();
        var mm = New(log, hold: 0);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.NotNull(RoomOf(mm, A, 100));   // the old behavior (the bug): a CPU-filled room while the teammate is on its way
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
    }

    [Fact]
    public void FirstCabOfABrokenTeam_IsHeld_NotPlacedWithItsCpuPartner()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(A, apply: 2, cpu: true), 100));
        foreach (var t in new[] { 100.0, 102, 104, 105.5 })
        {
            var r = mm.Check(A, t);
            Assert.Equal(ErrorCode.Success, r.Code);   // keeps polling: not cancelled, not dropped
            Assert.Null(r.Room);
        }
        Assert.Single(log, l => l.Contains("PAIR-HOLD node=1001 ") && l.Contains("teammate node=1003"));
        Assert.Equal(1, mm.PairReentryHoldCount);
        // the solos that wait are not touched
        Assert.Null(RoomOf(mm, E, 105.5));
    }

    [Fact]
    public void TeammateArrives_HoldEndsAtOnce_AndTheLogSaysSo()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.Null(RoomOf(mm, A, 102));
        mm.Entry(Entry(B, apply: 2, cpu: true), 103);   // the other half of the broken team
        var ra = RoomOf(mm, A, 103.5);
        var rb = RoomOf(mm, B, 103.5);
        Assert.True(ra != null || rb != null);          // matching is as before: nobody waits for the full hold
        Assert.Contains((ra ?? rb)!.Clients, rc => !Matchmaker.Unit.IsHuman(rc.Client));
        Assert.Single(log, l => l.Contains("PAIR-HOLD-END node=1001") && l.Contains("teammate entered"));
        Assert.Equal(0, mm.PairReentryHoldExpiredCount);
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD node=1003"));   // the second cab is never held
    }

    [Fact]
    public void NoTeammate_HoldExpiresAfterTheShortLimit_ThenMatchesAsBefore()
    {
        var log = new List<string>();
        var mm = New(log, hold: 6);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.Null(RoomOf(mm, A, 105.9));
        var room = RoomOf(mm, A, 106.1);
        Assert.NotNull(room);                            // the hold is over: a room with its CPU partner as before
        Assert.Single(log, l => l.Contains("PAIR-HOLD-END node=1001") && l.Contains("no teammate within 6s"));
        Assert.Equal(1, mm.PairReentryHoldExpiredCount);
    }

    [Fact]
    public void TeammateAlreadyEntered_FirstCabIsNeverHeld()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(B, apply: 2, cpu: true), 99);    // B is first this time and is held; A then arrives
        Assert.Null(RoomOf(mm, B, 99.5));
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.Equal(1, mm.PairReentryHoldCount);
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD node=1001"));
        Assert.True(RoomOf(mm, A, 100.5) != null || RoomOf(mm, B, 100.5) != null);
    }

    [Fact]
    public void TwoSolosPutOnOneSide_AreNotATeam_NoHold()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm, asTeam: false);                 // A and B entered as two solos: not a paired room
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, cpu: true), 100);
        Assert.NotNull(RoomOf(mm, A, 100));
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
        Assert.Equal(0, mm.PairReentryHoldCount);
    }

    [Fact]
    public void AllHumanSearches_AreNeverHeld()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2), 100);               // alone, no CPU partner (a solo search)
        mm.Entry(Entry(B, apply: 2), 100);
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
        Assert.True(RoomOf(mm, A, 100.5) != null || RoomOf(mm, E, 100.5) != null);
    }

    [Fact]
    public void TheTeamReEntersTogether_NoHold_AndNoChangeToMatching()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 90);
        mm.Entry(Entry(A, apply: 2, mate: B), 100);      // the normal case: one search with both nodes
        Assert.NotNull(RoomOf(mm, A, 100));
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
    }

    [Fact]
    public void LongAfterTheRoom_TheMemoryIsNotUsed()
    {
        var log = new List<string>();
        var mm = New(log);
        PlayTeamRoom(mm);
        SoloWaiters(mm, 1990);
        mm.Entry(Entry(A, apply: 2, cpu: true), 2000);   // beyond ContinuePairWindow (900 s)
        Assert.NotNull(RoomOf(mm, A, 2000));
        Assert.DoesNotContain(log, l => l.Contains("PAIR-HOLD"));
    }

    [Fact]
    public void HoldOff_ByDefaultOnTheMatchmaker()
    {
        Assert.Equal(0, new Matchmaker(fillAfter: 30, allowPartial: true, softWait: 15, seed: 1).PairReentryHoldSeconds);
    }

    private static Matchmaker HumanOnly(List<string>? log = null)
    {
        var mm = New(log ?? new(), new ServerInfinite.Models.Config.OnlineMatchingConfigurations().PairReentryHoldSeconds);
        mm.PairReunionEnabled = true;
        mm.PlaceCpuPartnerTeams = false;
        mm.PairNeverCpu = true;
        mm.PairPracticeSearch = true;
        mm.BindNodesToSource = true;
        return mm;
    }

    private static void AssertReunited(Matchmaker mm, double now, uint aApply = 2, uint bApply = 17)
    {
        SoloWaiters(mm, now);
        var a = mm.Check(A, now + .1);
        var b = mm.Check(B, now + .1);
        Assert.Equal(ErrorCode.Success, a.Code);
        Assert.Equal(ErrorCode.Success, b.Code);
        Assert.NotNull(a.Room);
        Assert.Same(a.Room, b.Room);
        Assert.Equal(aApply, a.ApplyId);
        Assert.Equal(bApply, b.ApplyId);
        Assert.Equal(4, a.Room.Clients.Count);
        Assert.All(a.Room.Clients, rc => Assert.True(Matchmaker.Unit.IsHuman(rc.Client)));
        Assert.Equal(a.Room.Clients.Single(rc => rc.Client.NodeId == A).GroupId,
            a.Room.Clients.Single(rc => rc.Client.NodeId == B).GroupId);
    }

    [Theory]
    [InlineData(7.6)]
    [InlineData(9.0)]
    public void StaggeredEntries_ReuniteAfterCpuDeadline_AndBothPollersGetOwnApply(double gap)
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(A, 2, cpu: true), 100, "203.0.113.1"));
        Assert.Equal(ErrorCode.Success, mm.Check(A, 106, "203.0.113.1").Code);
        Assert.Null(mm.Check(A, 106, "203.0.113.1").Room);
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(B, 17, cpu: true), 100 + gap, "203.0.113.1"));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(A, 2, cpu: true), 100 + gap + .01, "203.0.113.1"));
        Assert.Equal(ErrorCode.Success, mm.Entry(Entry(B, 17, cpu: true), 100 + gap + .02, "203.0.113.1"));
        AssertReunited(mm, 100 + gap + .1);
        var line = Assert.Single(log, l => l.StartsWith("PAIR-DIAG ") && l.Contains("\"decision\":\"reunited\""));
        Assert.DoesNotContain("203.0.113", line);
        Assert.DoesNotContain("P1001", line);
        Assert.DoesNotContain("\"node\"", line);
    }

    [Theory]
    [InlineData(15)]
    [InlineData(15.1)]
    public void WindowExpiry_ReturnsCurrentCpuCancellation_AndCannotRevive(double gap)
    {
        var mm = HumanOnly();
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        Assert.Equal(ErrorCode.Success, mm.Check(A, 114.99).Code);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(A, 115).Code);
        mm.Entry(Entry(B, 17, cpu: true), 100 + gap);
        mm.Entry(Entry(A, 3, cpu: true), 100 + gap + .01);
        SoloWaiters(mm, 100 + gap + .02);
        Assert.Null(mm.Check(A, 100 + gap + .1).Room);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(A, 106 + gap).Code);
    }

    [Theory]
    [InlineData("opponent")]
    [InlineData("world")]
    [InlineData("attribute")]
    [InlineData("pilot")]
    [InlineData("serial")]
    [InlineData("global")]
    [InlineData("region")]
    [InlineData("blocked-pilot")]
    [InlineData("blocked-location")]
    [InlineData("solo")]
    [InlineData("new-node")]
    [InlineData("netcode")]
    public void IncompatibleOrUntrustedCandidates_NeverReunite(string reason)
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        if (reason == "region") mm.Realms = new List<(string, string)> { ("a", "203.0.113.0/24") };
        mm.Entry(Entry(A, 2, cpu: true), 100);
        var candidate = Entry(reason == "opponent" ? C : B, 17, cpu: true);
        switch (reason)
        {
            case "world": candidate.World.WorldId = 18; break;
            case "attribute": candidate.Myplayer.Parameters[0].parameter = 99; break;
            case "pilot": candidate.Myplayer.BanapassportAmId = 99999; break;
            case "serial": candidate.Myclient.PcbSerial = "different"; break;
            case "global": candidate.Myclient.GlobalIpaddress = "198.51.100.1"; break;
            case "region":
                // Preserve cabinet identity, but resolve the second current entry into a non-overlapping realm.
                mm.Realms = new List<(string, string)> { ("b", "203.0.113.0/24") };
                break;
            case "blocked-pilot": candidate.BlBanapassportAmIds = new[] { A }; break;
            case "blocked-location": candidate.BlLocIds.Add($"L{A}"); break;
            case "solo": candidate.Groups.Clear(); break;
            case "new-node": candidate.Myclient.NodeId += 10000; break;
            case "netcode":
                mm.RequireNetcodeActive = true;
                mm.NetcodeStatusOf = _ => null;
                break;
        }
        mm.Entry(candidate, 108);
        SoloWaiters(mm, 108.1);
        Assert.Null(mm.Check(A, 108.2).Room);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
    }

    [Theory]
    [InlineData(A)]
    [InlineData(B)]
    public void EitherSideCancels_ConsumesPreviousPairEvenOnRetry(uint canceller)
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        mm.Cancel(canceller, 102, applyId: canceller == A ? 2u : 0u);
        mm.Entry(Entry(A, 3, cpu: true), 103);
        mm.Entry(Entry(B, 17, cpu: true), 108);
        SoloWaiters(mm, 108.1);
        Assert.Null(mm.Check(B, 108.2).Room);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
    }

    [Fact]
    public void ReunitedSearch_PreservesSourceAndBothApplyCancelGuards()
    {
        var mm = HumanOnly();
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100, "203.0.113.1");
        mm.Entry(Entry(B, 17, cpu: true), 108, "203.0.113.2");
        Assert.Equal(ErrorCode.ErrDuplicateEntry, mm.Entry(Entry(B, 17, cpu: true), 108.1, "203.0.113.9"));
        mm.Cancel(A, 109, 1, "203.0.113.1");
        mm.Cancel(B, 109, 2, "203.0.113.2");
        mm.Cancel(B, 109, 17, "203.0.113.9");
        Assert.Equal(ErrorCode.Success, mm.Check(A, 109, "203.0.113.1").Code);
        Assert.Null(mm.Check(B, 109, "203.0.113.9").Room);
        AssertReunited(mm, 110);
        // Even after matching, a late member cancel must not mark its seat ended.
        mm.Cancel(B, 110.2, 2, "203.0.113.2");
        Assert.NotNull(mm.Check(B, 110.3, "203.0.113.2").Room);
    }

    [Theory]
    [InlineData(A, 2)]
    [InlineData(B, 17)]
    public void CurrentCancelOfEitherReunitedPoller_CancelsWholeQueuedTeam(uint node, uint apply)
    {
        var mm = HumanOnly();
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        mm.Entry(Entry(B, 17, cpu: true), 108);
        mm.Cancel(node, 109, apply);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(node == A ? B : A, 109.1).Code);
    }

    [Fact]
    public void ReplacementAttempt_CannotExtendTheOriginalWindow()
    {
        var mm = HumanOnly();
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        mm.Entry(Entry(A, 3, cpu: true), 104);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(A, 109.1).Code);
        mm.Entry(Entry(B, 17, cpu: true), 110);
        SoloWaiters(mm, 110.1);
        Assert.Null(mm.Check(B, 110.2).Room);
    }

    [Fact]
    public void DifferentCustomRooms_AreNeverMerged()
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        var a = Entry(A, 2, cpu: true);
        var b = Entry(B, 17, cpu: true);
        a.World.WorldId = b.World.WorldId = 26;
        a.Myplayer.Parameters[1].parameter = 101;
        b.Myplayer.Parameters[1].parameter = 102;
        mm.Entry(a, 100);
        mm.Entry(b, 108);
        Assert.Null(mm.Check(A, 108.1).Room);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("lagging")]
    [InlineData("timeout")]
    public void NonLiveFirstEntry_CannotBeRescuedBySecondArrival(string reason)
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        if (reason == "stale") mm.StaleAfter = 5;
        if (reason == "lagging") mm.MatchFresh = 5;
        var a = Entry(A, 2, cpu: true);
        if (reason == "timeout") a.MatchingTimeout = 5;
        mm.Entry(a, 100);
        mm.Check(A, 100.1);
        mm.Entry(Entry(B, 17, cpu: true), 108);
        SoloWaiters(mm, 108.1);
        Assert.Null(mm.Check(B, 108.2).Room);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
    }

    [Fact]
    public void ExactPriorLeaderSource_IsRequiredForReunion()
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        mm.Entry(Entry(A, mate: B), 0, "203.0.113.1");
        mm.Entry(Entry(C), 1);
        mm.Entry(Entry(D), 1);
        Assert.NotNull(mm.Check(A, 2, "203.0.113.1").Room);
        mm.Entry(Entry(A, 2, cpu: true), 100, "203.0.113.9");
        mm.Entry(Entry(B, 17, cpu: true), 108);
        SoloWaiters(mm, 108.1);
        Assert.Null(mm.Check(A, 108.2).Room);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
    }

    [Fact]
    public void ReunitedTicket_ExportsBothHumans_AndCommitsWithPerPollerApplies()
    {
        var mm = HumanOnly();
        PlayTeamRoom(mm);
        mm.FedEnabled = true;
        mm.FedSelfId = "local";
        mm.FedRoomBlock = 1;
        mm.CrossAfterSeconds = 0;
        mm.Entry(Entry(A, 2, cpu: true), 100);
        Assert.Empty(mm.ExportTickets(106));
        mm.Entry(Entry(B, 17, cpu: true), 108);
        var ticket = Assert.Single(mm.ExportTickets(108.1));
        var entry = ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(new MemoryStream(ticket.Entry));
        Assert.Equal(A, entry.Myclient.NodeId);
        Assert.Equal(B, Assert.Single(entry.Groups).Client.NodeId);
        Assert.True(Matchmaker.Unit.IsHuman(entry.Myclient));
        Assert.True(Matchmaker.Unit.IsHuman(entry.Groups[0].Client));
        Assert.Equal(B, entry.Groups[0].Player.BanapassportAmId);
        Assert.Equal(ReserveAnswer.Ack, mm.ReserveTicket(ticket.TicketId, "offer-reunion", "remote", 109));
        var roster = new[]
        {
            new Matchmaker.RoomClient(0, entry.Myclient), new Matchmaker.RoomClient(0, entry.Groups[0].Client),
            new Matchmaker.RoomClient(1, Cl(E)), new Matchmaker.RoomClient(1, Cl(F)),
        };
        Assert.True(mm.CommitTicket(ticket.TicketId, "offer-reunion", "remote", 0x80100001, roster, 109));
        var a = mm.Check(A, 109.1);
        var b = mm.Check(B, 109.1);
        Assert.Equal(a.Room?.RoomId, b.Room?.RoomId);
        Assert.NotNull(a.Room);
        Assert.Equal(2u, a.ApplyId);
        Assert.Equal(17u, b.ApplyId);
    }

    [Fact]
    public void RemoteHostedPriorTeam_WithBothMembersLocallyKnown_CanReunite()
    {
        var mm = HumanOnly();
        mm.FedEnabled = true;
        mm.FedSelfId = "local";
        mm.FedRoomBlock = 1;
        mm.CrossAfterSeconds = 0;
        mm.Entry(Entry(A, mate: B), 0);
        var ticket = Assert.Single(mm.ExportTickets(1));
        Assert.Equal(ReserveAnswer.Ack, mm.ReserveTicket(ticket.TicketId, "old-offer", "remote", 1));
        var roster = new[]
        {
            new Matchmaker.RoomClient(0, Cl(A)), new Matchmaker.RoomClient(0, Cl(B)),
            new Matchmaker.RoomClient(1, Cl(C)), new Matchmaker.RoomClient(1, Cl(D)),
        };
        Assert.True(mm.CommitTicket(ticket.TicketId, "old-offer", "remote", 0x80100001, roster, 2));
        Assert.NotNull(mm.Check(A, 3).Room);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        Assert.Equal(ErrorCode.Success, mm.Check(A, 106).Code);
        mm.Entry(Entry(B, 17, cpu: true), 109);
        AssertReunited(mm, 109.1);
    }

    [Fact]
    public void DiagnosticsSinkFailure_DoesNotChangeReunion()
    {
        var mm = HumanOnly();
        PlayTeamRoom(mm);
        mm.Log = line => { if (line.StartsWith("PAIR-DIAG ")) throw new InvalidOperationException("sink"); };
        mm.Entry(Entry(A, 2, cpu: true), 100);
        mm.Entry(Entry(B, 17, cpu: true), 109);
        AssertReunited(mm, 109.1);
    }

    [Fact]
    public async Task ReunitedPair_MatchesAcrossUnchangedSignedFederation_WithStockPeer()
    {
        var w = new FedWorld();
        var home = w.Add("reunion-home", 101, crossAfter: 0, mmTweak: mm =>
        {
            mm.PairReunionEnabled = true;
            mm.PairReunionWindowSeconds = 15;
            mm.NoCpuPartner = true;
            mm.PlaceCpuPartnerTeams = false;
            mm.CpuPartnerCancelSeconds = 5;
            mm.PairNeverCpu = true;
            mm.PairPracticeSearch = true;
        });
        var peer = w.Add("stock-peer", 202, crossAfter: 0);
        w.Start();
        var old = w.Enter(home, Mix, team: true);
        w.Enter(home, Mix);
        w.Enter(home, Mix);
        Assert.NotNull(w.Room(home, old.Node));
        var member = old.E.Groups.Single();
        Request.EntryMatching Broken(Client c, Player p, uint apply)
        {
            var e = ProtoBuf.Serializer.DeepClone(old.E);
            e.Myclient = ProtoBuf.Serializer.DeepClone(c);
            e.Myplayer = ProtoBuf.Serializer.DeepClone(p);
            e.ApplyId = apply;
            e.Groups.Clear();
            e.Groups.Add(new Request.EntryMatching.Group { Client = Cl(c.NodeId + 50000, false), Player = new Player() });
            return e;
        }
        w.Offset += 100;
        home.Mm.Entry(Broken(old.E.Myclient, old.E.Myplayer, 2), w.Now());
        w.Offset += 9;
        Assert.Equal(ErrorCode.Success, home.Mm.Check(old.Node, w.Now()).Code);
        home.Mm.Entry(Broken(member.Client, member.Player, 17), w.Now());
        var exported = Assert.Single(home.Mm.ExportTickets(w.Now()));
        var wire = ProtoBuf.Serializer.Deserialize<Request.EntryMatching>(new MemoryStream(exported.Entry));
        Assert.True(Matchmaker.Unit.IsHuman(wire.Myclient));
        Assert.True(Matchmaker.Unit.IsHuman(Assert.Single(wire.Groups).Client));
        var remoteA = w.Enter(peer, Mix);
        var remoteB = w.Enter(peer, Mix);
        await w.Pump(8);
        var a = home.Mm.Check(old.Node, w.Now());
        var b = home.Mm.Check(member.Client.NodeId, w.Now());
        Assert.NotNull(a.Room);
        Assert.True(Matchmaker.IsFedRoomId(a.Room.RoomId));
        Assert.Equal(a.Room.RoomId, b.Room?.RoomId);
        Assert.Equal(a.Room.RoomId, w.Room(peer, remoteA.Node)?.RoomId);
        Assert.Equal(a.Room.RoomId, w.Room(peer, remoteB.Node)?.RoomId);
        Assert.Equal(2u, a.ApplyId);
        Assert.Equal(17u, b.ApplyId);
        Assert.All(a.Room.Clients, rc => Assert.True(Matchmaker.Unit.IsHuman(rc.Client)));
        Assert.Equal(a.Room.Clients.Single(rc => rc.Client.NodeId == old.Node).GroupId,
            a.Room.Clients.Single(rc => rc.Client.NodeId == member.Client.NodeId).GroupId);
    }

    [Fact]
    public void TeammateReachesAnotherHome_NeitherCpuEntryIsExportedOrReunited()
    {
        var log = new List<string>();
        var home = HumanOnly(log);
        var other = HumanOnly(log);
        PlayTeamRoom(home);
        home.FedEnabled = other.FedEnabled = true;
        home.FedSelfId = "home";
        other.FedSelfId = "other";
        home.CrossAfterSeconds = other.CrossAfterSeconds = 0;
        home.Entry(Entry(A, 2, cpu: true), 100);
        other.Entry(Entry(B, 17, cpu: true), 109);
        Assert.Empty(home.ExportTickets(109.1));
        Assert.Empty(other.ExportTickets(109.1));
        Assert.Null(home.Check(A, 109.2).Room);
        Assert.Equal(ErrorCode.MatchCanceled, other.Check(B, 114.1).Code);
        Assert.Equal(ErrorCode.MatchCanceled, home.Check(A, 115).Code);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
    }

    [Theory]
    [InlineData(7.6)]
    [InlineData(9)]
    public void FlagOff_PreservesFiveSecondCpuCancellationDespiteLegacyHold(double gap)
    {
        var mm = New(new());
        mm.PlaceCpuPartnerTeams = false;
        mm.PairNeverCpu = true;
        Assert.False(mm.PairReunionEnabled);
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(A, 105.1).Code);
        mm.Entry(Entry(B, 17, cpu: true), 100 + gap);
        SoloWaiters(mm, 100 + gap + .1);
        Assert.Null(mm.Check(B, 100 + gap + .2).Room);
    }

    [Fact]
    public void EnabledWindowCanBeShortenedWithoutChangingLegacyHold()
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        mm.PairReunionWindowSeconds = 8;
        PlayTeamRoom(mm);
        mm.Entry(Entry(A, 2, cpu: true), 100);
        Assert.Equal(ErrorCode.Success, mm.Check(A, 107.9).Code);
        mm.Entry(Entry(B, 17, cpu: true), 108);
        Assert.Equal(ErrorCode.MatchCanceled, mm.Check(A, 108.1).Code);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"reunited\""));
        Assert.Equal(6, mm.PairReentryHoldSeconds);
    }

    [Fact]
    public void ReunionDiagnostics_DistinguishAttemptCommitTwoFetchesAndResultClaims()
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        log.Clear();
        mm.Entry(Entry(A, 2, cpu: true), 100);
        mm.Entry(Entry(B, 17, cpu: true), 109);
        SoloWaiters(mm, 109.1);
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"both-room-fetch-requests\""));
        var room = mm.Check(A, 109.2).Room!;
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"both-room-fetch-requests\""));
        mm.Check(B, 109.3);
        mm.Check(B, 109.4);
        Assert.Single(log, l => l.Contains("\"decision\":\"both-room-fetch-requests\""));
        Assert.Equal(2, log.Count(l => l.Contains("\"decision\":\"room-return-prepared\"")));
        Assert.Contains(log, l => l.Contains("\"event\":\"room-assigned\""));
        Assert.Contains(log, l => l.Contains("\"decision\":\"holding\""));
        Assert.Contains(log, l => l.Contains("\"decision\":\"reunited\""));
        Assert.DoesNotContain(log, l => l.Contains("\"event\":\"result\""));
        foreach (var (pilot, mate) in new[] { (A, B), (B, A) })
            mm.NotePairResult(new nue.protocol.exvs.Request.SaveVsmOnResult
            {
                PilotId = pilot,
                Result = new nue.protocol.exvs.Request.SaveVsmOnResult.PlayResultGroup
                {
                    RoomId = room.RoomId, WinFlag = true,
                    Partner = new nue.protocol.exvs.AdversaryManGroup { PilotId = mate, CpuFlag = 0 },
                },
            }, 200);
        Assert.Equal(2, log.Count(l => l.Contains("\"event\":\"result\"") && l.Contains("\"decision\":\"observed-not-persistence-ack\"")));
        Assert.All(log.Where(l => l.StartsWith("PAIR-DIAG ")), l =>
        {
            Assert.DoesNotContain("203.0.113", l);
            Assert.DoesNotContain("P1001", l);
        });
    }

    [Fact]
    public void ReunionNoShow_IsNotReportedAsTwoFetchesOrAResult()
    {
        var log = new List<string>();
        var mm = HumanOnly(log);
        PlayTeamRoom(mm);
        mm.NoShowSeatSeconds = 5;
        log.Clear();
        mm.Entry(Entry(A, 2, cpu: true), 100);
        mm.Entry(Entry(B, 17, cpu: true), 109);
        SoloWaiters(mm, 109.1);
        Assert.NotNull(mm.Check(E, 109.2).Room);
        mm.Check(E, 115);
        Assert.Contains(log, l => l.Contains("\"event\":\"reunion-room-end\"") && l.Contains("\"decision\":\"no-show\""));
        Assert.DoesNotContain(log, l => l.Contains("\"decision\":\"both-room-fetch-requests\"") || l.Contains("\"event\":\"result\""));
    }
}
