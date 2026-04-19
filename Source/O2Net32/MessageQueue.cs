using System.Collections.Concurrent;

namespace O2Net32;

internal sealed class MessageQueue
{
    private readonly ConcurrentQueue<byte[]> _queue = new();
    private readonly int _capacity;
    private int _count;

    public MessageQueue(int capacity) => _capacity = capacity;

    public bool TryEnqueue(ReadOnlySpan<byte> data)
    {
        if (Interlocked.Increment(ref _count) > _capacity)
        {
            Interlocked.Decrement(ref _count);
            return false;
        }
        _queue.Enqueue(data.ToArray());
        return true;
    }

    public bool TryDequeue(out byte[]? packet)
    {
        if (_queue.TryDequeue(out packet))
        {
            Interlocked.Decrement(ref _count);
            return true;
        }
        return false;
    }

    public void Clear()
    {
        while (_queue.TryDequeue(out _))
            Interlocked.Decrement(ref _count);
    }
}
