namespace MoodleCourseDownloader.Agent;

// No result cache: only overlapping callers share work. A cancelled waiter must
// neither interrupt another caller nor leave an abandoned read joinable.
internal sealed class InFlightReads<TKey, TValue> where TKey : notnull
{
    private sealed class Entry(Func<CancellationToken, Task<TValue>> read)
    {
        internal readonly CancellationTokenSource Stop = new();
        internal Task<TValue> Result { get; private set; } = null!;
        internal int Waiters;

        internal void Start() => Result = Task.Run(() => read(Stop.Token));
    }

    private readonly Dictionary<TKey, Entry> _active = [];

    internal async Task<TValue> ReadAsync(TKey key, Func<CancellationToken, Task<TValue>> read, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Entry entry;
        lock (_active)
        {
            if (!_active.TryGetValue(key, out var current) || current.Result.IsCompleted)
            {
                current = new Entry(read);
                current.Start();
                _active[key] = current;
            }
            entry = current;
            ++entry.Waiters;
        }
        try { return await entry.Result.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            bool last;
            lock (_active)
            {
                last = --entry.Waiters == 0;
                if (last && _active.GetValueOrDefault(key) == entry) _active.Remove(key);
            }
            if (last)
            {
                if (!entry.Result.IsCompleted) entry.Stop.Cancel();
                _ = entry.Result.ContinueWith(finished =>
                {
                    _ = finished.Exception;
                    entry.Stop.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }
}
