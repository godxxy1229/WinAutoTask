using System.Text;
using WinAutoTask.Core;
using Xunit;

namespace WinAutoTask.Tests;

// Targeted display control. These tests use synthetic EDID data and the demo engine. No screen is enumerated or controlled.
public sealed class DisplayTargetTests
{
    const string A = "0123456789ABCDEF", B = "FEDCBA9876543210";

    static byte[] Edid(uint serial, string? serialText = null, ushort product = 0x4085, string model = "LOBBY 24")
    {
        var e = new byte[128];
        byte[] header = [0, 255, 255, 255, 255, 255, 255, 0];
        header.CopyTo(e, 0);
        e[8] = 0x10; e[9] = 0xAC; e[10] = (byte)product; e[11] = (byte)(product >> 8);
        e[12] = (byte)serial; e[13] = (byte)(serial >> 8); e[14] = (byte)(serial >> 16); e[15] = (byte)(serial >> 24);
        for (int at = 54; at <= 108; at += 18) e[at + 3] = 0x10;
        void Text(int at, byte tag, string value)
        {
            e[at + 3] = tag;
            Encoding.ASCII.GetBytes((value + "\n").PadRight(13)[..13]).CopyTo(e, at + 5);
        }
        Text(72, 0xFC, model);
        if (serialText != null) Text(54, 0xFF, serialText);
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += e[i];
        e[127] = (byte)((256 - sum % 256) % 256);
        return e;
    }

    [Fact]
    public void IdentityFollowsTheSerialNumberAndRefusesUnidentifiableScreens()
    {
        var first = DisplayTargets.Identity(Edid(1001));
        Assert.True(DisplayTargets.Valid(first));
        Assert.Equal(first, DisplayTargets.Identity(Edid(1001)));
        // Identical models differ only by serial number.
        Assert.NotEqual(first, DisplayTargets.Identity(Edid(1002)));
        Assert.NotEqual(first, DisplayTargets.Identity(Edid(1001, product: 0x4086)));
        Assert.True(DisplayTargets.Valid(DisplayTargets.Identity(Edid(0, "CN0ABC123"))));
        Assert.NotEqual(DisplayTargets.Identity(Edid(0, "CN0ABC123")), DisplayTargets.Identity(Edid(0, "CN0ABC124")));
        Assert.Null(DisplayTargets.Identity(Edid(0)));
        var broken = Edid(1001);
        broken[20] ^= 1;
        Assert.Null(DisplayTargets.Identity(broken));
        Assert.Null(DisplayTargets.Identity(Edid(1001)[..100]));
        Assert.Equal("LOBBY 24", DisplayTargets.Descriptor(Edid(1001), 0xFC));
    }

    [Theory]
    [InlineData(0u, null)]
    [InlineData(1u, null)]
    [InlineData(0x01010101u, null)]
    [InlineData(0xFFFFFFFFu, null)]
    [InlineData(0u, "0000000000000")]
    [InlineData(0x01010101u, "0000000000001")]
    [InlineData(0x01010101u, "----")]
    [InlineData(0xFFFFFFFFu, "Serial Number")]
    [InlineData(0u, "123456789")]
    [InlineData(0u, "lobby 24")]
    public void FactoryDefaultSerialNumbersDoNotIdentifyAScreen(uint serial, string? text) =>
        Assert.Null(DisplayTargets.Identity(Edid(serial, text)));

    [Fact]
    public void OneUsableSerialNumberKeepsTheReleasedId()
    {
        // The same key as beta.9 to beta.13, so existing schedules and approvals stay valid.
        static string Released(uint serial, string text) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"10AC/8540/{serial:X8}/{text}")), 0, 8);
        Assert.Equal(Released(1001, ""), DisplayTargets.Identity(Edid(1001)));
        Assert.Equal(Released(1001, "0000000000000"), DisplayTargets.Identity(Edid(1001, "0000000000000")));
        Assert.Equal(Released(0x01010101, "CN0ABC123"), DisplayTargets.Identity(Edid(0x01010101, "CN0ABC123")));
        Assert.Equal(Released(0xFFFFFFFF, "CN0ABC123"), DisplayTargets.Identity(Edid(0xFFFFFFFF, "CN0ABC123")));
    }

    [Fact]
    public void ReplacingOrUndockingAScreenNeverMovesTheApproval()
    {
        DisplayTargets.Candidate Seen(uint serial, string? text = null) => new(DisplayTargets.Identity(Edid(serial, text)), true);
        var target = DisplayTargets.Identity(Edid(1001));
        // Undocked, replaced by the same model, or replaced by a unit with a factory default.
        Assert.Equal(-1, DisplayTargets.Match([Seen(1002)], target));
        Assert.Equal(-1, DisplayTargets.Match([Seen(0x01010101)], target));
        // Reconnected next to a unit that cannot be identified.
        Assert.Equal(1, DisplayTargets.Match([Seen(0x01010101), Seen(1001)], target));
        // An ID saved for a factory default by an earlier version matches nothing now.
        var saved = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("10AC/8540/01010101/")), 0, 8);
        Assert.Equal(-1, DisplayTargets.Match([Seen(0x01010101)], saved));
    }

    [Fact]
    public void MatchRefusesMissingDuplicatedMirroredAndUnboundedLayouts()
    {
        DisplayTargets.Candidate One(string? id, bool single = true) => new(id, single);
        Assert.Equal(1, DisplayTargets.Match([One(B), One(A)], A));
        // Reordered outputs still find the same screen.
        Assert.Equal(0, DisplayTargets.Match([One(A), One(B)], A));
        Assert.Equal(-1, DisplayTargets.Match([One(B), One(null)], A));
        Assert.Equal(-1, DisplayTargets.Match([One(A), One(A)], A));
        Assert.Equal(-1, DisplayTargets.Match([One(A, single: false), One(B)], A));
        Assert.Equal(-1, DisplayTargets.Match([], A));
        Assert.Equal(-1, DisplayTargets.Match([One(A)], null));
        Assert.Equal(-1, DisplayTargets.Match([One(A)], A.ToLowerInvariant()));
        Assert.Equal(-1, DisplayTargets.Match(Enumerable.Range(0, DisplayTargets.MaxScreens).Select(_ => One(B)).Append(One(A)).ToArray(), A));
    }

    [Fact]
    public void ApprovalsAreLocalBoundedAndSeparateFromTheTopology()
    {
        string[] verified = ["TOPOLOGY"];
        Assert.False(DisplayTargets.Approved(verified, A));
        var once = DisplayTargets.Approve(verified, A)!;
        Assert.Same(once, DisplayTargets.Approve(once, A));
        Assert.True(DisplayTargets.Approved(once, A));
        Assert.Contains("TOPOLOGY", once);
        Assert.Equal(A, DisplayTargets.FromApproval(DisplayTargets.Approval(A)));
        Assert.Null(DisplayTargets.FromApproval("screen:0123"));
        Assert.Null(DisplayTargets.FromApproval("TOPOLOGY"));
        Assert.Null(DisplayTargets.Approve(verified, "not-an-id"));
        var full = verified;
        for (int i = 0; i < DisplayTargets.MaxApproved; i++) full = DisplayTargets.Approve(full, i.ToString("X16"))!;
        Assert.Null(DisplayTargets.Approve(full, A));
    }

    [Fact]
    public void DefaultScheduleKeepsTheFormatAndOnlyDisplayActionsTakeATarget()
    {
        var rule = new Schedule { Name = "Off", Action = ActionKind.MonitorOff, Enabled = true };
        var json = Json.Write(rule);
        Assert.DoesNotContain("\"Display\"", json);
        Assert.Null(Json.Read<Schedule>(json).Display);
        var targeted = rule with { Display = A };
        Assert.Equal(targeted, Json.Read<Schedule>(Json.Write(targeted)));
        Assert.Null(Validation.Rule(targeted));
        Assert.Null(Validation.Rule(targeted with { Action = ActionKind.MonitorOn }));
        Assert.NotNull(Validation.Rule(targeted with { Action = ActionKind.Notice, Value = "x" }));
        Assert.NotNull(Validation.Rule(rule with { Display = "lobby" }));
        Assert.NotNull(Validation.Rule(rule with { Display = "" }));
        // Every new reason has a stable storage code.
        foreach (var reason in new[] { AgentMessages.ScreenApproval, AgentMessages.ScreenMissing, AgentMessages.ScreenNoReply })
            Assert.Equal(reason, Reasons.Decode(Reasons.Encode(reason)));
    }
}

public sealed partial class EngineTests
{
    const string Lobby = "0123456789ABCDEF";
    Response Approve(string id) => engine.Handle(new(Operation.VerifyDisplay) { Version = db.Current.Version, DisplayId = DisplayTargets.Approval(id) }, op);

    [Fact]
    public void TargetedDisplayScheduleIsHeldUntilTheScreenIsApprovedOnThisPc()
    {
        var first = r with { Action = ActionKind.MonitorOn, Display = Lobby };
        var later = first with { Id = Guid.NewGuid(), Time = new(9, 5) };
        Assert.Null(Send(Operation.Save, [first, later]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Step(1000);
        var held = Assert.Single(Read().History);
        Assert.Equal(Outcome.Skipped, held.Status);
        Assert.Equal(AgentMessages.ScreenApproval, Reasons.Decode(held.Reason));

        Assert.Null(Approve(Lobby).Error);
        Assert.True(DisplayTargets.Approved(db.Current.VerifiedDisplays, Lobby));
        for (int i = 0; i < 300; i++) Step(1000);
        var log = Read().History;
        Assert.Equal(2, log.Length);
        Assert.Single(log, e => e.Status == Outcome.Success && e.Id == later.Id);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ScreenApprovalsCanBeRevokedWithoutAuthorizingTheWholeDesktop()
    {
        Assert.Null(Approve(Lobby).Error);
        var revoke = new Request(Operation.RevokeDisplay) { DisplayId = DisplayTargets.ClearScreens, Version = db.Current.Version };
        Assert.NotNull(engine.Handle(revoke, new(false)).Error);
        Assert.True(DisplayTargets.Approved(db.Current.VerifiedDisplays, Lobby));
        Assert.Null(engine.Handle(revoke, op).Error);
        Assert.Empty(db.Current.VerifiedDisplays);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ScreenApprovalIsBoundedAndClearedWithTheDisplayApproval()
    {
        Assert.Null(Approve(Lobby).Error);
        Assert.Null(Approve(Lobby).Error);
        Assert.Single(db.Current.VerifiedDisplays);
        // A malformed screen ID is treated as a topology request, which the demo service refuses.
        Assert.NotNull(engine.Handle(new(Operation.VerifyDisplay) { Version = db.Current.Version, DisplayId = "screen:lobby" }, op).Error);
        for (int i = 1; i < DisplayTargets.MaxApproved; i++) Assert.Null(Approve(i.ToString("X16")).Error);
        Assert.NotNull(Approve("FEDCBA9876543210").Error);
        Assert.Null(engine.Handle(new(Operation.RevokeDisplay) { Version = db.Current.Version }, op).Error);
        Assert.Empty(db.Current.VerifiedDisplays);
    }
}
