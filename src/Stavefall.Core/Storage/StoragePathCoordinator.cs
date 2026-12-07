using System.Globalization;
using System.Threading.Channels;
using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Storage;

/// <summary>Weak-reference-backed table keyed by normalized file paths that prunes dead entries automatically.</summary>
internal sealed class StoragePathTable<T> where T : class
{
    private const int PruneThreshold = 64;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, WeakReference<T>> _entries = new(StringComparer.OrdinalIgnoreCase);

    internal int Count
    {
        get
        {
            lock (_sync)
            {
                PruneDeadEntriesLocked();
                return _entries.Count;
            }
        }
    }

    internal T GetOrCreate(string filePath, Func<string, T> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(factory);
        string fullPath = Path.GetFullPath(filePath);
        lock (_sync)
        {
            if (_entries.TryGetValue(fullPath, out WeakReference<T>? existingRef) && existingRef.TryGetTarget(out T? existing))
            {
                return existing;
            }
            if (_entries.Count >= PruneThreshold)
            {
                PruneDeadEntriesLocked();
            }
            T created = factory(fullPath);
            _entries[fullPath] = new WeakReference<T>(created);
            return created;
        }
    }

    private void PruneDeadEntriesLocked()
    {
        if (_entries.Count == 0)
        {
            return;
        }
        List<string>? dead = null;
        foreach (KeyValuePair<string, WeakReference<T>> kvp in _entries)
        {
            if (!kvp.Value.TryGetTarget(out _))
            {
                (dead ??= []).Add(kvp.Key);
            }
        }
        if (dead is not null)
        {
            for (int i = 0; i < dead.Count; i++)
            {
                _entries.Remove(dead[i]);
            }
        }
    }
}

/// <summary>Single-writer FIFO <see cref="Channel{T}"/> coordinator keyed by canonical storage file path.</summary>
internal sealed class StoragePathCoordinator
{
    private const string LogCategory = AtomicFileHelper.LogCategory;
    private static readonly StoragePathTable<StoragePathCoordinator> Coordinators = new();
    private static readonly AsyncLocal<ActiveCoordinatorNode?> ActiveWorkerNodes = new();
    private readonly Channel<Func<Task>> _channel = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly AsyncGate _execGate = new();
    private readonly Lock _workerLock = new();
    private bool _workerRunning;
    private int _pendingOrActiveCount, _ownerThreadId;
    private object? _lastKnownGood, _indexCache;

    private StoragePathCoordinator(string canonicalPath) => CanonicalPath = canonicalPath;

    internal string CanonicalPath
    {
        get;
    }
    internal static int ActiveCoordinatorTableCount => Coordinators.Count;
    internal object? LastKnownGood
    {
        get => Volatile.Read(ref _lastKnownGood); set => Volatile.Write(ref _lastKnownGood, value);
    }
    internal object? IndexCache
    {
        get => Volatile.Read(ref _indexCache); set => Volatile.Write(ref _indexCache, value);
    }
    internal static StoragePathCoordinator ForPath(string filePath) => Coordinators.GetOrCreate(filePath, static path => new StoragePathCoordinator(path));

    internal void ExecuteSync(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        _ = ExecuteSync(() => { work(); return true; });
    }

    internal T ExecuteSync<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        int tid = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _ownerThreadId) == tid)
        {
            return work();
        }
        while (true)
        {
            if (Volatile.Read(ref _pendingOrActiveCount) > 0)
            {
                Flush();
            }
            _execGate.Wait();
            try
            {
                if (Volatile.Read(ref _pendingOrActiveCount) == 0 || IsReentrantCall())
                {
                    Volatile.Write(ref _ownerThreadId, tid);
                    try
                    {
                        return work();
                    }
                    finally { Volatile.Write(ref _ownerThreadId, 0); }
                }
            }
            finally { _execGate.Release(); }
        }
    }

    internal void EnqueueFireAndForget(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        EnqueueWorkItem(() => RunUnderGateAsync(work, "Background persistence"));
    }

    internal void EnqueueGated(Task<bool> gateTask, Action onGateTrue)
    {
        ArgumentNullException.ThrowIfNull(gateTask);
        ArgumentNullException.ThrowIfNull(onGateTrue);
        EnqueueWorkItem(async () =>
        {
            bool shouldRun = false;
            try
            {
                shouldRun = await gateTask.ConfigureAwait(false);
            }
            catch (Exception ex) { AppLog.Warn(LogCategory, $"Gating task for '{Path.GetFileName(CanonicalPath)}' faulted; dependent update skipped.", ex); }
            if (shouldRun)
            {
                await RunUnderGateAsync(onGateTrue, "Gated background persistence").ConfigureAwait(false);
            }
        });
    }

    internal Task EnqueueAsync(Action work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return EnqueueAsync(() => { work(); return true; }, cancellationToken);
    }

    internal Task<T> EnqueueAsync<T>(Func<T> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueWorkItem(async () =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return;
            }
            bool gateAcquired = false;
            try
            {
                await _execGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                gateAcquired = true;
                Volatile.Write(ref _ownerThreadId, Environment.CurrentManagedThreadId);
                tcs.TrySetResult(work());
            }
            catch (OperationCanceledException oce) { tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : cancellationToken); }
            catch (Exception ex) { tcs.TrySetException(ex); }
            finally { if (gateAcquired) { Volatile.Write(ref _ownerThreadId, 0); _execGate.Release(); } }
        });
        return tcs.Task;
    }

    internal void Flush() => _ = Flush(Timeout.InfiniteTimeSpan);

    internal bool Flush(TimeSpan timeout)
    {
        if (Volatile.Read(ref _pendingOrActiveCount) == 0 || IsReentrantCall())
        {
            return true;
        }
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueWorkItem(() => { barrier.TrySetResult(); return Task.CompletedTask; });
        bool drained = barrier.Task.Wait(timeout);
        if (!drained)
        {
            AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Flush of '{Path.GetFileName(CanonicalPath)}' timed out after {timeout.TotalMilliseconds:0} ms with {Volatile.Read(ref _pendingOrActiveCount)} pending operation(s)."));
        }
        return drained;
    }

    internal Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _pendingOrActiveCount) == 0 || IsReentrantCall())
        {
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EnqueueWorkItem(() => { if (cancellationToken.IsCancellationRequested) { tcs.TrySetCanceled(cancellationToken); } else { tcs.TrySetResult(); } return Task.CompletedTask; });
        return tcs.Task;
    }

    private async Task RunUnderGateAsync(Action work, string context)
    {
        await _execGate.WaitAsync().ConfigureAwait(false);
        Volatile.Write(ref _ownerThreadId, Environment.CurrentManagedThreadId);
        try
        {
            work();
        }
        catch (Exception ex) { AppLog.Error(LogCategory, $"{context} for '{Path.GetFileName(CanonicalPath)}' failed.", ex); }
        finally { Volatile.Write(ref _ownerThreadId, 0); _execGate.Release(); }
    }

    private void EnqueueWorkItem(Func<Task> workItem)
    {
        Interlocked.Increment(ref _pendingOrActiveCount);
        if (!_channel.Writer.TryWrite(workItem))
        {
            Interlocked.Decrement(ref _pendingOrActiveCount);
            throw new InvalidOperationException("Storage coordinator channel unexpectedly closed.");
        }
        lock (_workerLock)
        {
            if (!_workerRunning)
            {
                _workerRunning = true;
                _ = Task.Run(RunWorkerAsync);
            }
        }
    }

    private async Task RunWorkerAsync()
    {
        ActiveCoordinatorNode? prevNode = ActiveWorkerNodes.Value;
        ActiveWorkerNodes.Value = new ActiveCoordinatorNode(this, null);
        try
        {
            while (true)
            {
                while (_channel.Reader.TryRead(out Func<Task>? item))
                {
                    try
                    {
                        await item().ConfigureAwait(false);
                    }
                    catch (Exception ex) { AppLog.Error(LogCategory, $"Storage worker item for '{Path.GetFileName(CanonicalPath)}' faulted.", ex); }
                    finally { Interlocked.Decrement(ref _pendingOrActiveCount); }
                }

                lock (_workerLock)
                {
                    if (_channel.Reader.TryPeek(out _))
                    {
                        continue;
                    }
                    _workerRunning = false;
                    return;
                }
            }
        }
        finally
        {
            ActiveWorkerNodes.Value = prevNode;
        }
    }

    private bool IsReentrantCall()
    {
        if (Volatile.Read(ref _ownerThreadId) == Environment.CurrentManagedThreadId)
        {
            return true;
        }
        for (ActiveCoordinatorNode? node = ActiveWorkerNodes.Value; node is not null; node = node.Parent)
        {
            if (ReferenceEquals(node.Coordinator, this))
            {
                return true;
            }
        }
        return false;
    }

    private sealed record ActiveCoordinatorNode(StoragePathCoordinator Coordinator, ActiveCoordinatorNode? Parent);

    private sealed class AsyncGate
    {
        private readonly Lock _sync = new();
        private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
        private bool _held;

        internal void Wait()
        {
            TaskCompletionSource<bool>? tcs = null;
            lock (_sync)
            {
                if (!_held)
                {
                    _held = true;
                    return;
                }
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(tcs);
            }
            _ = tcs.Task.GetAwaiter().GetResult();
        }

        internal Task WaitAsync(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }
            TaskCompletionSource<bool> tcs;
            lock (_sync)
            {
                if (!_held)
                {
                    _held = true;
                    return Task.CompletedTask;
                }
                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(tcs);
            }
            return cancellationToken.CanBeCanceled ? WaitWithCancellationAsync(tcs, cancellationToken) : tcs.Task;
        }

        internal void Release()
        {
            while (true)
            {
                TaskCompletionSource<bool> next;
                lock (_sync)
                {
                    if (_waiters.Count == 0)
                    {
                        _held = false;
                        return;
                    }
                    next = _waiters.Dequeue();
                }
                if (next.TrySetResult(true))
                {
                    return;
                }
            }
        }

        private static async Task WaitWithCancellationAsync(TaskCompletionSource<bool> tcs, CancellationToken cancellationToken)
        {
            using CancellationTokenRegistration cancellationRegistration = cancellationToken.Register(static (state, token) => ((TaskCompletionSource<bool>)state!).TrySetCanceled(token), tcs);
            _ = await tcs.Task.ConfigureAwait(false);
        }
    }
}
