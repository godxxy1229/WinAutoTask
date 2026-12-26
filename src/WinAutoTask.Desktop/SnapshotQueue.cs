namespace WinAutoTask.Desktop;

public partial class MainWindow
{
    // Dispatcher only. Every waiter needs a read that STARTS after it joined. A single
    // pending batch takes the newest selection and the strongest of the requested checks.
    enum ReadPurpose { Display, Check, Pause }
    sealed class ReadBatch
    {
        internal ReadPurpose Purpose;
        internal bool Force;
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    ReadBatch? activeRead, pendingRead;
    long requestedReads;
    bool changing, sendingPause;
    bool refreshing => activeRead != null || pendingRead != null;

    Task Refresh(bool force = false, ReadPurpose purpose = ReadPurpose.Check)
    {
        if (!CanRefresh) return Task.CompletedTask;
        requestedReads++;
        var batch = pendingRead ??= new();
        if (purpose > batch.Purpose) batch.Purpose = purpose;
        batch.Force |= force;
        RunReads();
        return batch.Done.Task;
    }

    Task RefreshDisplay() => Refresh(purpose: ReadPurpose.Display);

    async void RunReads()
    {
        if (activeRead != null) return;
        while (pendingRead is { } batch)
        {
            // A confirmed stop owns the next check through send and read-back. A
            // filter change during either is picked up by that read or the next one.
            if (CanRefresh && batch.Purpose != ReadPurpose.Pause && (sendingPause || stopping || changing)) return;
            activeRead = batch;
            pendingRead = null;
            try
            {
                if (CanRefresh) await ReadSnapshot(batch, requestedReads);
            }
            finally
            {
                activeRead = null;
                batch.Done.SetResult();
            }
        }
    }
}
