using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Stavefall.Core.Diagnostics;

namespace Stavefall.Core.Storage;

/// <summary>Single-writer FIFO <see cref="Channel{T}"/> coordinator keyed by canonical storage file path, with cross-process mutex serialization.</summary>
internal sealed class StoragePathCoordinator
{
    private const string LogCategory = AtomicFileHelper.LogCategory;
    private static readonly TimeSpan CrossProcessMutexTimeout = TimeSpan.FromSeconds(10);
    private static readonly Lock TableSync = new();
    private static readonly Dictionary<string, WeakReference<StoragePathCoordinator>> Coordinators = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AsyncLocal<ActiveCoordinatorNode?> ActiveWorkerNodes = new();
    private readonly Channel<Func<Task>> _channel = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    private readonly AsyncGate _execGate = new();
    private readonly Lock _workerLock = new();
    private readonly string _canonicalPath, _crossProcessMutexName;
    private bool _workerRunning, _crossProcessMutexUnavailable;
    private int _pendingOrActiveCount, _ownerThreadId;
    private object? _lastKnownGood, _indexCache;
    private StorageRecoveryNotice? _lastRecoveryNotice;

    private StoragePathCoordinator(string canonicalPath)
    {
        _canonicalPath = canonicalPath;
        _crossProcessMutexName = GetCrossProcessMutexName(canonicalPath);
    }

    internal string CanonicalPath => _canonicalPath;
    internal object? LastKnownGood
    {
        get => Volatile.Read(ref _lastKnownGood); set => Volatile.Write(ref _lastKnownGood, value);
    }
    internal object? IndexCache
    {
        get => Volatile.Read(ref _indexCache); set => Volatile.Write(ref _indexCache, value);
    }
    internal StorageRecoveryNotice? LastRecoveryNotice
    {
        get => Volatile.Read(ref _lastRecoveryNotice); set => Volatile.Write(ref _lastRecoveryNotice, value);
    }

    internal static string GetCrossProcessMutexName(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string normalized = Path.GetFullPath(filePath).ToUpperInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "Local\\Stavefall.Storage." + Convert.ToHexString(hash.AsSpan(0, 8));
    }

    internal static int ActiveCoordinatorTableCount
    {
        get
        {
            lock (TableSync)
            {
                PruneDeadEntriesLocked();
                return Coordinators.Count;
            }
        }
    }

    internal static StoragePathCoordinator ForPath(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string fullPath = Path.GetFullPath(filePath);
        lock (TableSync)
        {
            if (Coordinators.TryGetValue(fullPath, out WeakReference<StoragePathCoordinator>? existingRef) && existingRef.TryGetTarget(out StoragePathCoordinator? existing))
            {
                return existing;
            }
            if (Coordinators.Count >= 64)
            {
                PruneDeadEntriesLocked();
            }
            var created = new StoragePathCoordinator(fullPath);
            Coordinators[fullPath] = new WeakReference<StoragePathCoordinator>(created);
            return created;
        }
    }

    internal static void InvalidateIfPresent(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }
        StoragePathCoordinator? coord = null;
        lock (TableSync)
        {
            if (Coordinators.TryGetValue(Path.GetFullPath(filePath), out WeakReference<StoragePathCoordinator>? wr))
            {
                _ = wr.TryGetTarget(out coord);
            }
        }
        if (coord is not null)
        {
            coord.IndexCache = coord.LastKnownGood = null;
        }
    }

    private static void PruneDeadEntriesLocked()
    {
        List<string>? dead = null;
        foreach (KeyValuePair<string, WeakReference<StoragePathCoordinator>> kvp in Coordinators)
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
                Coordinators.Remove(dead[i]);
            }
        }
    }

    internal static T ExecuteMultiSync<T>(IReadOnlyList<string> filePaths, Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        ArgumentNullException.ThrowIfNull(work);
        if (filePaths.Count == 0)
        {
            return work();
        }
        var unique = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < filePaths.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(filePaths[i]))
            {
                unique.Add(Path.GetFullPath(filePaths[i]));
            }
        }
        if (unique.Count == 0)
        {
            return work();
        }
        var coords = new StoragePathCoordinator[unique.Count];
        int idx = 0;
        foreach (string path in unique)
        {
            coords[idx++] = ForPath(path);
        }
        return ExecuteNested(coords, 0, work);
    }

    private static T ExecuteNested<T>(StoragePathCoordinator[] coords, int index, Func<T> work)
        => index >= coords.Length
            ? work()
            : coords[index].ExecuteSync(() => ExecuteNested(coords, index + 1, work));

    internal void ExecuteSync(Action work) => _ = ExecuteSync(work, static a => { a(); return true; });
    internal T ExecuteSync<T>(Func<T> work) => ExecuteSync(work, static f => f());

    internal TResult ExecuteSync<TState, TResult>(TState state, Func<TState, TResult> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        int tid = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _ownerThreadId) == tid)
        {
            return work(state);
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
                        return RunWithCrossProcessLock(state, work);
                    }
                    finally
                    {
                        Volatile.Write(ref _ownerThreadId, 0);
                    }
                }
            }
            finally
            {
                _execGate.Release();
            }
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
            catch (Exception ex)
            {
                AppLog.Warn(LogCategory, $"Gating task for '{Path.GetFileName(_canonicalPath)}' faulted; dependent update skipped.", ex);
            }
            if (shouldRun)
            {
                await RunUnderGateAsync(onGateTrue, "Gated background persistence").ConfigureAwait(false);
            }
        });
    }

    internal Task EnqueueAsync(Action work, CancellationToken cancellationToken = default)
        => EnqueueAsync(() => { work(); return true; }, cancellationToken);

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
            bool acquired = false;
            try
            {
                await _execGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
                Volatile.Write(ref _ownerThreadId, Environment.CurrentManagedThreadId);
                tcs.TrySetResult(RunWithCrossProcessLock(work, static f => f()));
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : cancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                if (acquired)
                {
                    Volatile.Write(ref _ownerThreadId, 0);
                    _execGate.Release();
                }
            }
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
            AppLog.Warn(LogCategory, string.Create(CultureInfo.InvariantCulture, $"Flush of '{Path.GetFileName(_canonicalPath)}' timed out after {timeout.TotalMilliseconds:0} ms with {Volatile.Read(ref _pendingOrActiveCount)} pending operation(s)."));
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
        EnqueueWorkItem(() =>
        {
            _ = cancellationToken.IsCancellationRequested ? tcs.TrySetCanceled(cancellationToken) : tcs.TrySetResult();
            return Task.CompletedTask;
        });
        return tcs.Task;
    }

    private async Task RunUnderGateAsync(Action work, string context)
    {
        await _execGate.WaitAsync().ConfigureAwait(false);
        Volatile.Write(ref _ownerThreadId, Environment.CurrentManagedThreadId);
        try
        {
            _ = RunWithCrossProcessLock(work, static a => { a(); return true; });
        }
        catch (Exception ex)
        {
            AppLog.Error(LogCategory, $"{context} for '{Path.GetFileName(_canonicalPath)}' failed.", ex);
        }
        finally
        {
            Volatile.Write(ref _ownerThreadId, 0);
            _execGate.Release();
        }
    }

    private Mutex? TryOpenCrossProcessMutex()
    {
        if (Volatile.Read(ref _crossProcessMutexUnavailable))
        {
            return null;
        }
        try
        {
            return new Mutex(initiallyOwned: false, name: _crossProcessMutexName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException or PlatformNotSupportedException)
        {
            Volatile.Write(ref _crossProcessMutexUnavailable, true);
            AppLog.Warn(LogCategory, $"Cross-process storage mutex '{_crossProcessMutexName}' unavailable; falling back to in-process coordination.", ex);
            return null;
        }
    }

    private TResult RunWithCrossProcessLock<TState, TResult>(TState state, Func<TState, TResult> work)
    {
        using Mutex? mutex = TryOpenCrossProcessMutex();
        bool owned = false;
        if (mutex is not null)
        {
            try
            {
                owned = mutex.WaitOne(CrossProcessMutexTimeout);
            }
            catch (AbandonedMutexException)
            {
                AppLog.Warn(LogCategory, $"Recovered abandoned cross-process storage lock for '{Path.GetFileName(_canonicalPath)}'.");
                owned = true;
            }
            if (!owned)
            {
                throw new IOException($"Timed out waiting for cross-process storage lock for '{Path.GetFileName(_canonicalPath)}'.");
            }
        }
        try
        {
            return work(state);
        }
        finally
        {
            if (owned && mutex is not null)
            {
                mutex.ReleaseMutex();
            }
        }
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
        ActiveWorkerNodes.Value = new ActiveCoordinatorNode(this, prevNode);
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
                    catch (Exception ex)
                    {
                        AppLog.Error(LogCategory, $"Storage worker item for '{Path.GetFileName(_canonicalPath)}' faulted.", ex);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pendingOrActiveCount);
                    }
                }
                lock (_workerLock)
                {
                    if (!_channel.Reader.TryPeek(out _))
                    {
                        _workerRunning = false;
                        return;
                    }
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

        internal void Wait() => _ = TryAcquireOrEnqueue()?.Task.GetAwaiter().GetResult();

        internal Task WaitAsync(CancellationToken ct = default)
            => ct.IsCancellationRequested ? Task.FromCanceled(ct)
                : TryAcquireOrEnqueue() is not { } tcs ? Task.CompletedTask
                : ct.CanBeCanceled ? WaitWithCancellationAsync(tcs, ct) : tcs.Task;

        private TaskCompletionSource<bool>? TryAcquireOrEnqueue()
        {
            lock (_sync)
            {
                if (!_held)
                {
                    _held = true;
                    return null;
                }
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(tcs);
                return tcs;
            }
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

        private static async Task WaitWithCancellationAsync(TaskCompletionSource<bool> tcs, CancellationToken ct)
        {
            using CancellationTokenRegistration reg = ct.Register(static (s, t) => ((TaskCompletionSource<bool>)s!).TrySetCanceled(t), tcs);
            _ = await tcs.Task.ConfigureAwait(false);
        }
    }
}
