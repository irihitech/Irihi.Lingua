using System.Runtime.ExceptionServices;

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
    // This gate protects state only. Never call upstream or downstream code
    // while holding it: either one can reenter the container.
    private readonly object _gate = new();
    private readonly Queue<(ObserverSubscription[] Observers, string? Value, Exception? Error)> _notifications = new();
    private IObservable<string?> _source;
    private ObserverSubscription[] _observers = [];
    private SourceObserver? _active;
    private bool _hasValue;
    private string? _value;
    private bool _notifying;

    /// <summary>Creates a container with the initially selected source.</summary>
    /// <exception cref="ArgumentNullException">The source is null.</exception>
    public LinguaSwitchObservable(IObservable<string?> source)
    {
        ArgumentNullException.ThrowIfNull(source);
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
        get { lock (_gate) return _source; }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            IDisposable? previous;
            lock (_gate)
            {
                if (ReferenceEquals(_source, value) && (_active is not null || _observers.Length == 0))
                    return;

                _source = value;
                previous = DetachCore();
            }

            previous?.Dispose();
            // Disposal can reenter and select another source. Attach only the
            // current selection, and only if nobody has already attached it.
            AttachCurrent();
            DrainNotifications();
        }
    }

    /// <summary>
    /// Subscribes to the selected string stream, replaying its latest value if available.
    /// Dispose the returned subscription to stop receiving updates.
    /// </summary>
    public IDisposable Subscribe(IObserver<string?> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var subscription = new ObserverSubscription(this, observer);
        (SourceObserver Active, IObservable<string?> Source)? attachment;
        lock (_gate)
        {
            subscription.WaitingForAttachment = _active is not { Initializing: false };
            _observers = [.. _observers, subscription];
            // During attachment, the final priming broadcast includes this
            // subscriber. Replaying here would deliver the initial value twice.
            if (!subscription.WaitingForAttachment && _hasValue)
                _notifications.Enqueue(([subscription], _value, null));
            attachment = BeginAttachmentCore();
        }
        try
        {
            Attach(attachment, subscription);
            DrainNotifications(subscription);
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
        return subscription;
    }

    private void AttachCurrent()
    {
        (SourceObserver Active, IObservable<string?> Source)? attachment;
        lock (_gate)
            attachment = BeginAttachmentCore();
        Attach(attachment);
    }

    private (SourceObserver Active, IObservable<string?> Source)? BeginAttachmentCore()
    {
        if (_active is not null || _observers.Length == 0)
            return null;

        _active = new SourceObserver(this);
        return (_active, _source);
    }

    private void Attach((SourceObserver Active, IObservable<string?> Source)? attachment,
        ObserverSubscription? initiator = null)
    {
        if (attachment is not { } pending)
            return;

        var (active, source) = pending;
        IDisposable subscription;
        try
        {
            subscription = source.Subscribe(active);
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, active))
                {
                    DetachCore();
                    // Existing observers can retry a source switch. New observers
                    // must instead learn that their first attachment failed.
                    var waiting = _observers.Where(o => o.WaitingForAttachment && o != initiator).ToArray();
                    _observers = _observers.Where(o => !o.WaitingForAttachment).ToArray();
                    if (waiting.Length > 0)
                        _notifications.Enqueue((waiting, null, error));
                }
            }
            try
            {
                DrainNotifications();
            }
            catch
            {
                // Keep the upstream failure even if a downstream observer also throws.
            }
            throw;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_active, active))
            {
                active.Subscription = subscription;
                active.Initializing = false;
                foreach (var observer in _observers)
                    observer.WaitingForAttachment = false;
                if (_hasValue)
                    _notifications.Enqueue((_observers, _value, null));
                return;
            }
        }

        // The source was replaced or the last observer left before Subscribe
        // returned. Dispose its late handle without touching the new selection.
        subscription.Dispose();
    }

    private void OnValue(SourceObserver source, string? value)
    {
        lock (_gate)
        {
            // Unsubscribing cannot recall an already captured source callback.
            if (!ReferenceEquals(_active, source))
                return;

            _value = value;
            _hasValue = true;
            if (!source.Initializing)
                _notifications.Enqueue((_observers, value, null));
        }
        DrainNotifications();
    }

    private void DrainNotifications(ObserverSubscription? subscribing = null)
    {
        lock (_gate)
        {
            if (_notifying || _notifications.Count == 0)
                return;
            _notifying = true;
        }

        ExceptionDispatchInfo? failure = null;
        while (true)
        {
            (ObserverSubscription[] Observers, string? Value, Exception? Error) notification;
            lock (_gate)
            {
                if (!_notifications.TryDequeue(out notification))
                {
                    _notifying = false;
                    break;
                }
            }
            foreach (var observer in notification.Observers)
            {
                try
                {
                    if (notification.Error is { } error)
                        observer.OnAttachmentError(error);
                    else
                        observer.OnNext(notification.Value);
                }
                catch (Exception error)
                {
                    // The initiating caller already gets the attachment failure.
                    // Do not let an error handler or another subscriber's callback
                    // throw it back through a successful Subscribe.
                    if (notification.Error is null && (subscribing is null || ReferenceEquals(observer, subscribing)))
                        failure ??= ExceptionDispatchInfo.Capture(error);
                }
            }
        }
        failure?.Throw();
    }

    private void Unsubscribe(ObserverSubscription subscription)
    {
        IDisposable? previous = null;
        lock (_gate)
        {
            _observers = _observers.Where(o => !ReferenceEquals(o, subscription)).ToArray();
            if (_observers.Length == 0)
                previous = DetachCore();
        }
        previous?.Dispose();
    }

    // Invalidate before releasing the gate, then let the caller dispose outside it.
    private IDisposable? DetachCore()
    {
        var subscription = _active?.Subscription;
        if (_active is not null)
            _active.Subscription = null;
        _active = null;
        _hasValue = false;
        _value = null;
        return subscription;
    }

    private sealed class SourceObserver(LinguaSwitchObservable parent) : IObserver<string?>
    {
        // Accessed only while holding the parent's state gate.
        public IDisposable? Subscription { get; set; }
        public bool Initializing { get; set; } = true;

        public void OnNext(string? value) => parent.OnValue(this, value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    private sealed class ObserverSubscription(LinguaSwitchObservable parent, IObserver<string?> observer) : IDisposable
    {
        private int _disposed;

        // Accessed only while holding the parent's state gate.
        public bool WaitingForAttachment { get; set; }

        public void OnNext(string? value)
        {
            if (Volatile.Read(ref _disposed) == 0)
                observer.OnNext(value);
        }

        public void OnAttachmentError(Exception error)
        {
            // The parent already removed this registration. A concurrent Dispose
            // can still suppress delivery of the terminal notification.
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                observer.OnError(error);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                parent.Unsubscribe(this);
        }
    }
}
