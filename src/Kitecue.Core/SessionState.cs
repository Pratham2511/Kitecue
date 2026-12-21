namespace Kitecue.Core;

public enum AssistantState
{
    Idle,
    Listening,
    Interpreting,
    Observing,
    Acting,
    Verifying,
    AwaitingUser,
    Paused,
    Reviewing,
    Finished,
    Failed,
    Cancelled
}

public enum MicSubstate
{
    Disarmed,
    Armed,
    Capturing,
    Muted,
    DeviceLost
}

public enum PlaybackSubstate
{
    Silent,
    Speaking,
    Flushing
}

public static class SessionConstraints
{
    public const string BlockExport = "block_export";
    public const string BlockClose = "block_close";
}

public sealed record VerifiedTarget(
    long SessionGeneration,
    long ObservationId,
    WindowIdentity Window,
    UiElementInfo Element,
    DateTimeOffset VerifiedAtUtc);

public sealed record TaskJournalEntry(
    DateTimeOffset TimestampUtc,
    TimeSpan MonotonicTimestamp,
    long Generation,
    long Revision,
    string EventKind,
    string Summary);

public sealed record SessionSnapshot(
    string SessionId,
    long Generation,
    string ActiveTaskId,
    long TaskRevision,
    long LastObservationId,
    long LastActionSequence,
    AssistantState State,
    MicSubstate Mic,
    PlaybackSubstate Playback,
    AssistantMode Mode,
    WindowIdentity? BoundWindow,
    VerifiedTarget? LastVerifiedTarget,
    IReadOnlySet<string> ActiveConstraints,
    string StatusMessage);

public sealed class SessionReducer
{
    private readonly object _gate = new();
    private readonly IClock _clock;
    private readonly HashSet<string> _constraints = new(StringComparer.Ordinal);
    private readonly List<TaskJournalEntry> _journal = new();
    private readonly int _maxJournalEntries;

    private long _generation = 1;
    private long _taskRevision = 1;
    private long _observationSeq;
    private long _actionSeq;
    private string _activeTaskId = "t1";
    private AssistantState _state = AssistantState.Idle;
    private MicSubstate _mic = MicSubstate.Disarmed;
    private PlaybackSubstate _playback = PlaybackSubstate.Silent;
    private AssistantMode _mode = AssistantMode.Show;
    private WindowIdentity? _boundWindow;
    private VerifiedTarget? _lastVerifiedTarget;
    private string _statusMessage = "Ready";

    public SessionReducer(IClock clock, string? sessionId = null, int maxJournalEntries = 500)
    {
        _clock = clock;
        SessionId = sessionId ?? Guid.NewGuid().ToString("N")[..12];
        _maxJournalEntries = maxJournalEntries;
    }

    public string SessionId { get; }

    public event Action<SessionSnapshot>? StateChanged;

    public SessionSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return BuildSnapshotUnlocked();
        }
    }

    public IReadOnlyList<TaskJournalEntry> GetJournal()
    {
        lock (_gate)
        {
            return _journal.ToList();
        }
    }

    public long NextObservationId()
    {
        lock (_gate)
        {
            return ++_observationSeq;
        }
    }

    public string NextActionId()
    {
        lock (_gate)
        {
            return $"a{++_actionSeq}";
        }
    }

    public SessionSnapshot Transition(AssistantState nextState, string message, AssistantMode? mode = null)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _state = nextState;
            _statusMessage = message;
            if (mode.HasValue) _mode = mode.Value;
            AppendJournalUnlocked("state", $"{nextState}: {message}");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public SessionSnapshot SetMic(MicSubstate mic, string? note = null)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _mic = mic;
            if (note is not null) AppendJournalUnlocked("mic", $"{mic}: {note}");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public SessionSnapshot SetPlayback(PlaybackSubstate playback)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _playback = playback;
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public SessionSnapshot BindWindow(WindowIdentity? window)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            if (_boundWindow is not null && window is not null && !_boundWindow.MatchesSameWindow(window))
            {
                _lastVerifiedTarget = null;
            }
            _boundWindow = window;
            AppendJournalUnlocked("window", window is null ? "Unbound window" : $"Bound '{window.Title}' ({window.ProcessName})");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public SessionSnapshot RecordVerifiedTarget(UiObservation observation, UiElementInfo element)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _lastVerifiedTarget = new VerifiedTarget(
                _generation,
                observation.ObservationId,
                observation.Window,
                element,
                _clock.UtcNow);
            AppendJournalUnlocked("target", $"Verified '{element.Name}' ({element.ElementId}) on obs {observation.ObservationId}");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public VerifiedTarget? ResolveAnaphoricTarget()
    {
        lock (_gate)
        {
            if (_lastVerifiedTarget is null) return null;
            if (_lastVerifiedTarget.SessionGeneration != _generation) return null;
            return _lastVerifiedTarget;
        }
    }

    public SessionSnapshot AddConstraint(string constraint)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _constraints.Add(constraint);
            AppendJournalUnlocked("constraint_add", constraint);
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public SessionSnapshot ReleaseConstraint(string constraint)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _constraints.Remove(constraint);
            AppendJournalUnlocked("constraint_release", constraint);
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    public bool HasConstraint(string constraint)
    {
        lock (_gate) return _constraints.Contains(constraint);
    }

    /// <summary>
    /// Advances task revision (e.g. user correction like "Wait, change the title").
    /// Preserves persistent constraints such as BlockExport.
    /// </summary>
    public SessionSnapshot AdvanceTaskRevision(string reason)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _taskRevision++;
            AppendJournalUnlocked("revision", $"rev={_taskRevision}: {reason}");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    /// <summary>
    /// Invalidates generation on stop/cancel/session-disarm.
    /// Persistent constraints survive provider reconnects and cancellations.
    /// </summary>
    public SessionSnapshot InvalidateGeneration(AssistantState targetState, string reason, bool disarmMic = false)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            _generation++;
            _taskRevision++;
            _activeTaskId = $"t{_generation}";
            _lastVerifiedTarget = null;
            _state = targetState;
            _statusMessage = reason;
            if (disarmMic) _mic = MicSubstate.Disarmed;
            AppendJournalUnlocked("stop_invalidate", $"gen={_generation} state={targetState}: {reason}");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    /// <summary>
    /// Simulates a provider reconnect: preserves all persistent constraints and journal.
    /// </summary>
    public SessionSnapshot RecordProviderReconnect(string providerId)
    {
        SessionSnapshot snap;
        lock (_gate)
        {
            AppendJournalUnlocked("reconnect", $"Reconnected {providerId}; constraints preserved ({_constraints.Count})");
            snap = BuildSnapshotUnlocked();
        }
        StateChanged?.Invoke(snap);
        return snap;
    }

    private void AppendJournalUnlocked(string kind, string summary)
    {
        _journal.Add(new TaskJournalEntry(_clock.UtcNow, _clock.MonotonicNow, _generation, _taskRevision, kind, summary));
        if (_journal.Count > _maxJournalEntries)
        {
            _journal.RemoveRange(0, _journal.Count - _maxJournalEntries);
        }
    }

    private SessionSnapshot BuildSnapshotUnlocked() => new(
        SessionId,
        _generation,
        _activeTaskId,
        _taskRevision,
        _observationSeq,
        _actionSeq,
        _state,
        _mic,
        _playback,
        _mode,
        _boundWindow,
        _lastVerifiedTarget,
        new HashSet<string>(_constraints, StringComparer.Ordinal),
        _statusMessage);
}
