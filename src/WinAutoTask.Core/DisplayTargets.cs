using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WinAutoTask.Core;

// One physical screen chosen for a monitor schedule. A schedule without a target keeps the all-screen command.
// The ID hashes the EDID manufacturer, product and serial number, so it follows the screen across ports, docks
// and reordering. A screen without a usable serial number cannot be told apart from an identical model and is never offered.
public static class DisplayTargets
{
    public const int MaxScreens = 16, MaxApproved = 16;
    // A local approval stored next to the topology ID in State.VerifiedDisplays. Never part of an exported configuration.
    const string Prefix = "screen:";
    public const string ClearScreens = "screen:all";
    static ReadOnlySpan<byte> Header => [0, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0];

    public static bool Valid(string? id) => id is { Length: 16 } && id.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    // Two monitor schedules are independent only when each names a different screen. No target means every screen.
    public static bool Overlap(string? a, string? b) => !Valid(a) || !Valid(b) || a == b;

    // Factory defaults shared by many units of one model. 0x01010101 and other repeated bytes include 0 and 0xFFFFFFFF.
    static bool Usable(uint serial) => serial is not (1 or 0x12345678) && serial != (serial & 0xFF) * 0x01010101u;
    static readonly HashSet<string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    { "NA", "NONE", "NULL", "UNKNOWN", "DEFAULT", "SN", "SERIAL", "SERIALNO", "SERIALNUMBER",
      "123456", "12345678", "123456789", "1234567890", "0123456789", "1234567890123" };
    static bool Usable(string text, string? model)
    {
        string key = string.Concat(text.Where(char.IsAsciiLetterOrDigit));
        return key.TrimStart('0') is not ("" or "1") && key.Any(c => c != key[0]) && !Defaults.Contains(key) &&
            !text.Equals(model, StringComparison.OrdinalIgnoreCase);
    }

    public static string? Identity(ReadOnlySpan<byte> edid)
    {
        if (edid.Length < 128 || !edid[..8].SequenceEqual(Header)) return null;
        byte sum = 0;
        foreach (byte b in edid[..128]) sum += b;
        if (sum != 0) return null;
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(edid[12..16]);
        string text = Descriptor(edid, 0xFF) ?? "";
        // One usable number is enough. The hash still covers both values, so IDs that were already usable do not change.
        if (!Usable(serial) && !Usable(text, Descriptor(edid, 0xFC))) return null;
        var key = $"{edid[8]:X2}{edid[9]:X2}/{edid[10]:X2}{edid[11]:X2}/{serial:X8}/{text}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 8);
    }

    // Text of an EDID display descriptor, for example 0xFC for the model name and 0xFF for the serial text.
    public static string? Descriptor(ReadOnlySpan<byte> edid, byte tag)
    {
        if (edid.Length < 128) return null;
        for (int at = 54; at <= 108; at += 18)
        {
            var d = edid.Slice(at, 18);
            if (d[0] != 0 || d[1] != 0 || d[3] != tag) continue;
            var text = Encoding.ASCII.GetString(d[5..18]);
            int end = text.IndexOf('\n');
            text = (end >= 0 ? text[..end] : text).Trim();
            return text.Length > 0 && text.All(c => c is >= ' ' and <= '~') ? text : null;
        }
        return null;
    }

    // Single is false when Windows reports more than one physical screen for the output, for example in duplicate mode.
    public readonly record struct Candidate(string? Id, bool Single);

    // Index of the one screen to control, or -1. A missing, duplicated or mirrored target is refused.
    // The caller then holds the schedule. It never falls back to every screen.
    public static int Match(IReadOnlyList<Candidate> screens, string? target)
    {
        if (!Valid(target) || screens.Count is 0 or > MaxScreens) return -1;
        int found = -1;
        for (int i = 0; i < screens.Count; i++)
        {
            if (screens[i].Id != target) continue;
            if (found >= 0) return -1;
            found = i;
        }
        return found >= 0 && screens[found].Single ? found : -1;
    }

    public static string Approval(string id) => Prefix + id;
    public static string? FromApproval(string? value) =>
        value is { Length: 23 } && value.StartsWith(Prefix, StringComparison.Ordinal) && Valid(value[7..]) ? value[7..] : null;
    public static bool Approved(string[] verified, string? id) => Valid(id) && verified.Contains(Prefix + id);
    public static IEnumerable<string> Approvals(string[] verified) => verified.Where(v => FromApproval(v) != null);

    // Null when the local list is full. Approving the same screen again keeps one entry.
    public static string[]? Approve(string[] verified, string id)
    {
        if (!Valid(id)) return null;
        if (Approved(verified, id)) return verified;
        return Approvals(verified).Count() >= MaxApproved ? null : [.. verified, Prefix + id];
    }
}
