using WinAutoTask.Core;
using WinAutoTask.Windows;
using Xunit;

namespace WinAutoTask.Tests;

public sealed partial class EngineTests
{
    [Fact]
    public async Task LockedPulseOmitsAllHotkeysUntilFirstUnlockedReply()
    {
        string[] modifiers = ["Ctrl", "Alt", "Shift", "Ctrl.Alt", "Ctrl.Shift", "Alt.Shift"];
        var rules = Enumerable.Range(0, 256).Select(i => HotkeyRule with
        {
            Id = Guid.NewGuid(), Name = $"모니터 전원 단축키 {i}",
            Hotkey = modifiers[i / 50] + "." + (i % 50 < 26
                ? ((char)('A' + i % 50)).ToString() : $"F{i % 50 - 25}")
        }).ToArray();
        Open(false);
        engine.ReadPowerConsole = _ => throw new InvalidOperationException("Unexpected console query");
        Assert.Null(Send(Operation.Save, rules).Error);
        Assert.Null(Send(Operation.Resume).Error);
        Assert.Equal(db.Current.Rules, Pulse().Hotkeys);
        var first = db.Current.Rules[0];
        for (int i = 0; i < 4; i++)
        {
            Step(1500);
            var reply = engine.Handle(new(Operation.Pulse)
            {
                Session = new(1, true, null, "", ""), Version = db.Current.Generation,
                Pressed = [new(first.Id, first.Revision)]
            }, console);
            Assert.Null(reply.Error);
            Assert.False(reply.FastPulse);
            Assert.Empty(reply.Jobs!);
            Assert.Empty(reply.Hotkeys!);
            using var wire = new MemoryStream();
            await Transport.WriteAsync(wire, reply, CancellationToken.None);
            wire.Position = 0;
            var decoded = await Transport.ReadAsync<Response>(wire, CancellationToken.None);
            Assert.Empty(decoded.Hotkeys!);
            Assert.Equal(1000, engine.DelayMilliseconds);
        }
        Assert.Empty(Read().History);
        Assert.Equal(db.Current.Rules, Pulse().Hotkeys);
        Assert.Equal(0, calls);
    }
}
