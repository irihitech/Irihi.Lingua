using Subscription = Irihi.Lingua.StringObservers.Subscription;

namespace Irihi.Lingua;

/// <summary>
/// An observable string container whose source can be replaced as business state changes.
/// </summary>
/// <remarks>
/// <para>
/// Keep the container instance stable and assign <see cref="Source"/> to select a
/// localized string, a formatted string, or another <see cref="IObservable{T}"/>.
/// Only the selected source is observed. Changing the source unsubscribes the
/// previous one, so subsequent language changes follow the new selection.
/// </para>
/// <para>
/// Sources are subscribed when the first observer arrives and unsubscribed when
/// the last observer leaves. New observers receive the latest value of the active
/// source, including null. If a source emits several values before its subscription
/// is established, only the latest is published. Until a new source emits,
/// the container does not replay a value from the previous source.
/// </para>
/// <para>
/// Notifications are serialized, including reentrant updates. Like
/// <see cref="LinguaFormatObservable"/>, this container ignores upstream completion
/// and error notifications so it can still switch sources. If the upstream
/// <c>Subscribe</c> call itself throws, the initiating caller receives the exception.
/// Other observers waiting for their first attachment receive <c>OnError</c> and
/// are unsubscribed. It does not marshal to a UI thread.
/// </para>
/// </remarks>
public sealed class LinguaSwitchObservable : IObservable<string?>
{
    private readonly StringObservers _observers;
    private IObservable<string?> _source;
    private Connection? _active;

    // Registrations are appended. Only the suffix after the established
    // registrations is waiting for a first successful connection.
    private int _established;

    /// <summary>Creates a container with the initially selected source.</summary>
    /// <exception cref="ArgumentNullException">The source is null.</exception>
    public LinguaSwitchObservable(IObservable<string?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _observers = new StringObservers(Unsubscribe);
        _source = source;
    }

    /// <summary>Gets or replaces the observable selected by the business state.</summary>
    /// <remarks>
    /// Assigning the same source instance does nothing while it is attached.
    /// A synchronous source publishes its current value when its attachment completes.
    /// If subscribing throws, existing observers stay registered, the selected source
    /// remains set, and the exception propagates. Assigning it again retries the subscription.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The assigned source is null.</exception>
    public IObservable<string?> Source
    {
        get { lock (_observers) return _source; }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            IDisposable? previous;
            lock (_observers)
            {
                if (ReferenceEquals(_source, value) && (_active != null || _observers.Count == 0))
                    return;

                _source = value;
                previous = Detach();
            }

            // Dispose can itself select another source, so check again afterwards.
            previous?.Dispose();
            Connection? connection;
            lock (_observers)
                connection = BeginAttachment();
            if (connection != null)
                Attach(connection);
        }
    }

    /// <summary>
    /// Subscribes to the selected string stream, replaying its latest value if available.
    /// Dispose the returned subscription to stop receiving updates.
    /// </summary>
    public IDisposable Subscribe(IObserver<string?> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var subscription = _observers.Create(observer);
        Connection? connection;
        bool drain;
        lock (_observers)
        {
            _observers.Add(subscription);
            if (_active is { Handle: not null } active)
            {
                _established = _observers.Count;
                if (active.HasValue)
                    _observers.Enqueue(active.Value, subscription);
            }
            connection = BeginAttachment();
            drain = _observers.TryStartDrain();
        }

        try
        {
            if (connection != null)
                Attach(connection, subscription);
            if (drain)
                _observers.Drain(subscription);
            return subscription;
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    private Connection? BeginAttachment()
    {
        if (_active != null || _observers.Count == 0)
            return null;

        return _active = new Connection(this, _source);
    }

    private void Attach(Connection connection, Subscription? initiator = null)
    {
        IDisposable handle;
        bool drain;
        try
        {
            handle = connection.Source.Subscribe(connection);
        }
        catch (Exception error)
        {
            lock (_observers)
            {
                if (_active == connection)
                {
                    _active = null;
                    if (initiator != null)
                        _observers.Remove(initiator);
                    _observers.FailFrom(_established, error);
                }
                drain = _observers.TryStartDrain();
            }

            if (drain)
            {
                try { _observers.Drain(); }
                catch { /* Preserve the upstream error. */ }
            }
            throw;
        }

        bool stale;
        lock (_observers)
        {
            stale = _active != connection;
            if (!stale)
            {
                connection.Handle = handle;
                _established = _observers.Count;
                if (connection.HasValue)
                    _observers.Enqueue(connection.Value);
            }
            drain = _observers.TryStartDrain();
        }

        if (stale)
            handle.Dispose(); // A newer selection won during Subscribe.
        if (drain)
            _observers.Drain(initiator);
    }

    private void Unsubscribe(Subscription subscription)
    {
        IDisposable? previous = null;
        lock (_observers)
        {
            var index = _observers.Remove(subscription);
            if (index >= 0 && index < _established)
                _established--;
            if (_observers.Count == 0)
                previous = Detach();
        }
        previous?.Dispose();
    }

    private IDisposable? Detach()
    {
        var previous = _active?.Handle;
        _active = null;
        return previous;
    }

    private sealed class Connection(LinguaSwitchObservable owner, IObservable<string?> source) : IObserver<string?>
    {
        public IObservable<string?> Source { get; } = source;
        public IDisposable? Handle { get; set; }
        public bool HasValue { get; private set; }
        public string? Value { get; private set; }

        public void OnNext(string? value)
        {
            lock (owner._observers)
            {
                if (owner._active != this)
                    return;

                HasValue = true;
                Value = value;
                // Subscribe can push several times. Commit its last value once.
                if (Handle == null)
                    return;

                owner._observers.Enqueue(value);
                if (!owner._observers.TryStartDrain())
                    return;
            }
            owner._observers.Drain();
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
