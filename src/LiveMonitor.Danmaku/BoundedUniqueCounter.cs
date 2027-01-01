namespace LiveMonitor.Danmaku;

/// <summary>
/// 有界唯一项计数器：在容量上限内精确去重，超出上限时按 FIFO 驱逐最旧项并将计数结转到基数，
/// 兼顾长时间 7x24 运行的内存上限与累计拦截用户数单调不回退。
/// </summary>
internal sealed class BoundedUniqueCounter<T>
    where T : notnull
{
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly HashSet<T> _active;
    private readonly Queue<T> _order;
    private int _evictedBase;

    public BoundedUniqueCounter(int capacity, IEqualityComparer<T>? comparer = null)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _capacity = capacity;
        _active = new HashSet<T>(comparer);
        _order = new Queue<T>();
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _evictedBase + _active.Count;
            }
        }
    }

    public int TrackedCount
    {
        get
        {
            lock (_gate)
            {
                return _active.Count;
            }
        }
    }

    public bool TryAdd(T item, out int totalCount)
    {
        lock (_gate)
        {
            if (_active.Contains(item))
            {
                totalCount = _evictedBase + _active.Count;
                return false;
            }

            if (_active.Count >= _capacity)
            {
                var oldest = _order.Dequeue();
                _active.Remove(oldest);
                _evictedBase++;
            }

            _active.Add(item);
            _order.Enqueue(item);
            totalCount = _evictedBase + _active.Count;
            return true;
        }
    }
}
