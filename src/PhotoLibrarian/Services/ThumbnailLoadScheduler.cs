// Copyright (c) Duncan Lawler. All Rights Reserved.
using System.Diagnostics;

namespace PhotoLibrarian.Services;

/// <summary>
/// Coordinates viewport-driven thumbnail loading with trailing-edge coalescing, a bounded worker
/// pool, and immediate cancellation of in-flight loads that scroll out of the active viewport.
/// </summary>
internal sealed class ThumbnailLoadScheduler<TItem> where TItem : class
{
    private readonly Func<TItem, CancellationToken, Task> _loadItemAsync;
    private readonly Func<TItem, bool> _needsLoad;
    private readonly int _maxConcurrency;
    private readonly TimeSpan _coalesceInterval;
    private readonly object _gate = new();

    private readonly Queue<TItem> _pendingQueue = new();
    private readonly HashSet<TItem> _pendingSet = new();
    private readonly Dictionary<TItem, InFlightWork> _inFlight = new();
    private readonly List<Task> _activeWorkers = [];

    private IReadOnlyList<TItem> _latestViewport = Array.Empty<TItem>();
    private HashSet<TItem> _activeViewportSet = new();
    private CancellationToken _sessionToken;
    private long _lastApplyTimestamp;
    private long _viewportSequence;
    private long _appliedSequence;
    private bool _coalesceScheduled;
    private int _resetGeneration;

    public ThumbnailLoadScheduler(
        Func<TItem, CancellationToken, Task> loadItemAsync,
        Func<TItem, bool> needsLoad,
        int maxConcurrency = 6,
        TimeSpan? coalesceInterval = null)
    {
        ArgumentNullException.ThrowIfNull(loadItemAsync);
        ArgumentNullException.ThrowIfNull(needsLoad);
        if (maxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency));

        _loadItemAsync = loadItemAsync;
        _needsLoad = needsLoad;
        _maxConcurrency = maxConcurrency;
        _coalesceInterval = coalesceInterval ?? TimeSpan.FromMilliseconds(40);
    }

    /// <summary>
    /// Records the latest prioritized viewport items (visible center-out, then buffer) and either
    /// applies immediately or schedules a guaranteed trailing-edge apply.
    /// </summary>
    public void UpdateViewport(IReadOnlyList<TItem> prioritizedViewportItems, CancellationToken sessionToken)
    {
        ArgumentNullException.ThrowIfNull(prioritizedViewportItems);

        List<InFlightWork>? toCancel = null;
        TimeSpan delay = TimeSpan.Zero;
        int generation;

        lock (_gate)
        {
            _latestViewport = prioritizedViewportItems;
            _sessionToken = sessionToken;
            _viewportSequence++;
            generation = _resetGeneration;

            var elapsed = _lastApplyTimestamp == 0
                ? _coalesceInterval
                : Stopwatch.GetElapsedTime(_lastApplyTimestamp);

            // Apply immediately when idle, on initial non-empty viewport, or once the coalesce window elapsed.
            if (elapsed >= _coalesceInterval || _activeWorkers.Count == 0 || _activeViewportSet.Count == 0)
            {
                toCancel = ApplyLatestViewportLocked();
            }
            else if (!_coalesceScheduled)
            {
                _coalesceScheduled = true;
                delay = _coalesceInterval - elapsed;
                if (delay < TimeSpan.FromMilliseconds(1))
                    delay = TimeSpan.FromMilliseconds(1);
            }
        }

        CancelWorkItems(toCancel);

        if (delay > TimeSpan.Zero)
        {
            _ = FlushTrailingViewportAsync(delay, generation, sessionToken);
        }
    }

    /// <summary>
    /// Cancels all queued and in-flight work and clears viewport state without waiting.
    /// </summary>
    public void CancelAll()
    {
        List<InFlightWork>? toCancel;
        lock (_gate)
        {
            _resetGeneration++;
            _pendingQueue.Clear();
            _pendingSet.Clear();
            _latestViewport = Array.Empty<TItem>();
            _activeViewportSet = new HashSet<TItem>();
            _coalesceScheduled = false;
            _lastApplyTimestamp = 0;
            toCancel = CaptureAllInFlightLocked();
        }

        CancelWorkItems(toCancel);
    }

    /// <summary>
    /// Cancels all queued and in-flight work and waits for active workers to exit.
    /// </summary>
    public async Task ResetAsync()
    {
        List<InFlightWork>? toCancel;
        Task[] workers;
        lock (_gate)
        {
            _resetGeneration++;
            _pendingQueue.Clear();
            _pendingSet.Clear();
            _latestViewport = Array.Empty<TItem>();
            _activeViewportSet = new HashSet<TItem>();
            _coalesceScheduled = false;
            _lastApplyTimestamp = 0;
            toCancel = CaptureAllInFlightLocked();
            workers = _activeWorkers.ToArray();
        }

        CancelWorkItems(toCancel);

        if (workers.Length > 0)
        {
            try
            {
                await Task.WhenAll(workers);
            }
            catch (OperationCanceledException)
            {
                // Expected when resetting between folder/filter loads.
            }
        }
    }

    /// <summary>Snapshot of items currently in the active viewport (for LRU eviction protection).</summary>
    public HashSet<TItem> GetActiveViewportSnapshot()
    {
        lock (_gate)
        {
            return new HashSet<TItem>(_activeViewportSet);
        }
    }

    private async Task FlushTrailingViewportAsync(TimeSpan delay, int generation, CancellationToken sessionToken)
    {
        try
        {
            await Task.Delay(delay, sessionToken);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (_resetGeneration == generation)
                    _coalesceScheduled = false;
            }
            return;
        }

        List<InFlightWork>? toCancel = null;
        lock (_gate)
        {
            if (_resetGeneration != generation)
                return;

            _coalesceScheduled = false;
            if (_appliedSequence != _viewportSequence && !_sessionToken.IsCancellationRequested)
            {
                toCancel = ApplyLatestViewportLocked();
            }
        }

        CancelWorkItems(toCancel);
    }

    private List<InFlightWork>? ApplyLatestViewportLocked()
    {
        _appliedSequence = _viewportSequence;
        _lastApplyTimestamp = Stopwatch.GetTimestamp();

        if (_sessionToken.IsCancellationRequested)
        {
            _pendingQueue.Clear();
            _pendingSet.Clear();
            _activeViewportSet = new HashSet<TItem>();
            return CaptureAllInFlightLocked();
        }

        var nextViewportSet = new HashSet<TItem>(_latestViewport.Count);
        foreach (var item in _latestViewport)
            nextViewportSet.Add(item);
        _activeViewportSet = nextViewportSet;

        List<InFlightWork>? toCancel = null;
        foreach (var pair in _inFlight)
        {
            if (!nextViewportSet.Contains(pair.Key) && pair.Value.TryRetainForCancel())
            {
                toCancel ??= [];
                toCancel.Add(pair.Value);
            }
        }

        _pendingQueue.Clear();
        _pendingSet.Clear();
        foreach (var item in _latestViewport)
        {
            if (_inFlight.ContainsKey(item) || !_needsLoad(item))
                continue;
            if (_pendingSet.Add(item))
                _pendingQueue.Enqueue(item);
        }

        StartWorkersLocked();
        return toCancel;
    }

    private List<InFlightWork>? CaptureAllInFlightLocked()
    {
        List<InFlightWork>? toCancel = null;
        foreach (var work in _inFlight.Values)
        {
            if (work.TryRetainForCancel())
            {
                toCancel ??= [];
                toCancel.Add(work);
            }
        }
        return toCancel;
    }

    private void StartWorkersLocked()
    {
        // Prune finished worker tasks before checking capacity.
        for (var i = _activeWorkers.Count - 1; i >= 0; i--)
        {
            if (_activeWorkers[i].IsCompleted)
                _activeWorkers.RemoveAt(i);
        }

        var needed = Math.Min(_maxConcurrency - _activeWorkers.Count, _pendingQueue.Count);
        var sessionToken = _sessionToken;
        for (var i = 0; i < needed; i++)
        {
            var worker = Task.Run(() => WorkerLoopAsync(sessionToken));
            _activeWorkers.Add(worker);
        }
    }

    private async Task WorkerLoopAsync(CancellationToken sessionToken)
    {
        while (true)
        {
            TItem? item = null;
            InFlightWork? work = null;

            lock (_gate)
            {
                if (sessionToken.IsCancellationRequested)
                    return;

                while (_pendingQueue.Count > 0)
                {
                    var candidate = _pendingQueue.Dequeue();
                    _pendingSet.Remove(candidate);
                    if (_inFlight.ContainsKey(candidate) || !_needsLoad(candidate))
                        continue;

                    item = candidate;
                    work = new InFlightWork(CancellationTokenSource.CreateLinkedTokenSource(sessionToken));
                    _inFlight[item] = work;
                    break;
                }

                if (item is null)
                    return;
            }

            try
            {
                await _loadItemAsync(item, work!.Cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Expected on scroll-away or folder switch.
            }
            finally
            {
                lock (_gate)
                {
                    if (_inFlight.TryGetValue(item, out var existing) && ReferenceEquals(existing, work))
                        _inFlight.Remove(item);
                }
                work!.Release();
            }
        }
    }

    private static void CancelWorkItems(List<InFlightWork>? toCancel)
    {
        if (toCancel is null) return;
        foreach (var work in toCancel)
        {
            try
            {
                work.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Reference counting prevents disposal during cancel; guard defensively.
            }
            finally
            {
                work.Release();
            }
        }
    }

    /// <summary>
    /// Ref-counted wrapper around a per-item CancellationTokenSource so Cancel() can safely run
    /// outside the scheduler lock without racing against worker Dispose().
    /// </summary>
    private sealed class InFlightWork(CancellationTokenSource cts)
    {
        private int _refCount = 1;
        private int _cancelRequested;
        public CancellationTokenSource Cts { get; } = cts;

        public bool TryRetainForCancel()
        {
            if (Interlocked.Exchange(ref _cancelRequested, 1) != 0)
                return false;

            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0) return false;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return true;
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
                Cts.Dispose();
        }
    }
}

/// <summary>
/// Bounded O(1) LRU tracker for loaded grid thumbnails. Must be accessed on the UI thread.
/// </summary>
internal sealed class ThumbnailLruCache<TItem> where TItem : notnull
{
    private readonly int _capacity;
    private readonly LinkedList<TItem> _order = new();
    private readonly Dictionary<TItem, LinkedListNode<TItem>> _nodes = new();

    public ThumbnailLruCache(int capacity = 800)
    {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public int Count => _nodes.Count;

    public void Touch(TItem item)
    {
        if (_nodes.TryGetValue(item, out var existing))
        {
            if (!ReferenceEquals(existing, _order.First))
            {
                _order.Remove(existing);
                _order.AddFirst(existing);
            }
            return;
        }

        var node = _order.AddFirst(item);
        _nodes[item] = node;
    }

    public void Remove(TItem item)
    {
        if (_nodes.Remove(item, out var node))
            _order.Remove(node);
    }

    public void Clear()
    {
        _nodes.Clear();
        _order.Clear();
    }

    /// <summary>
    /// Evicts least-recently-used entries until Count &lt;= Capacity, never evicting protected items.
    /// </summary>
    public int EvictExcess(IReadOnlySet<TItem> protectedItems, Action<TItem> onEvict)
    {
        var evicted = 0;
        var cursor = _order.Last;
        while (_nodes.Count > _capacity && cursor is not null)
        {
            var previous = cursor.Previous;
            var candidate = cursor.Value;
            if (!protectedItems.Contains(candidate))
            {
                _order.Remove(cursor);
                _nodes.Remove(candidate);
                onEvict(candidate);
                evicted++;
            }
            cursor = previous;
        }
        return evicted;
    }
}
