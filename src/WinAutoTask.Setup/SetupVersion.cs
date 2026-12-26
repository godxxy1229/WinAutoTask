using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace WinAutoTask.Setup;

/// <summary>This setup is older than the installed version. Nothing has been changed.</summary>
public sealed class SetupDowngradeException(SetupVersion installed, SetupVersion package)
    : Exception($"Version {installed} is installed and this setup contains the older {package}.");

/// <summary>A release in semantic version order, so beta.9 comes before beta.10 and a beta before its release.</summary>
public sealed class SetupVersion : IComparable<SetupVersion>
{
    const int MaxLength = 64;
    const string Number = "(0|[1-9][0-9]*)", Label = "(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)";
    const string Build = @"(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?";
    static readonly Regex Shape = new($@"^(?<release>{Number}\.{Number}\.{Number}(-{Label}(\.{Label})*)?){Build}\z", RegexOptions.CultureInvariant);

    readonly string text;
    readonly string[] core, labels;

    SetupVersion(string text)
    {
        this.text = text;
        var parts = text.Split('-', 2);
        core = parts[0].Split('.');
        labels = parts.Length == 1 ? [] : parts[1].Split('.');
    }

    /// <summary>The version of this setup package.</summary>
    public static SetupVersion? Package { get; } =
        Parse(typeof(SetupVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>Reads a release and ignores build details after a plus sign. Returns null for anything else.</summary>
    public static SetupVersion? Parse(string? value) => ParseMarker(value?.Split('+')[0].Trim());

    // A saved marker must be complete, including any build details. Only the release
    // participates in version comparisons and backup names.
    internal static SetupVersion? ParseMarker(string? value)
    {
        if (value is not { Length: <= MaxLength }) return null;
        var match = Shape.Match(value);
        return match.Success ? new(match.Groups["release"].Value) : null;
    }

    /// <summary>
    /// The version of the program files in a folder, or null when it cannot be read. The uninstall entry is not used,
    /// because an update that was rolled back leaves its newer version there.
    /// </summary>
    public static SetupVersion? OfPrograms(string directory)
    {
        foreach (var name in new[] { "WinAutoTask.Service.dll", "WinAutoTask.Service.exe" })
        {
            var file = Path.Combine(directory, name);
            if (File.Exists(file) && Parse(FileVersionInfo.GetVersionInfo(file).ProductVersion) is { } version) return version;
        }
        return null;
    }

    /// <summary>Only an absent marker means legacy data. A damaged or locked marker needs review or a retry.</summary>
    public static SetupVersion? OfData(string directory)
    {
        try
        {
            using var file = File.OpenRead(Path.Combine(directory, SetupLayout.DataVersionName));
            if (file.Length <= MaxLength)
            {
                using var reader = new StreamReader(file);
                if (ParseMarker(reader.ReadToEnd().Trim()) is { } version) return version;
            }
            throw new SetupReviewException("The data-version marker is not valid.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public int CompareTo(SetupVersion? other)
    {
        if (other == null) return 1;
        int order = Compare(core, other.core);
        if (order != 0) return order;
        // A release comes after its own betas.
        if (labels.Length == 0 || other.labels.Length == 0) return other.labels.Length.CompareTo(labels.Length);
        return Compare(labels, other.labels);
    }

    static int Compare(string[] left, string[] right)
    {
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            string a = left[i], b = right[i];
            bool number = a.All(char.IsAsciiDigit);
            // Numbers come before words. They have no leading zeros, so the longer one is larger.
            int order = b.All(char.IsAsciiDigit).CompareTo(number);
            if (order == 0 && number) order = a.Length.CompareTo(b.Length);
            if (order == 0) order = string.CompareOrdinal(a, b);
            if (order != 0) return order;
        }
        return left.Length.CompareTo(right.Length);
    }

    public override string ToString() => text;
}
