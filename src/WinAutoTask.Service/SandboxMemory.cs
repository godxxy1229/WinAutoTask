using System.Diagnostics;
using System.Globalization;
using System.Runtime;

namespace WinAutoTask.Service;

internal static class SandboxMemory
{
    internal static Timer Start()
    {
        Console.WriteLine($"GC server={GCSettings.IsServerGC} cpu={Environment.ProcessorCount} version={Environment.Version}");
        Console.WriteLine("Seconds PrivateMiB CommitMiB HeapAfterMiB FragmentMiB Gen0BeforeMiB AllocatedMiB Gen0 Gen1 Gen2 Handles Threads");
        var clock=Stopwatch.StartNew();
        return new Timer(_ =>
        {
            try
            {
                using var p=Process.GetCurrentProcess();
                var gc=GC.GetGCMemoryInfo();
                const double mib=1048576d;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{clock.Elapsed.TotalSeconds:F1} {p.PrivateMemorySize64/mib:F2} {gc.TotalCommittedBytes/mib:F2} {gc.HeapSizeBytes/mib:F2} {gc.FragmentedBytes/mib:F2} {gc.GenerationInfo[0].SizeBeforeBytes/mib:F2} {GC.GetTotalAllocatedBytes()/mib:F2} {GC.CollectionCount(0)} {GC.CollectionCount(1)} {GC.CollectionCount(2)} {p.HandleCount} {p.Threads.Count}"));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or System.ComponentModel.Win32Exception) { }
        },null,0,1000);
    }
}
