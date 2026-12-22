using System.Drawing;
using System.Runtime.InteropServices;
using WinAutoTask.Core;
using WinAutoTask.Windows;
using Xunit;
using Area = WinAutoTask.Windows.ClickTarget.Area;

namespace WinAutoTask.Tests;

// Synthetic layouts. The helper compares whatever rectangles Windows reports. Nothing here moves the cursor or sends input.
public sealed class ClickTargetTests
{
    static Area Same(int x, int y, int width, int height) => new(new(x, y, width, height), new(x, y, width, height));
    // The primary screen has the sign-in scaling. The other one has the same, twice or half of it.
    static readonly Area[] Uniform = [Same(0, 0, 1920, 1080), Same(-1920, 200, 1920, 1080)];
    static readonly Area[] Larger = [Same(0, 0, 1920, 1080), new(new(1920, 0, 3840, 2160), new(1920, 0, 1920, 1080))];
    static readonly Area[] Smaller = [Same(0, 0, 3840, 2160), new(new(-1920, 0, 1920, 1080), new(-1920, 0, 3840, 2160))];

    static void Expect(Area[] screens, int x, int y, string? unconfirmed, string? confirmed)
    {
        Assert.Equal(unconfirmed, ClickTarget.Refusal(new(x, y), false, screens));
        Assert.Equal(confirmed, ClickTarget.Refusal(new(x, y), true, screens));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1919, 1079)]
    [InlineData(-1920, 200)]
    [InlineData(-1, 1279)]
    public void EqualScalingNeedsNoConfirmation(int x, int y) => Expect(Uniform, x, y, null, null);

    [Theory]
    [InlineData(1920, 0)]
    [InlineData(-1921, 200)]
    [InlineData(-1, 199)]
    [InlineData(int.MaxValue, int.MinValue)]
    public void AGapOrAnEdgeIsRefusedEvenWhenConfirmed(int x, int y) =>
        Expect(Uniform, x, y, AgentMessages.Invalid, AgentMessages.Invalid);

    [Fact]
    public void AnotherPixelThanBeforeIsHeldUntilConfirmed()
    {
        // The primary screen is not affected by a differently scaled neighbour.
        Expect(Larger, 1919, 500, null, null);
        // Clicked before, at another pixel.
        Expect(Larger, 2500, 500, AgentMessages.ClickScale, null);
        // Never reached before because the scaled screen ended earlier.
        Expect(Larger, 5000, 2000, AgentMessages.ClickScale, null);
        Expect(Larger, 5760, 0, AgentMessages.Invalid, AgentMessages.Invalid);
        Expect(Smaller, -1500, 900, AgentMessages.ClickScale, null);
        // Clicked before in the scaled area, but no physical pixel has this position. A confirmation does not help.
        Expect(Smaller, -1500, 1800, AgentMessages.ClickScale, AgentMessages.Invalid);
        // The scaled area of the left screen also covers part of the primary screen, so the earlier target is unknown.
        Expect(Smaller, 1000, 500, AgentMessages.ClickScale, null);
        Expect(Smaller, 3000, 500, null, null);
    }

    [Fact]
    public void TheEarlierPixelIsShownOnlyWhenThereIsOne()
    {
        Assert.Equal(new Point(3080, 1000), ClickTarget.Earlier(new(2500, 500), Larger));
        Assert.Equal(new Point(-1710, 450), ClickTarget.Earlier(new(-1500, 900), Smaller));
        Assert.Null(ClickTarget.Earlier(new(5000, 2000), Larger));
        Assert.Null(ClickTarget.Earlier(new(1000, 500), Smaller));
    }

    [Theory]
    [InlineData("120.300")]
    [InlineData("-1024.68")]
    [InlineData("120")]
    [InlineData("1.2.3")]
    [InlineData("-25.x")]
    [InlineData("99999999999.1")]
    [InlineData("")]
    public void TheHelperReadsExactlyWhatValidationAccepts(string value) =>
        Assert.Equal(Validation.Rule(new() { Name = "Click", Action = ActionKind.Click, Value = value }) == null, ClickTarget.Parse(value) != null);

    [DllImport("user32.dll")] static extern nint GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] static extern bool AreDpiAwarenessContextsEqual(nint a, nint b);

    [Fact]
    public void OnlyTheClickThreadUsesPixelsAndOnlyWhileItWorks()
    {
        nint before = GetThreadDpiAwarenessContext();
        Assert.True(ClickTarget.InPixels(() => AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), -3)));
        Assert.True(AreDpiAwarenessContextsEqual(before, GetThreadDpiAwarenessContext()));
        Assert.False(ClickTarget.InPixels(() => false));
        Assert.Throws<IOException>(() => ClickTarget.InPixels(() => throw new IOException()));
        Assert.True(AreDpiAwarenessContextsEqual(before, GetThreadDpiAwarenessContext()));
        // Reads the real layout. A session without a desktop may have none.
        if (ClickTarget.Survey() is { } screens) Assert.All(screens, s => Assert.True(s.Physical.Width > 0 && s.Scaled.Width > 0));
        Assert.True(AreDpiAwarenessContextsEqual(before, GetThreadDpiAwarenessContext()));
    }
}

public sealed partial class EngineTests
{
    [Fact]
    public void AConfirmedClickKeepsItsMarkAndAHeldClickSaysWhy()
    {
        Open(false);
        var click = r with { Action = ActionKind.Click, Value = "2500.500" };
        var confirmed = click with { Id = Guid.NewGuid(), PhysicalClick = true };
        Assert.NotNull(Send(Operation.Save, [r with { PhysicalClick = true }]).Error);
        Assert.Null(Send(Operation.Save, [click]).Error);
        Assert.Null(Send(Operation.Save, [click with { PhysicalClick = true }]).Error);
        Assert.Equal((2, true), (db.Current.Rules[0].Revision, db.Current.Rules[0].PhysicalClick));
        Assert.Null(Send(Operation.Save, [confirmed]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Pulse(); Step(1000);
        var job = Assert.Single(Pulse().Jobs!);
        Assert.True(job.Rule.PhysicalClick);
        Assert.Null(engine.Handle(new(Operation.Report) { Token = job.Token, Result = Result.Skip(AgentMessages.ClickScale) }, console).Error);
        var entry = Assert.Single(Read().History);
        Assert.Equal((Outcome.Skipped, AgentMessages.ClickScale, false), (entry.Status, entry.Reason, entry.Sent));
        Assert.Equal(0, calls);
    }
}
