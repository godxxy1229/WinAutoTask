using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace WinAutoTask.Setup;

// Runs from the extracted installer, before the installed runtime or service is loaded.
// Never enumerate the live directory to decide what to compress.
internal static class PayloadCompression
{
    internal enum Mode : uint { Xpress4K = 0, Lzx = 1 }
    const uint FileProvider = 2; // WOF_PROVIDER_FILE
    [StructLayout(LayoutKind.Sequential)]
    struct CompressionInfo { public Mode Algorithm; public uint Flags; }

    [DllImport("wofutil.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int WofSetFileDataLocation(SafeFileHandle handle, uint provider, ref CompressionInfo info, uint length);

    [DllImport("wofutil.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int WofIsExternalFile(string path, out int external, out uint provider, out CompressionInfo info, ref uint length);

    // File.Copy does not preserve WOF. Remember the previous bundled runtime's
    // policy separately from the legacy service=1 marker for backward compatibility.
    internal static Mode? InstalledMode(string directory)
    {
        string probe = Path.Combine(directory, "System.Private.CoreLib.dll");
        if (!File.Exists(probe)) return null;
        try
        {
            uint length = (uint)Marshal.SizeOf<CompressionInfo>();
            if (WofIsExternalFile(probe, out int external, out uint provider, out var info, ref length) == 0 &&
                external != 0 && provider == FileProvider && length >= 4 && Enum.IsDefined(info.Algorithm))
                return info.Algorithm;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return null;
    }

    internal static void Run(SetupLayout layout, SetupLog log, Mode mode)
    {
        string source = AppContext.BaseDirectory;
        if (SetupLayout.SamePath(source, layout.AppDirectory) || !File.Exists(Path.Combine(source, "coreclr.dll")))
            throw new SetupReviewException("Compression requires the temporary bundled installer.");
        FolderSecurity.RequireTrustedExistingDataRoot(layout.DataRoot);
        if (SetupBackup.Pending(layout) == null)
            throw new SetupReviewException("No active installation.");
        log.FileReady = true;
        FolderSecurity.RejectLinkedPath(layout.AppDirectory);
        FolderSecurity.RejectLinksInside(layout.AppDirectory);
        FolderSecurity.Apply(layout.AppDirectory, FolderSecurity.ProgramFolderAcl());
        if (FolderSecurity.HasUnexpectedWriters(layout.AppDirectory))
            throw new SetupReviewException("Unexpected permissions on the install directory.");

        bool enabled = false;
        try { enabled = new DriveInfo(Path.GetPathRoot(layout.AppDirectory)!).DriveFormat == "NTFS"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var result = Apply(source, layout.AppDirectory, mode, enabled ? Compress : null);
        log.Write($"Storage {mode}: verified {result.Verified} files, compressed {result.Packed} binaries, " +
            $"skipped {result.Skipped}. First compression status 0x{result.FirstError:X8}.");
    }

    internal static (int Verified, int Packed, int Skipped, int FirstError) Apply(
        string source, string destination, Mode mode, Func<string, Mode, int>? compress)
    {
        FolderSecurity.RejectLinksInside(source);
        FolderSecurity.RejectLinksInside(destination);
        int verified = 0, packed = 0, skipped = 0, error = 0;
        foreach (string original in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, original);
            var target = new FileInfo(Path.Combine(destination, relative));
            // The extracted package is the reference. Never touch unins*, user data or a shared framework.
            var digest = Hash(original);
            Verify(target.FullName, digest);
            verified++;
            if (target.Length < 8192 || !(target.Extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                target.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))) continue;
            if (compress == null) { skipped++; continue; }
            int hr;
            try { hr = compress(target.FullName, mode); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
            {
                hr = e.HResult;
            }
            // An unavailable provider or incompressible file is OK only when the content is intact.
            Verify(target.FullName, digest);
            if (hr == 0) packed++;
            else { skipped++; if (error == 0) error = hr; }
        }
        if (verified == 0) throw new InvalidDataException("Empty installation source.");
        return (verified, packed, skipped, error);
    }

    static byte[] Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    static void Verify(string file, byte[] expected)
    {
        if (!Hash(file).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Installed file differs from the installer: " + Path.GetFileName(file));
    }

    internal static int Compress(string path, Mode mode)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var info = new CompressionInfo { Algorithm = mode };
        return WofSetFileDataLocation(handle, FileProvider, ref info, (uint)Marshal.SizeOf<CompressionInfo>());
    }
}
