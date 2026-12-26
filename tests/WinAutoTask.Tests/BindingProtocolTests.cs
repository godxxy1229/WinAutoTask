using WinAutoTask.Core;
using WinAutoTask.Service;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    Response SynchronizeKeys(Guid? version, bool locked = false, long? generation = null) =>
        engine.Handle(new(Operation.Pulse)
        {
            Session = new(1, locked, 0, "epoch", ""), Version = generation ?? db.Current.Generation, Token = version
        }, console);

    [Fact]
    public async Task OnlyAnAcknowledgedUnchangedBindingSetCanBeOmitted()
    {
        Open(false);
        Assert.Null(Send(Operation.Save, [HotkeyRule]).Error);
        Assert.Null(Send(Operation.Resume).Error);
        var cache = new HotkeyCache();
        var first = SynchronizeKeys(cache.Version);
        var original = cache.Resolve(first, false);
        Assert.Single(original);
        var version = cache.Version;
        Assert.NotEqual(Guid.Empty, version);
        var repeat = SynchronizeKeys(version);
        Assert.Null(repeat.Hotkeys);
        Assert.Equal(version, repeat.HotkeyVersion);
        Assert.Same(original, cache.Resolve(repeat, false));
        Assert.Single(SynchronizeKeys(version, generation: -1).Hotkeys!);

        var old = Pulse();
        Assert.Single(old.Hotkeys!);
        Assert.DoesNotContain(nameof(Response.HotkeyVersion), Json.Write(old));
        Assert.Single(cache.Resolve(old, false)); // A previous service never supplies a binding ID.
        Assert.Equal(Guid.Empty, cache.Version);
        Assert.Single(cache.Resolve(SynchronizeKeys(cache.Version), false));

        Assert.Empty(cache.Resolve(SynchronizeKeys(version, true), true));
        Assert.Equal(Guid.Empty, cache.Version);
        Assert.Single(cache.Resolve(SynchronizeKeys(cache.Version), false));
        Assert.Null(Send(Operation.Save, [HotkeyRule with { Hotkey = "Ctrl.Alt.F7" }]).Error);
        var changed = SynchronizeKeys(version);
        Assert.Equal("Ctrl.Alt.F7", Assert.Single(cache.Resolve(changed, false)).Hotkey);
        Assert.NotEqual(version, cache.Version);

        await engine.DisposeAsync();
        Open(false);
        var restored = SynchronizeKeys(cache.Version);
        Assert.NotEqual(cache.Version, restored.HotkeyVersion);
        Assert.Single(cache.Resolve(restored, false));
        Assert.Null(Send(Operation.Pause).Error);
        Assert.Empty(cache.Resolve(SynchronizeKeys(cache.Version), false));
        Assert.Equal(Guid.Empty, cache.Version);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Single(cache.Resolve(SynchronizeKeys(cache.Version), false));
        Assert.Null(Send(Operation.Save, []).Error);
        Assert.Empty(cache.Resolve(SynchronizeKeys(cache.Version), false));
        Assert.Equal(Guid.Empty, cache.Version);
    }

    [Fact]
    public async Task UnchangedWireReplyStaysSmallAndStillRetriesFailedLocalRegistration()
    {
        string[] modifiers = ["Ctrl", "Alt", "Shift", "Ctrl.Alt", "Ctrl.Shift", "Alt.Shift"];
        var keys = Enumerable.Range(0, 256).Select(i => HotkeyRule with
        {
            Id = Guid.NewGuid(), Name = $"모니터 전원 단축키 {i}",
            Hotkey = modifiers[i / 50] + "." + (i % 50 < 26 ? ((char)('A' + i % 50)).ToString() : $"F{i % 50 - 25}")
        }).ToArray();
        Open(false);
        Assert.Null(Send(Operation.Save, keys).Error);
        Assert.Null(Send(Operation.Resume).Error);
        int attempts = 0;
        var local = new HotkeyBindings((_, _, _) => ++attempts != 1, _ => { });
        var cache = new HotkeyCache();
        local.Update(cache.Resolve(SynchronizeKeys(cache.Version), false), 0);
        Assert.True(local.Incomplete);
        Assert.Equal(256, attempts);
        using var wire = new MemoryStream();
        await Transport.WriteAsync(wire, SynchronizeKeys(cache.Version), CancellationToken.None);
        Assert.InRange(wire.Length, 1, 512);
        wire.Position = 0;
        var delta = await Transport.ReadAsync<Response>(wire, CancellationToken.None);
        Assert.Null(delta.Hotkeys);
        local.Update(cache.Resolve(delta, false), HotkeyBindings.FirstRetryMs);
        Assert.False(local.Incomplete);
        Assert.Equal(257, attempts);
        Assert.Empty(cache.Resolve(delta with { HotkeyVersion = Guid.NewGuid() }, false));
        Assert.Equal(Guid.Empty, cache.Version);
    }
}
