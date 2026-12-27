using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;
using static WinAutoTask.Windows.RecoveryStage;

[assembly: InternalsVisibleTo("WinAutoTask.Service")]
[assembly: InternalsVisibleTo("WinAutoTask.Tests")]

namespace WinAutoTask.Windows;

internal enum ProbeResult : byte { None, Other, Timeout, Closed, Denied, BadData, IO, Reply, ErrorReply }

internal readonly record struct ProbeSample(long At, ProbeResult Result, CallStage? Stage, bool CheckpointError,
    ushort Total, ushort? Connect, ushort? Verify, ushort? Write, ushort? Read)
{
    // A missing duration is distinct from a measured zero.
    internal const ushort Limit = ushort.MaxValue - 1;
    internal bool Answered => Result is ProbeResult.Reply or ProbeResult.ErrorReply;

    internal bool Valid(long now, bool reply)
    {
        if (this == default) return true;
        if (At <= 0 || At > now || Result == ProbeResult.None || !Enum.IsDefined(Result) || Answered != reply ||
            Stage is { } stage && !Enum.IsDefined(stage) || reply && Stage != CallStage.Read || Total > Limit)
            return false;
        if (Total < Limit && (Connect ?? 0) + (Verify ?? 0) + (Write ?? 0) + (Read ?? 0) > Total) return false;
        if (Connect == null && Verify == null && Write == null && Read == null) return true;
        return Connect != null && Stage != null && (Verify != null) == (Stage >= CallStage.Verify) &&
            (Write != null) == (Stage >= CallStage.Write) && (Read != null) == (Stage == CallStage.Read);
    }
}

[Flags]
internal enum RecoveryStage : ushort
{
    Entered = 1, Stop = 2, StopReturned = 4, StopRefused = 8, Force = 16, ForceReturned = 32,
    Confirmed = 64, ConfirmationError = 128, Stopped = 256, Charged = 512, Start = 1024,
    StartReturned = 2048, Running = 4096
}

// One check only. A later start attempt never inherits an earlier STOP.
internal readonly record struct RecoverySample(long At, int Count, RecoveryStage Stages, long StartedAt, long RunningAt)
{
    const RecoveryStage StartSteps = Charged | Start | StartReturned | Running;
    const RecoveryStage StopSteps = Entered | Stop | StopReturned | StopRefused | Force | ForceReturned |
        Confirmed | ConfirmationError | Stopped;

    internal bool Has(RecoveryStage any) => (Stages & any) != 0;
    internal bool Valid(long now, ProbeSample third)
    {
        if (this == default) return third == default;
        if (At <= 0 || At < third.At || At > now || StartedAt > now || RunningAt > now ||
            Count is < 0 or 1 or 2 or > 1000 || (Stages & ~(StopSteps | StartSteps)) != 0) return false;

        if (Count == 0)
        {
            if (!Has(Charged) || Has(StopSteps)) return false;
        }
        else
        {
            if (Count == 3 && third.At != At) return false;
            if (Count == 3 && third.CheckpointError) return Stages == 0 && StartedAt == 0 && RunningAt == 0;
            if (!Has(Entered) || !ValidStop()) return false;
            if (Has(Charged) && (!Has(Stopped) || !Has(Confirmed))) return false;
        }
        if (Has(Start) != (StartedAt != 0) || Has(Running) != (RunningAt != 0)) return false;
        if (Has(Start) && (!Has(Charged) || StartedAt < At)) return false;
        if (Has(StartReturned) && !Has(Start)) return false;
        return !Has(Running) || Has(StartReturned) && RunningAt >= StartedAt;
    }

    bool ValidStop()
    {
        if (!Has(Stop)) return Count == 3 && Stages == Entered;
        if (!Has(StopReturned | StopRefused)) return Stages == (Entered | Stop);
        if (Has(StopReturned) && Has(StopRefused)) return false;
        if (Has(ForceReturned) && !Has(Force)) return false;
        if (Has(Confirmed) && Has(ConfirmationError)) return false;
        // A normal return requires publication before waiting. A refusal allows a verified forced end first.
        if (Has(StopReturned)) return !Has(Force | Stopped) || Has(Confirmed);
        if (!Has(ForceReturned)) return !Has(Confirmed | ConfirmationError) && !(Has(Force) && Has(Stopped));
        return !Has(Stopped) || Has(Confirmed);
    }
}

// WAT4, little endian. Four client samples, one control observation, magic and CRC32.
internal readonly record struct HealthRecord(ProbeSample First, ProbeSample Third, RecoverySample Control,
    ProbeSample Reply, ProbeSample Clean)
{
    internal const int Size = 88, Lifetime = 7 * 86400;
    internal bool Valid(long now)
    {
        if (!First.Valid(now, false) || !Third.Valid(now, false) || !Control.Valid(now, Third) ||
            !Reply.Valid(now, true) || !Clean.Valid(now, true)) return false;
        if (First == default && Control == default) return false;
        if (Reply == default) return Clean == default;
        if (Reply.At < Math.Max(First.At, Math.Max(Control.At, Math.Max(Control.StartedAt, Control.RunningAt)))) return false;
        return Reply.Result == ProbeResult.Reply ? Clean == Reply :
            Clean == default || Clean.Result == ProbeResult.Reply && Clean.At >= Reply.At;
    }

    internal static HealthRecord Load(string path, long now)
    {
        Span<byte> data = stackalloc byte[Size];
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
            if (file.Length != Size) return default;
            file.ReadExactly(data);
        }
        catch (FileNotFoundException) { return default; }
        return Decode(data, now);
    }

    internal static HealthRecord Decode(ReadOnlySpan<byte> data, long now)
    {
        if (data.Length != Size || !data[..4].SequenceEqual("WAT4"u8) || ReadUInt32LittleEndian(data[84..]) != Crc(data[..84]))
            return default;
        var control = new RecoverySample(ReadUInt32LittleEndian(data[36..]), ReadUInt16LittleEndian(data[40..]),
            (RecoveryStage)ReadUInt16LittleEndian(data[42..]), ReadUInt32LittleEndian(data[44..]), ReadUInt32LittleEndian(data[48..]));
        var record = new HealthRecord(Sample(data[4..]), Sample(data[20..]), control, Sample(data[52..]), Sample(data[68..]));
        if (!record.Valid(now)) return default;
        long oldest = now - Lifetime;
        if (record.First.At < oldest && control.At < oldest) return default;
        return record with
        {
            First = record.First.At < oldest ? default : record.First,
            Third = record.Third.At < oldest ? default : record.Third,
            Control = control.At < oldest ? default : control
        };
    }

    internal byte[] Encode()
    {
        var bytes = new byte[Size];
        Span<byte> data = bytes;
        "WAT4"u8.CopyTo(data);
        Put(data[4..], First);
        Put(data[20..], Third);
        WriteUInt32LittleEndian(data[36..], checked((uint)Control.At));
        WriteUInt16LittleEndian(data[40..], checked((ushort)Control.Count));
        WriteUInt16LittleEndian(data[42..], (ushort)Control.Stages);
        WriteUInt32LittleEndian(data[44..], checked((uint)Control.StartedAt));
        WriteUInt32LittleEndian(data[48..], checked((uint)Control.RunningAt));
        Put(data[52..], Reply);
        Put(data[68..], Clean);
        WriteUInt32LittleEndian(data[84..], Crc(data[..84]));
        return bytes;
    }

    static ProbeSample Sample(ReadOnlySpan<byte> data)
    {
        static ushort? Time(ReadOnlySpan<byte> bytes)
        {
            ushort value = ReadUInt16LittleEndian(bytes);
            return value == ushort.MaxValue ? null : value;
        }
        if (!data[..16].ContainsAnyExcept((byte)0)) return default;
        int phase = data[15] & 127;
        return new(ReadUInt32LittleEndian(data), (ProbeResult)data[14], phase == 0 ? null : (CallStage)(phase - 1),
            (data[15] & 128) != 0, ReadUInt16LittleEndian(data[4..]), Time(data[6..]), Time(data[8..]), Time(data[10..]), Time(data[12..]));
    }

    static void Put(Span<byte> data, ProbeSample sample)
    {
        if (sample == default) return;
        WriteUInt32LittleEndian(data, checked((uint)sample.At));
        WriteUInt16LittleEndian(data[4..], sample.Total);
        WriteUInt16LittleEndian(data[6..], sample.Connect ?? ushort.MaxValue);
        WriteUInt16LittleEndian(data[8..], sample.Verify ?? ushort.MaxValue);
        WriteUInt16LittleEndian(data[10..], sample.Write ?? ushort.MaxValue);
        WriteUInt16LittleEndian(data[12..], sample.Read ?? ushort.MaxValue);
        data[14] = (byte)sample.Result;
        data[15] = (byte)((sample.CheckpointError ? 128 : 0) | (sample.Stage is { } stage ? (int)stage + 1 : 0));
    }

    static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
        }
        return ~crc;
    }
}
