using System.Diagnostics;

namespace SonicCube.Shared.Ipc;

/// <summary>
/// One asynchronous worker. Continuous writes retain only the latest pending value per key, and those waiting
/// in a row are carried out together; every ordinary command is an ordering barrier. Time budgets include
/// time spent waiting.
/// </summary>
public sealed class SerialCommandQueue<TKey, TValue, TResult> where TKey : notnull
{
    /// <summary>Further commands are refused as "busy". Only a flood of requests gets anywhere near this.</summary>
    public const int MaxPending = 256;

    private readonly object _sync = new();
    private readonly LinkedList<Entry> _queue = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _latest = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Func<string, Exception?, TResult> _failure;
    private readonly Func<IReadOnlyList<KeyValuePair<TKey, TValue>>, CancellationToken, Task<TResult[]>> _writeLatest;
    private readonly Task _worker;
    private bool _stopped, _busy;

    private sealed class Entry : IDisposable
    {
        public Func<CancellationToken, Task<TResult>>? Operation; // null for a continuous write
        public required CancellationTokenSource Cancellation;
        public required TimeSpan Timeout;
        public long StartedAt = Stopwatch.GetTimestamp();
        public TaskCompletionSource<TResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration;
        public TKey? Key;
        public TValue? Value;
        public bool IsContinuous => Operation is null;
        public bool IsFinished => Completion.Task.IsCompleted;
        public bool IsExpired => Stopwatch.GetElapsedTime(StartedAt) >= Timeout;
        public void Dispose() { Registration.Dispose(); Cancellation.Dispose(); }
    }

    /// <param name="failure">Turns an error code into a result.</param>
    /// <param name="writeLatest">Carries out continuous writes, each with a different key, and returns a result for each.</param>
    public SerialCommandQueue(Func<string, Exception?, TResult> failure,
        Func<IReadOnlyList<KeyValuePair<TKey, TValue>>, CancellationToken, Task<TResult[]>> writeLatest)
    {
        _failure = failure;
        _writeLatest = writeLatest;
        _worker = Task.Run(WorkAsync);
    }

    public bool HasPendingWork { get { lock (_sync) return _busy || _queue.Count > 0; } }
    public int PendingCount { get { lock (_sync) return _queue.Count; } }
    public Task Completion => _worker;
    public event Action? CommandCompleted;

    public Task<TResult> Enqueue(Func<CancellationToken, Task<TResult>> operation, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return Add(operation, default, default, timeout, cancellationToken);
    }

    public Task<TResult> EnqueueLatest(TKey key, TValue value, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        Add(null, key, value, timeout, cancellationToken);

    /// <summary>Whether a newer value is waiting for this key, so that nobody needs the result of the current one.</summary>
    public bool HasNewer(TKey key)
    {
        lock (_sync) return _latest.TryGetValue(key, out var node) && !node.Value.IsFinished;
    }

    private Task<TResult> Add(Func<CancellationToken, Task<TResult>>? operation, TKey? key, TValue? value, TimeSpan timeout, CancellationToken cancellationToken)
    {
        bool continuous = operation is null;
        List<Entry>? removed = null;
        Entry? replaced = null;
        Entry entry;
        lock (_sync)
        {
            if (_stopped) return Task.FromResult(_failure("shutdown", null));
            // Even an already expired discrete request divides the stream into separate segments.
            if (!continuous) _latest.Clear();
            if (timeout <= TimeSpan.Zero) return Task.FromResult(_failure("timeout", null));
            if (cancellationToken.IsCancellationRequested) return Task.FromResult(_failure("cancelled", null));
            if (_queue.Count >= MaxPending)
            {
                // Commands whose callers gave up stay in line until it is their turn. They must not use up the room.
                removed = RemoveFinished();
                if (_queue.Count >= MaxPending) return Task.FromResult(_failure("busy", null));
            }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
            entry = new Entry { Operation = operation, Cancellation = cancellation, Timeout = timeout, Key = key, Value = value };
            entry.Registration = cancellation.Token.Register(() => entry.Completion.TrySetResult(
                _failure(_shutdown.IsCancellationRequested ? "shutdown" : cancellationToken.IsCancellationRequested ? "cancelled" : "timeout", null)));
            cancellation.CancelAfter(timeout);
            if (continuous && _latest.TryGetValue(key!, out var previous))
            {
                replaced = previous.Value;
                // Retain the key's position so other keys cannot starve it during a long drag.
                previous.Value = entry;
            }
            else
            {
                var node = _queue.AddLast(entry);
                if (continuous) _latest[key!] = node;
            }
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        if (replaced is not null)
        {
            replaced.Completion.TrySetResult(_failure("superseded", null));
            replaced.Dispose();
        }
        removed?.ForEach(finished => finished.Dispose());
        return entry.Completion.Task;
    }

    // Called under _sync.
    private List<Entry> RemoveFinished()
    {
        var finished = new List<Entry>();
        for (var node = _queue.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.IsFinished) { Unlink(node); finished.Add(node.Value); }
            node = next;
        }
        return finished;
    }

    // Called under _sync.
    private void Unlink(LinkedListNode<Entry> node)
    {
        _queue.Remove(node);
        if (node.Value.IsContinuous && _latest.TryGetValue(node.Value.Key!, out var current) && ReferenceEquals(current, node))
            _latest.Remove(node.Value.Key!);
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            var entries = new List<Entry>();
            lock (_sync)
            {
                if (_stopped) return;
                // One command, or all continuous writes up to the next command.
                while (_queue.First is { } node && (entries.Count == 0 || (entries[0].IsContinuous && node.Value.IsContinuous)))
                {
                    Unlink(node);
                    entries.Add(node.Value);
                }
                _busy = entries.Count > 0;
            }
            if (entries.Count == 0)
            {
                await _signal.WaitAsync().ConfigureAwait(false);
                continue;
            }
            try { await RunAsync(entries).ConfigureAwait(false); }
            finally
            {
                foreach (var entry in entries) entry.Dispose();
                lock (_sync) _busy = false;
                try { CommandCompleted?.Invoke(); } catch { }
            }
        }
    }

    private async Task RunAsync(List<Entry> entries)
    {
        var ready = new List<Entry>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.IsExpired) entry.Completion.TrySetResult(_failure("timeout", null));
            if (entry.IsFinished) continue;
            // A command that has already been removed may have kept two values for one key apart. The later one counts.
            int earlier = entry.IsContinuous ? ready.FindIndex(e => EqualityComparer<TKey>.Default.Equals(e.Key, entry.Key)) : -1;
            if (earlier >= 0)
            {
                ready[earlier].Completion.TrySetResult(_failure("superseded", null));
                ready.RemoveAt(earlier);
            }
            ready.Add(entry);
        }
        if (ready.Count == 0) return;

        // Each caller stops waiting when its own time is up. Writes made together may take as long as the last one.
        var token = ready.MaxBy(e => e.StartedAt + e.Timeout.TotalSeconds * Stopwatch.Frequency)!.Cancellation.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            TResult[] results = ready[0].Operation is { } operation
                ? [await operation(token).ConfigureAwait(false)]
                : await _writeLatest(ready.ConvertAll(e => KeyValuePair.Create(e.Key!, e.Value!)), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < ready.Count; i++)
                ready[i].Completion.TrySetResult(ready[i].IsExpired ? _failure("timeout", null) : results[i]);
        }
        catch (OperationCanceledException)
        {
            foreach (var entry in ready)
                entry.Completion.TrySetResult(_failure(_shutdown.IsCancellationRequested ? "shutdown" : "timeout", null));
        }
        catch (Exception ex)
        {
            foreach (var entry in ready) entry.Completion.TrySetResult(_failure("error", ex));
        }
    }

    /// <summary>Reject new work, cancel the current operation and complete all queued callers.</summary>
    public void Stop()
    {
        Entry[] pending;
        lock (_sync)
        {
            if (_stopped) return;
            _stopped = true;
            pending = _queue.ToArray();
            _queue.Clear();
            _latest.Clear();
            if (_signal.CurrentCount == 0) _signal.Release();
        }
        _shutdown.Cancel();
        foreach (var entry in pending)
        {
            entry.Completion.TrySetResult(_failure("shutdown", null));
            entry.Dispose();
        }
    }
}
