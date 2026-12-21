namespace Synth.Core;

public enum RecordingPhase
{
    Idle,
    Preparing,
    Listening,
    Transcribing,
    Processing,
    Completed,
    Cancelled,
    Error
}

public enum RecordingTriggerMode
{
    None,
    TapToggle,
    PushToTalk,
    Manual
}

/// <summary>
/// Shared state machine governing voice recording and visual context privacy
/// across dictation, voice-only AI queries, active-window capture, and region screenshots.
/// </summary>
public sealed class RecordingStateMachine
{
    private readonly object _gate = new();

    public RecordingPhase Phase { get; private set; } = RecordingPhase.Idle;
    public ShortcutAction? ActiveAction { get; private set; }
    public RecordingTriggerMode TriggerMode { get; private set; } = RecordingTriggerMode.None;
    public bool IncludeImage { get; private set; }
    public bool FinishRequested { get; private set; }
    public long StartedAtMs { get; private set; }
    public string? ErrorMessage { get; private set; }

    public bool IsIdle => Phase is RecordingPhase.Idle or RecordingPhase.Completed or RecordingPhase.Cancelled or RecordingPhase.Error;
    public bool IsActive => !IsIdle;
    public bool IsRecording => Phase is RecordingPhase.Preparing or RecordingPhase.Listening;
    public bool IsHandsFree => TriggerMode == RecordingTriggerMode.TapToggle;

    public bool TryBegin(ShortcutAction action, bool includeImage, RecordingTriggerMode mode, long nowMs = 0)
    {
        lock (_gate)
        {
            if (!IsIdle) return false;
            Phase = RecordingPhase.Preparing;
            ActiveAction = action;
            IncludeImage = includeImage;
            TriggerMode = mode;
            FinishRequested = false;
            StartedAtMs = nowMs;
            ErrorMessage = null;
            return true;
        }
    }

    public bool TryMarkListening()
    {
        lock (_gate)
        {
            if (Phase != RecordingPhase.Preparing) return false;
            Phase = RecordingPhase.Listening;
            return true;
        }
    }

    public bool PromoteToHold()
    {
        lock (_gate)
        {
            if (!IsRecording) return false;
            TriggerMode = RecordingTriggerMode.PushToTalk;
            return true;
        }
    }

    public bool ClassifyRelease(long elapsedMs, int holdThresholdMs)
    {
        lock (_gate)
        {
            if (!IsRecording) return false;
            if (TriggerMode == RecordingTriggerMode.PushToTalk || elapsedMs >= holdThresholdMs)
            {
                TriggerMode = RecordingTriggerMode.PushToTalk;
                FinishRequested = true;
                return true; // finish recording on release
            }
            TriggerMode = RecordingTriggerMode.TapToggle;
            return false; // keep recording hands-free
        }
    }

    public bool TryRequestFinish()
    {
        lock (_gate)
        {
            if (!IsRecording) return false;
            FinishRequested = true;
            return true;
        }
    }

    public bool TryMarkTranscribing()
    {
        lock (_gate)
        {
            if (Phase is not (RecordingPhase.Preparing or RecordingPhase.Listening)) return false;
            Phase = RecordingPhase.Transcribing;
            return true;
        }
    }

    public bool TryMarkProcessing()
    {
        lock (_gate)
        {
            if (Phase is not (RecordingPhase.Preparing or RecordingPhase.Listening or RecordingPhase.Transcribing)) return false;
            Phase = RecordingPhase.Processing;
            return true;
        }
    }

    public void Complete()
    {
        lock (_gate)
        {
            Phase = RecordingPhase.Completed;
            ResetTransient();
        }
    }

    public bool Cancel()
    {
        lock (_gate)
        {
            if (IsIdle) return false;
            Phase = RecordingPhase.Cancelled;
            ResetTransient();
            return true;
        }
    }

    public void Fail(string message)
    {
        lock (_gate)
        {
            Phase = RecordingPhase.Error;
            ErrorMessage = message;
            ResetTransient();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            Phase = RecordingPhase.Idle;
            ErrorMessage = null;
            ResetTransient();
        }
    }

    private void ResetTransient()
    {
        ActiveAction = null;
        TriggerMode = RecordingTriggerMode.None;
        IncludeImage = false;
        FinishRequested = false;
        StartedAtMs = 0;
    }
}
