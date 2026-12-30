using System.Runtime.ExceptionServices;

namespace Irihi.Lingua;

// Each owner uses its own StringObservers as its state lock. Queue a snapshot
// and claim delivery while holding that lock. Call Drain only after releasing it.
internal sealed class StringObservers(Action<StringObservers.Subscription> unsubscribe)
{
    private readonly record struct Notification(Subscription[] Targets, string? Value, Exception? Error = null);

    private Subscription[] _items = [];
    private Notification _current;
    private Queue<Notification>? _pending;
    private bool _draining;

    public int Count => _items.Length;

    public Subscription Create(IObserver<string?> observer) => new(observer, unsubscribe);

    public void Add(Subscription subscription) => _items = [.. _items, subscription];

    public int Remove(Subscription subscription)
    {
        var index = Array.IndexOf(_items, subscription);
        if (index < 0)
            return index;

        var copy = _items.Length == 1 ? [] : new Subscription[_items.Length - 1];
        Array.Copy(_items, copy, index);
        Array.Copy(_items, index + 1, copy, index, copy.Length - index);
        _items = copy;
        return index;
    }

    public void Enqueue(string? value, Subscription? target = null)
    {
        if (_items.Length != 0)
            Enqueue(new Notification(target is null ? _items : [target], value));
    }

    public void FailFrom(int index, Exception error)
    {
        if (index == _items.Length)
            return;

        Enqueue(new Notification(_items[index..], null, error));
        _items = _items[..index];
    }

    // The common case needs just one slot. Only overlapping notifications
    // need a queue. A default Notification has no targets and marks an empty slot.
    private void Enqueue(Notification item)
    {
        if (_current.Targets is null)
            _current = item;
        else
            (_pending ??= new()).Enqueue(item);
    }

    public bool TryStartDrain()
    {
        if (_draining || _current.Targets is null)
            return false;

        _draining = true;
        return true;
    }

    public void Drain(Subscription? subscribing = null, bool detachOnFailure = false)
    {
        ExceptionDispatchInfo? failure = null;
        while (true)
        {
            var item = _current;
            foreach (var target in item.Targets)
            {
                try
                {
                    if (item.Error is null)
                        target.OnNext(item.Value);
                    else
                        target.OnError(item.Error);
                }
                catch (Exception error)
                {
                    // Preserve the original attachment error. A replay must also
                    // be isolated from exceptions thrown by unrelated observers.
                    if (item.Error != null || (subscribing != null && target != subscribing))
                        continue;

                    failure ??= ExceptionDispatchInfo.Capture(error);
                    if (detachOnFailure && subscribing != null)
                    {
                        try { subscribing.Dispose(); }
                        catch { /* Preserve the callback failure. */ }
                    }
                }
            }

            lock (this)
            {
                if (_pending != null && _pending.TryDequeue(out _current))
                    continue;

                _current = default;
                _draining = false;
                break;
            }
        }
        failure?.Throw();
    }

    internal sealed class Subscription(IObserver<string?> observer, Action<Subscription> remove) : IDisposable
    {
        private int _disposed;

        public void OnNext(string? value)
        {
            if (Volatile.Read(ref _disposed) == 0)
                observer.OnNext(value);
        }

        public void OnError(Exception error)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                observer.OnError(error);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                remove(this);
        }
    }
}
