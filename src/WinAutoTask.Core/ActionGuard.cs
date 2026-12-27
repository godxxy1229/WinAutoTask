using static WinAutoTask.Core.AgentMessages;

namespace WinAutoTask.Core;

// One worker per dispatch. The tray may have to report while a call is still blocked.
public sealed class ActionGuard(CancellationToken token, DateTimeOffset deadline, Func<bool> available,
    Func<bool>? sameInput = null, Func<bool>? currentKey = null, Func<DateTimeOffset>? clock = null)
{
    readonly Lock gate = new();
    bool inCall;
    string? partial;

    public CancellationToken Token => token;
    public DateTimeOffset Deadline => deadline;

    public Result? Check(Func<bool>? target = null, string refusal = Invalid)
    {
        token.ThrowIfCancellationRequested();
        if (!available()) return Result.Skip(Pause);
        // Moving the cursor or pressing a key can change LASTINPUTINFO itself.
        if (partial != InputPartial && sameInput != null && !sameInput()) return Result.Skip(Invalid);
        if (target != null && !target()) return Result.Skip(refusal);
        if (currentKey != null && !currentKey()) return Result.Skip(Invalid);
        if ((clock?.Invoke() ?? DateTimeOffset.UtcNow) >= deadline) return Result.Skip(AgentMessages.Timeout);
        token.ThrowIfCancellationRequested();
        return null;
    }

    // Do not hold the lock over a desktop query, device call or user prompt.
    public Result? Begin(Func<bool>? target = null, string refusal = Invalid)
    {
        if (Check(target, refusal) is { } stopped) return Interrupted(stopped);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            inCall = true;
        }
        return null;
    }

    // A rejected call does not erase an earlier effect.
    public void Record(bool accepted, string reason)
    {
        lock (gate)
        {
            if (accepted) partial = reason;
            inCall = false;
        }
    }

    public Result Interrupted(Result unsent)
    {
        lock (gate)
        {
            if (partial == RestartIncomplete && unsent.Reason == Cancel) return Result.Unknown(RestartCanceled);
            if (partial != null) return Result.Unknown(partial);
            return inCall ? Result.Unknown(DeliveryUnknown) : unsent;
        }
    }
}
