using static WinAutoTask.Core.AgentMessages;

namespace WinAutoTask.Core;

// Keep the ordering of desktop calls testable without sending input or closing apps.
public static class ActionSteps
{
    public static async Task<Result> Keys(ActionGuard guard, string value, Func<bool> sameWindow,
        Func<int, bool, bool> send, Func<int, CancellationToken, Task> delay)
    {
        if (InputKeys.Sequence(value) is not { } seq) return Result.Fail(Invalid);
        for (int n = 0; n < seq.Count; n++)
        {
            if (n != 0) await delay(seq.DelayMs, guard.Token);
            int held = 0;
            bool released = true;
            try
            {
                foreach (int key in seq.Keys)
                {
                    if (guard.Begin(sameWindow) is { } stopped) return stopped;
                    bool down = send(key, false);
                    if (down) held++;
                    guard.Record(down, InputPartial);
                    if (!down) return guard.Interrupted(Result.Fail(Permission));
                }
                await delay(15, guard.Token);
            }
            finally
            {
                // Each accepted down gets one release, even if a previous release failed.
                while (held > 0)
                {
                    int key = seq.Keys[--held];
                    try { released &= send(key, true); }
                    catch (Exception) { released = false; }
                }
            }
            if (!released) return Result.Unknown(InputPartial);
            guard.Token.ThrowIfCancellationRequested();
        }
        return Result.Ok(Done);
    }

    public static Result Click(ActionGuard guard, Func<bool> sameWindow, Func<bool> move,
        Func<bool> atPoint, Func<bool, bool> button)
    {
        if (guard.Begin(sameWindow) is { } beforeMove) return beforeMove;
        bool moved = move();
        guard.Record(moved, InputPartial);
        if (!moved) return Result.Skip(Invalid);
        if (guard.Begin(() => sameWindow() && atPoint()) is { } beforeClick) return beforeClick;
        if (!button(false)) return Result.Unknown(InputPartial);
        // No cancellation or target check between the accepted down and its release.
        if (!button(true)) return Result.Unknown(InputPartial);
        guard.Token.ThrowIfCancellationRequested();
        return Result.Ok(Done);
    }

    public interface IAppTarget
    {
        bool Exited { get; }
        bool RequestClose();
        bool Terminate();
    }

    // Null lets a restart proceed to its separate launch check.
    public static async Task<Result?> CloseTargets(ActionGuard guard, IReadOnlyList<IAppTarget> targets,
        bool force, bool restart, Func<int, CancellationToken, Task<bool>> waitExit, string? unresolved = null)
    {
        // Do not start another instance when the full set could not be checked.
        if (unresolved != null && (restart || targets.Count == 0)) return Result.Skip(unresolved);
        if (targets.Count == 0) return restart ? null : Result.Skip(Missing);
        foreach (var target in targets)
        {
            if (target.Exited) continue;
            if (guard.Begin() is { } stopped) return stopped;
            guard.Record(target.RequestClose(), ClosePartial);
        }
        if (!await waitExit(10000, guard.Token))
        {
            if (!force) return guard.Interrupted(Result.Fail(AgentMessages.Timeout));
            bool refused = false;
            foreach (var target in targets)
            {
                if (target.Exited) continue;
                if (guard.Begin() is { } stopped) return stopped;
                bool sent = target.Terminate();
                guard.Record(sent, ClosePartial);
                refused |= !sent;
            }
            if (!await waitExit(2000, guard.Token))
                return guard.Interrupted(Result.Fail(refused ? Permission : AgentMessages.Timeout));
        }
        if (unresolved != null) return guard.Interrupted(Result.Skip(unresolved));
        if (restart) guard.Record(true, RestartIncomplete);
        return null;
    }
}
