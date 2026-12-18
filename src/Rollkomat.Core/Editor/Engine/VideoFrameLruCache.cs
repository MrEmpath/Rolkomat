namespace Rollkomat.Core.Editor.Engine;

/// <summary>
/// Thread-safe, byte-budgeted LRU cache storing decoded BGRA8888 video frames in RAM
/// according to <c>VideoEditorSettings.FrameCacheSizeMb</c> (64-2048 MB) so live color/geometry
/// scrubbing and looping re-composite instantaneously without re-decoding frames.
/// </summary>
public sealed class VideoFrameLruCache
{
    private readonly object _lock = new();
    private readonly Dictionary<FrameCacheKey, LinkedListNode<CacheEntry>> _map = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private long _maxBytes;
    private long _currentBytes;

    public readonly record struct FrameCacheKey(
        string MediaPath,
        long QuantizedFrameBucket,
        int TargetMaxWidth);

    private sealed record CacheEntry(FrameCacheKey Key, BgraVideoFrame Frame, long ByteSize);

    public VideoFrameLruCache(int maxSizeMb = 512)
    {
        SetMaxSizeMb(maxSizeMb);
    }

    public long CurrentBytes
    {
        get
        {
            lock (_lock)
            {
                return _currentBytes;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _map.Count;
            }
        }
    }

    /// <summary>
    /// Updates the maximum RAM cache budget (64-2048 MB) and immediately evicts oldest entries if over budget.
    /// </summary>
    public void SetMaxSizeMb(int maxSizeMb)
    {
        long clampedMb = Math.Clamp(maxSizeMb, 64, 2048);
        lock (_lock)
        {
            _maxBytes = clampedMb * 1024L * 1024L;
            TrimToBudgetLocked();
        }
    }

    /// <summary>
    /// Quantizes a source timestamp into ~40 ms buckets (25 fps resolution) so tiny floating-point deltas hit cache.
    /// </summary>
    public static long QuantizeTimestamp(double sourceTimestampSeconds, double projectFps = 30.0)
    {
        double safeFps = double.IsFinite(projectFps) && projectFps >= 10.0 ? Math.Min(projectFps, 60.0) : 30.0;
        double safeTs = double.IsFinite(sourceTimestampSeconds) && sourceTimestampSeconds > 0.0 ? sourceTimestampSeconds : 0.0;
        return (long)Math.Round(safeTs * safeFps);
    }

    public bool TryGet(FrameCacheKey key, out BgraVideoFrame? frame)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out LinkedListNode<CacheEntry>? node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                frame = node.Value.Frame;
                return true;
            }
        }

        frame = null;
        return false;
    }

    public void Put(FrameCacheKey key, BgraVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        long entryBytes = frame.Pixels.LongLength + 128;

        lock (_lock)
        {
            if (entryBytes > _maxBytes)
            {
                return;
            }

            if (_map.TryGetValue(key, out LinkedListNode<CacheEntry>? existing))
            {
                _currentBytes -= existing.Value.ByteSize;
                _lru.Remove(existing);
                _map.Remove(key);
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, frame, entryBytes));
            _lru.AddFirst(node);
            _map[key] = node;
            _currentBytes += entryBytes;

            TrimToBudgetLocked();
        }
    }

    /// <summary>
    /// Evicts cached frames belonging to a specific source or proxy path.
    /// </summary>
    public void InvalidatePath(string mediaPath)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
        {
            return;
        }

        lock (_lock)
        {
            LinkedListNode<CacheEntry>? current = _lru.First;
            while (current is not null)
            {
                LinkedListNode<CacheEntry>? next = current.Next;
                if (string.Equals(current.Value.Key.MediaPath, mediaPath, StringComparison.OrdinalIgnoreCase))
                {
                    _currentBytes -= current.Value.ByteSize;
                    _map.Remove(current.Value.Key);
                    _lru.Remove(current);
                }

                current = next;
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _map.Clear();
            _lru.Clear();
            _currentBytes = 0;
        }
    }

    private void TrimToBudgetLocked()
    {
        while (_currentBytes > _maxBytes && _lru.Last is { } oldest)
        {
            _currentBytes -= oldest.Value.ByteSize;
            _map.Remove(oldest.Value.Key);
            _lru.RemoveLast();
        }
    }
}
