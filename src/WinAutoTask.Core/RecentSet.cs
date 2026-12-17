namespace WinAutoTask.Core;

// HashSet iteration is not FIFO. Keep the eviction order separate from the index.
public sealed class RecentSet<T>(int capacity) where T : notnull
{
    readonly HashSet<T> items = [];
    readonly Queue<T> order = new();
    public int Count => items.Count;
    public bool Contains(T item) => items.Contains(item);
    public bool Add(T item)
    {
        if (!items.Add(item)) return false;
        order.Enqueue(item);
        while (order.Count > Math.Max(1, capacity)) items.Remove(order.Dequeue());
        return true;
    }
    public void Clear() { items.Clear(); order.Clear(); }
}
