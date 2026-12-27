using WinAutoTask.Windows;
using Xunit;
using static WinAutoTask.Windows.RecoveryStage;

namespace WinAutoTask.Tests;

public class HealthEvidenceTests
{
    const long Now = 1_900_000_000;
    const RecoveryStage Began = Entered | Stop;
    const RecoveryStage Accepted = Began | StopReturned | Confirmed;
    const RecoveryStage Restart = Charged | Start | StartReturned | Running;
    static readonly ProbeSample Failure = new(Now - 120, ProbeResult.Timeout, CallStage.Read, false, 4500, 5, 2, 3, 4490);
    static readonly ProbeSample Response = new(Now - 10, ProbeResult.Reply, CallStage.Read, false, 12, 0, 1, 0, 10);
    static readonly HealthRecord Full = new(Failure with { At = Now - 240 }, Failure,
        new(Now - 120, 3, Accepted | Stopped | Restart, Now - 105, Now - 100),
        Response with { At = Now - 60, Result = ProbeResult.ErrorReply, CheckpointError = true }, Response);

    static HealthRecord Read(HealthRecord record, long now = Now) => HealthRecord.Decode(record.Encode(), now);

    [Fact]
    public void EveryBitAndExactLengthMatter()
    {
        var bytes = Full.Encode();
        Assert.Equal(88, bytes.Length);
        Assert.Equal(Full, HealthRecord.Decode(bytes, Now));
        for (int i = 0; i < bytes.Length; ++i)
        {
            Assert.Equal(default, HealthRecord.Decode(bytes.AsSpan(0, i), Now));
            for (int bit = 1; bit <= 128; bit <<= 1)
            {
                bytes[i] ^= (byte)bit;
                Assert.Equal(default, HealthRecord.Decode(bytes, Now));
                bytes[i] ^= (byte)bit;
            }
        }
        Assert.Equal(default, HealthRecord.Decode([.. bytes, 0], Now));
    }

    [Fact]
    public void ExpireEachSampleAtSevenDaysAndNeverKeepRepliesAlone()
    {
        long limit = Full.First.At + 604800;
        Assert.Equal(Full, Read(Full, limit));
        Assert.Equal(Full with { First = default }, Read(Full, limit + 1));
        Assert.Equal(Full with { First = default }, Read(Full, Full.Third.At + 604800));
        Assert.Equal(default, Read(Full, Full.Third.At + 604801));
        Assert.Equal(default, Read(Full, Full.Clean.At - 1));
        var later = Full with { First = Failure with { At = Now }, Reply = default, Clean = default };
        Assert.Equal(new HealthRecord(later.First, default, default, default, default), Read(later, Now + 604800));
        Assert.Equal(default, Read(later, Now + 604801));
    }

    [Fact]
    public void AValidChecksumCannotEstablishContradictorySamples()
    {
        var control = Full.Control;
        HealthRecord[] invalid =
        [
            Full with { First = Failure with { Stage = (CallStage)9 } },
            Full with { First = Failure with { Stage = CallStage.Verify } },
            Full with { First = Failure with { Result = (ProbeResult)255 } },
            Full with { First = Failure with { Total = 4499 } },
            Full with { Third = Failure with { CheckpointError = true } },
            Full with { Third = default },
            Full with { Reply = default },
            Full with { Reply = Failure },
            Full with { Clean = Full.Reply },
            Full with { Clean = Response with { At = Full.Reply.At - 1 } },
            Full with { Reply = Response with { At = Full.Reply.At } },
            Full with { Reply = Full.Reply with { At = control.RunningAt - 1 } },
            Full with { Control = control with { Count = 2 } },
            Full with { Control = control with { Count = 1001 } },
            Full with { Control = control with { Count = 0 } },
            Full with { Control = control with { StartedAt = 0 } },
            Full with { Control = control with { RunningAt = control.StartedAt - 1 } },
            Full with { Control = control with { RunningAt = Now + 1 }, Reply = default, Clean = default }
        ];
        foreach (var record in invalid) Assert.Equal(default, Read(record));
    }

    [Fact]
    public void ImpossibleControlStagesAreRejectedEvenWhenResealed()
    {
        RecoveryStage[] invalid =
        [
            Stop, Entered | StopReturned, Entered | Force | ForceReturned | Confirmed,
            Began | Force | ForceReturned, Began | StopRefused | Confirmed,
            Began | StopReturned | Stopped, Began | StopRefused | Force | Stopped,
            Began | StopRefused | Force | ForceReturned | Stopped | ConfirmationError,
            Accepted | StopRefused, Accepted | ConfirmationError, Accepted | ForceReturned,
            Began | StopReturned | Charged, Accepted | Charged, Accepted | Stopped | Start,
            Accepted | Stopped | Charged | StartReturned, Accepted | Stopped | Charged | Start | Running,
            Entered | (RecoveryStage)8192
        ];
        foreach (var flags in invalid)
        {
            var control = new RecoverySample(Failure.At, 3, flags,
                flags.HasFlag(Start) ? Now - 110 : 0, flags.HasFlag(Running) ? Now - 100 : 0);
            Assert.Equal(default, Read(Full with { Control = control }));
        }
    }

    [Fact]
    public void ControlMayStartLaterOrUseEitherVerifiedForcePath()
    {
        RecoveryStage[] valid =
        [
            Entered, Began, Began | StopRefused, Began | StopReturned | ConfirmationError,
            Accepted | Force | ForceReturned, Began | StopRefused | Force | ForceReturned | Confirmed
        ];
        foreach (var flags in valid)
        {
            var record = Full with { Control = new(Failure.At, 3, flags, 0, 0) };
            Assert.Equal(record, Read(record));
        }
        var delayed = Full with { Control = Full.Control with { Count = 5, At = Now - 110 } };
        Assert.Equal(delayed, Read(delayed));
        var retry = Full with { Control = Full.Control with { Count = 0, Stages = Restart, At = Now - 105 } };
        Assert.Equal(retry, Read(retry));
        var blocked = Full with
        {
            Third = Failure with { CheckpointError = true },
            Control = new(Failure.At, 3, 0, 0, 0)
        };
        Assert.Equal(blocked, Read(blocked));
    }
}
