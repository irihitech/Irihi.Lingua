using System.ComponentModel;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Subscription = Irihi.Lingua.StringObservers.Subscription;

namespace Irihi.Lingua;

/// <summary>
/// Combines a localized format-template observable, zero or more argument
/// sources and a manager's culture stream into a single observable string.
/// </summary>
/// <remarks>
/// <para>
/// This is the code-side counterpart of the XAML <c>FormatTranslate</c> markup
/// extension.  It behaves like a behavior subject: subscribing emits the
/// formatted result computed from the current values, and every subsequent
/// change re-emits a recomputed string.  A recompute is triggered by any of
/// the following events:
/// </para>
/// <list type="bullet">
///   <item>The format-template observable pushes a new template.</item>
///   <item>Any dynamic argument observable pushes a new value.</item>
///   <item>The owning manager's <see cref="ILinguaManager.CultureChanges"/>
///   pushes a new culture, even if the selected resource variant omits the
///   template key and does not push a new template.</item>
/// </list>
/// <para>
/// Formatting always uses <see cref="ILinguaManager.CurrentCulture"/> of the
/// owning manager, never the current thread culture, so that formatted values
/// stay consistent with the language selected through the manager.
/// </para>
/// <para>
/// Source subscriptions are reference-counted: the sources are subscribed when
/// the first observer subscribes and unsubscribed when the last observer
/// disposes, so an unused combined observable does not keep itself alive via
/// long-lived manager observables.
/// </para>
/// <para>
/// Notifications are serialized and delivered outside the state gate. Updates
/// and initial values queued during delivery follow the current notification.
/// </para>
/// </remarks>
public sealed class LinguaFormatObservable : IObservable<string?>
{
    private readonly ILinguaManager _manager;
    private readonly IObservable<string?> _format;
    private readonly object?[] _currentArgs;
    private readonly (Func<IObserver<object?>, IDisposable> Subscribe, int Index)[] _sourceArgs;
    private readonly (PropertyChange Change, int Index)[] _propertyArgs;
    private readonly (Func<object?> Read, int Index)[] _computedArgs;

    private readonly StringObservers _observers;
    private bool _attached;
    private bool _attaching;
    private string? _currentFormat;
    private string? _lastEmitted;
    private IDisposable? _formatSubscription;
    private IDisposable? _cultureSubscription;
    private IDisposable[] _argSubscriptions = [];
    private PropertyChangedEventHandler? _propertyHandler;

    /// <summary>
    /// Initializes the combined observable with pre-classified arguments.
    /// Constants sit in <paramref name="initialArgs"/> at their positions;
    /// observable, live-property and computed arguments are supplied separately
    /// with their argument indices.  Creation is internal — use a
    /// <see cref="LinguaFormatBuilder"/> chain ending in
    /// <see cref="LinguaFormatBuilder.Build"/>.
    /// </summary>
    internal LinguaFormatObservable(
        ILinguaManager manager,
        IObservable<string?> format,
        object?[] initialArgs,
        (Func<IObserver<object?>, IDisposable> Subscribe, int Index)[] sources,
        (PropertyChange Change, int Index)[] properties,
        (Func<object?> Read, int Index)[] computedArgs)
    {
        _observers = new StringObservers(Unsubscribe);
        _manager = manager;
        _format = format;
        _currentArgs = initialArgs;
        _sourceArgs = sources;
        _propertyArgs = properties;
        _computedArgs = computedArgs;
    }

    /// <summary>
    /// Subscribes an observer. The observer receives the result formatted from
    /// the current template, arguments and culture, then subsequent updates.
    /// </summary>
    /// <remarks>
    /// The initial value is delivered synchronously when no drain is active.
    /// During delivery (including reentrant subscriptions), it is queued in order.
    /// </remarks>
    public IDisposable Subscribe(IObserver<string?> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var subscription = _observers.Create(observer);
        Update(subscription, static (self, s) => self.SubscribeCore(s), subscription);
        return subscription;
    }

    private void SubscribeCore(Subscription subscription)
    {
        _observers.Add(subscription);
        if (!_attached)
        {
            // Initial callbacks populate the snapshot. Only the completed
            // snapshot is replayed to the subscribing observer.
            _attached = _attaching = true;
            try { Attach(); }
            catch
            {
                _observers.Remove(subscription);
                _attached = false;
                DetachSources();
                throw;
            }
            finally { _attaching = false; }
        }

        try
        {
            _lastEmitted = ComputeCore();
            _observers.Enqueue(_lastEmitted, subscription);
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    private void Attach()
    {
        _formatSubscription = _format.Subscribe(new FormatObserver(this));

        _argSubscriptions = new IDisposable[_sourceArgs.Length];
        for (var i = 0; i < _sourceArgs.Length; i++)
        {
            _argSubscriptions[i] = _sourceArgs[i].Subscribe(new ArgObserver(this, _sourceArgs[i].Index));
        }

        _cultureSubscription = _manager.CultureChanges.Subscribe(new CultureObserver(this));

        if (_propertyArgs.Length > 0 || _computedArgs.Length > 0)
        {
            // Wire events before reading snapshots so a concurrent change
            // cannot fall between the initial read and event registration.
            // The caller holds the gate; callbacks from another thread wait
            // until the initial value is queued.
            if (_propertyArgs.Length > 0)
            {
                _propertyHandler = OnPropertyChanged;
                foreach (var source in _propertyArgs.Select(p => p.Change.Source)
                             .Distinct<INotifyPropertyChanged>(ReferenceEqualityComparer.Instance))
                    source.PropertyChanged += _propertyHandler;
            }

            foreach (var (change, index) in _propertyArgs)
                _currentArgs[index] = change.Getter();
            foreach (var (read, index) in _computedArgs)
                _currentArgs[index] = read();
        }
    }

    // A getter, formatter or source may reenter before returning or throwing.
    // Only the outermost update may start delivery. Keep the original failure
    // while finishing any updates already queued by a nested call.
    private void Update<T>(T state, Action<LinguaFormatObservable, T> change, Subscription? subscribing = null)
    {
        var outermost = !Monitor.IsEntered(_observers);
        bool drain;
        ExceptionDispatchInfo? failure = null;
        lock (_observers)
        {
            try { change(this, state); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            drain = outermost && _observers.TryStartDrain();
        }

        if (drain)
        {
            try { _observers.Drain(subscribing, detachOnFailure: true); }
            catch when (failure != null) { /* Preserve the update failure. */ }
        }
        failure?.Throw();
    }

    private void OnFormatValue(string? value) => Update(value, static (self, format) =>
    {
        self._currentFormat = format;
        self.EnqueueIfChangedCore();
    });

    private void OnArgValue(int index, object? value) => Update((index, value), static (self, arg) =>
    {
        self._currentArgs[arg.index] = arg.value;
        self.EnqueueIfChangedCore();
    });

    private void OnCultureChanged() => Update(this, static (self, _) => self.EnqueueIfChangedCore());

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
        Update((sender, e.PropertyName), static (self, property) =>
        {
            var wildcard = string.IsNullOrEmpty(property.PropertyName);
            foreach (var (change, index) in self._propertyArgs)
            {
                if (ReferenceEquals(property.sender, change.Source) &&
                    (wildcard || property.PropertyName == change.PropertyName))
                    self._currentArgs[index] = change.Getter();
            }
            self.EnqueueIfChangedCore();
        });

    // The caller holds the lock through snapshot updates, computation and queuing.
    private void EnqueueIfChangedCore()
    {
        if (_attaching || _observers.Count == 0)
            return;

        var result = ComputeCore();
        // A culture switch can push both the culture and the template. Suppress
        // identical results, as well as argument updates that leave text unchanged.
        if (result == _lastEmitted)
            return;

        _lastEmitted = result;
        _observers.Enqueue(result);
    }

    /// <summary>
    /// Forces a refresh: re-reads every pull-based argument (live-property
    /// getters and computed getters), recomputes the formatted string with the
    /// manager's active culture, and notifies current subscribers even when
    /// the result is unchanged.
    /// </summary>
    /// <remarks>
    /// Observable arguments are push-only — <c>Refresh</c> does not (and
    /// cannot) re-read them; their values only arrive through their own
    /// notifications.  Constants are fixed at build time.  Calling
    /// <c>Refresh</c> while nobody is subscribed is safe: the snapshots are
    /// still refreshed and the next subscriber receives the up-to-date value.
    /// </remarks>
    public void Refresh() => Update(this, static (self, _) =>
    {
        foreach (var (change, index) in self._propertyArgs)
            self._currentArgs[index] = change.Getter();
        foreach (var (read, index) in self._computedArgs)
            self._currentArgs[index] = read();

        self._lastEmitted = self.ComputeCore();
        self._observers.Enqueue(self._lastEmitted);
    });

    private string ComputeCore()
    {
        var format = _currentFormat;
        if (string.IsNullOrEmpty(format))
            return string.Empty;

        try
        {
            return string.Format(_manager.CurrentCulture, format, _currentArgs);
        }
        catch (FormatException)
        {
            // Malformed template — surface the raw template instead of
            // throwing inside the observer pipeline.
            return format;
        }
    }

    private void Unsubscribe(Subscription subscription) => Update(subscription, static (self, s) =>
    {
        self._observers.Remove(s);
        if (self._observers.Count != 0 || !self._attached)
            return;

        self._attached = false;
        self.DetachSources();
    });

    /// <summary>Disposes every source subscription and unwires event handlers.</summary>
    private void DetachSources()
    {
        _formatSubscription?.Dispose();
        _formatSubscription = null;
        _cultureSubscription?.Dispose();
        _cultureSubscription = null;
        foreach (var subscription in _argSubscriptions)
            subscription?.Dispose();
        _argSubscriptions = [];

        if (_propertyHandler is not null)
        {
            foreach (var source in _propertyArgs.Select(p => p.Change.Source)
                         .Distinct<INotifyPropertyChanged>(ReferenceEqualityComparer.Instance))
                source.PropertyChanged -= _propertyHandler;
            _propertyHandler = null;
        }
    }

    private sealed class FormatObserver(LinguaFormatObservable parent) : IObserver<string?>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(string? value) => parent.OnFormatValue(value);
    }

    private sealed class ArgObserver(LinguaFormatObservable parent, int argIndex) : IObserver<object?>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(object? value) => parent.OnArgValue(argIndex, value);
    }

    private sealed class CultureObserver(LinguaFormatObservable parent) : IObserver<CultureInfo>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(CultureInfo value) => parent.OnCultureChanged();
    }
}
