using Kitecue.Audio;
using Kitecue.Core;

namespace Kitecue.App;

internal enum SpeechIntent { Request, Pause, Cancel, End, Resume, Mute, Correction }

internal static class UtteranceRouter
{
    public static SpeechIntent Classify(string text)
    {
        var q = LocalIntentParser.Normalize(text.Replace('’', '\''));
        if (q.StartsWith("please ")) q = q[7..];
        if (q is "end session" or "stop session" or "stop listening" or "end the session") return SpeechIntent.End;
        if (q is "mute" or "mute the mic" or "turn off the mic" or "mute microphone" or "mute mic" or "mute yourself") return SpeechIntent.Mute;
        if (q is "continue" or "resume" or "go ahead" or "keep going" or "continue from where you stopped") return SpeechIntent.Resume;
        if (q is "abort" or "stop" or "cancel" or "never mind" or "nevermind" or "leave it" or "stop it" ||
            q.StartsWith("stop ") || q.StartsWith("cancel ") || q.StartsWith("dont ") ||
            q.StartsWith("do not ") || q.StartsWith("wait dont ") || q.StartsWith("wait do not "))
            return SpeechIntent.Cancel;
        if (q is "pause" or "wait" or "hold on" or "pause it" || q.StartsWith("wait ") ||
            q.StartsWith("let me review") || q.StartsWith("hold on ")) return SpeechIntent.Pause;
        if (q.StartsWith("actually ") || q.StartsWith("instead ") || q.StartsWith("no ") || q.StartsWith("i meant "))
            return SpeechIntent.Correction;
        return SpeechIntent.Request;
    }
}

// The dispatcher is the only owner of the command queue. Capture and decoding run off it.
public partial class App
{
    private readonly Queue<(string Text,bool Spoken)> _pendingCommands = new();
    private bool _pumping, _holdQueue, _muted, _awaitingClarification;
    private string? _currentRequest;
    private CancellationTokenSource? _session;
    private CancellationTokenSource? _pushRelease;
    private Task _captureExit = Task.CompletedTask;
    private volatile ContinuousVoiceSession? _voice;
    private string _lastPhrase = "";
    private long _lastHeard;
    private long _uiEpoch;

    private void StartVoice(bool fromShortcut)
    {
        if (_session != null) { MuteVoice(); return; }
        if (_settingsWindow != null || _quitting) return;
        var settings = SettingsStore.Load();
        if (settings.ListeningMode != "ContinuousEchoGated")
        {
            if (_turn != null || _pumping) return;
            if (fromShortcut && settings.ListeningMode == "PushToTalk")
            {
                _pushRelease = new();
                _ = RunTurnAsync(release:_pushRelease.Token);
            }
            else _ = RunTurnAsync();
            return;
        }
        _muted = false;
        _lastPhrase = "";
        _tts?.StopImmediately();
        _controlStrip!.Show();
        _controlStrip.SetSession(true,false,"Starting");
        _session = new();
        _voice = new();
        _captureExit = CaptureLoopAsync(_captureExit, _session, _voice, settings);
    }

    private async Task CaptureLoopAsync(Task previous, CancellationTokenSource session, ContinuousVoiceSession voice, KitecueSettings settings)
    {
        var ct = session.Token;
        bool Current() => ReferenceEquals(session,_session) && !ct.IsCancellationRequested;
        void Post(Action action)
        {
            if (!ct.IsCancellationRequested && !Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => { if (Current()) action(); });
        }
        try
        {
            await previous;
            await Task.Run(async () =>
            {
                for (int i=0; ; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await using var mic = new WasapiAudioSource(new SystemClock());
                    try
                    {
                        await voice.RunAsync(mic, settings,
                            state => Post(() => _controlStrip?.SetSession(true,false,state)),
                            db => Post(() => _controlStrip?.Level(db)),
                            text => Dispatcher.InvokeAsync(() => { if (Current()) Route(text,true); },System.Windows.Threading.DispatcherPriority.Normal,ct).Task,
                            ct);
                        break;
                    }
                    catch (System.IO.IOException) when (i < 2 && !ct.IsCancellationRequested)
                    {
                        Post(() => { CancelWork("Audio interrupted. Reconnecting…"); _controlStrip?.SetSession(true,false,"Reconnecting"); });
                        await Task.Delay(850,ct);
                    }
                }
            },ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (Current())
            {
                EndVoice();
                CancelWork("Microphone stopped");
                _controlStrip?.Display("Check microphone",e.Message + " Choose a microphone in Settings, then start again.");
            }
        }
        finally { session.Dispose(); }
    }
    private void EndVoice()
    {
        var session = _session;
        _session = null;
        _voice = null;
        _muted = false;
        session?.Cancel();
        _controlStrip?.SetSession(false,false,"Off");
    }
    private void MuteVoice()
    {
        if (_muted) { StartVoice(false); return; }
        if (_session == null) return;
        EndVoice();
        _muted = true;
        _controlStrip?.SetSession(false,true,"Muted");
    }

    private void CancelWork(string feedback)
    {
        _uiEpoch++;
        _pendingCommands.Clear();
        _holdQueue = false;
        _turn?.Cancel();
        _agent?.Interruption.Stop(feedback,_input,_tts);
        _agent?.ClearPausedTask();
        _isAgentActing = false;
        _overlayManager?.ClearAnnotations();
        _controlStrip?.ResolveConfirmation(false);
        _controlStrip?.SetScreenSharing(false,"");
        _controlStrip?.SetAgentState(DesktopAgentState.Ready);
        _controlStrip?.Display("Stopped",feedback);
    }

    private void Route(string text,bool spoken)
    {
        if (_quitting || _settingsWindow != null) return;
        var normalized = LocalIntentParser.Normalize(text);
        if (normalized.Length == 0) return;
        if (ReplyStyle.Clean(text) is "clear note" or "remove the note" or "dismiss note")
        { _pinnedNote?.Dismiss(); return; }
        if (_controlStrip?.Replies.TryCommand(text) == true) return;
        text = System.Text.RegularExpressions.Regex.Replace(text,@"^(?:hey )?(?:kitecue|kite cue|kite cube)[, ]+","",System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (string.IsNullOrWhiteSpace(text) || TryTimelineCommand(text)) return;
        if(_selectingTimeline && UtteranceRouter.Classify(text)==SpeechIntent.Request)return;
        var kind = UtteranceRouter.Classify(text);
        if (spoken)
        {
            long now = Environment.TickCount64;
            if (kind == SpeechIntent.Request && normalized == _lastPhrase && now - _lastHeard < 1100) return;
            _lastPhrase = normalized;
            _lastHeard = now;
            _controlStrip?.Caption(text);
        }
        switch (kind)
        {
            case SpeechIntent.End: StopTurn("Session ended"); return;
            case SpeechIntent.Mute: MuteVoice(); return;
            case SpeechIntent.Cancel: CancelWork("Cancelled. No more steps will run."); return;
            case SpeechIntent.Pause: PauseTurn("Paused by you."); return;
            case SpeechIntent.Resume:
                if (!_holdQueue && _agent?.HasPausedTask != true) { _controlStrip?.Display("Ready","Nothing is paused."); return; }
                _holdQueue = false;
                var later = _pendingCommands.ToArray();
                _pendingCommands.Clear();
                _pendingCommands.Enqueue(("Continue",spoken));
                foreach (var item in later) _pendingCommands.Enqueue(item);
                _ = PumpAsync();
                return;
            case SpeechIntent.Correction:
                string? context = _currentRequest;
                CancelWork("Changing course…");
                if (context is not null) _agentMemory?.AddTurn("assistant","Cancelled request, for context only: "+context);
                break;
        }
        if (_holdQueue)
        {
            _pendingCommands.Clear();
            _holdQueue = false;
            if (_agent?.HasPausedTask == true && _awaitingClarification)
                text = "Continue from " + text;
            else _agent?.ClearPausedTask();
        }
        if (_pendingCommands.Count >= 6) { CancelWork("Too many pending commands. Please repeat the next step."); return; }
        _pendingCommands.Enqueue((text,spoken));
        if (_pumping || _turn != null) _controlStrip?.Caption($"Next · {text}");
        _ = PumpAsync();
    }
    private async Task PumpAsync()
    {
        if (_pumping || _turn != null) return;
        _pumping = true;
        try
        {
            while (!_holdQueue && _pendingCommands.TryDequeue(out var next))
            {
                _currentRequest = next.Text;
                if (next.Text == "Continue" && _agent?.HasPausedTask != true)
                {
                    _pendingCommands.Clear();
                    _controlStrip?.Display("Ready","There is no paused action to continue.");
                    break;
                }
                try
                {
                    await RunTurnAsync(next.Text, handsFree: next.Spoken);
                }
                catch
                {
                    // A failed task must never abort the command pump or end the active voice session.
                }
                _currentRequest = null;
            }
        }
        finally { _pumping = false; }
    }
}
