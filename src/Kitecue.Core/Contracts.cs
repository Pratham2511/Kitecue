namespace Kitecue.Core;

public sealed record WindowIdentity(
    nint Hwnd,
    int ProcessId,
    DateTimeOffset ProcessStartTimeUtc,
    string ProcessName,
    string Title,
    RectD BoundsPx,
    bool IsForeground,
    bool IsMinimized,
    string? ActiveDocument = null,
    string? ActiveModalTitle = null,
    bool IsMaximized = false)
{
    public bool MatchesSameWindow(WindowIdentity other)
        => Hwnd == other.Hwnd
           && ProcessId == other.ProcessId
           && ProcessStartTimeUtc == other.ProcessStartTimeUtc;
}

public sealed record UiElementInfo(
    string ElementId,
    string ControlType,
    string Name,
    string AutomationId,
    RectD BoundsPx,
    bool IsEnabled,
    bool IsOffscreen,
    bool IsPassword,
    bool IsPrivate,
    string? Value,
    IReadOnlyList<string> SupportedPatterns,
    int Depth, double? ScrollY = null, double? ScrollX = null);

public sealed record UiObservation(
    long ObservationId,
    DateTimeOffset CapturedAtUtc,
    TimeSpan MonotonicTimestamp,
    WindowIdentity Window,
    IReadOnlyList<UiElementInfo> Elements,
    bool HasModalDialog,
    string? ModalTitle,
    CaptureGeometry? CaptureGeometry = null)
{
    public bool Partial { get; init; }
    public UiElementInfo? FindElement(string elementId)
        => Elements.FirstOrDefault(e => string.Equals(e.ElementId, elementId, StringComparison.Ordinal));
}

public sealed record AudioDeviceInfo(
    string DeviceId,
    string FriendlyName,
    bool IsDefault,
    int SampleRate,
    int Channels,
    int BitsPerSample);

public sealed record AudioMetrics(
    double RmsDb,
    double PeakLinear,
    int ClippedSamples,
    int DroppedFrames,
    double QueueAgeMs,
    bool IsSilent,
    bool IsClipping,
    bool IsLowVolume);

public sealed record SpeechTranscript(
    string RawText,
    string NormalizedText,
    bool IsFinal,
    double Confidence,
    TimeSpan StartMonotonic,
    TimeSpan EndMonotonic,
    string EngineName);

public interface IAudioSource : IAsyncDisposable
{
    AudioDeviceInfo? ActiveDevice { get; }
    bool IsCapturing { get; }
    event Action<ReadOnlyMemory<float>, int, TimeSpan>? Pcm16kMonoReady;
    event Action<AudioMetrics>? MetricsUpdated;
    event Action<string>? DeviceLost;
    Task StartAsync(string? deviceId, CancellationToken cancellationToken);
    Task StopAsync();
}

public interface IVad : IDisposable
{
    int FrameSizeSamples { get; }
    int SampleRate { get; }
    void Reset();
    float ProcessFrame(ReadOnlySpan<float> frame16k);
}

public interface IAsr : IAsyncDisposable
{
    string EngineId { get; }
    string ModelName { get; }
    bool IsReady { get; }
    Task<SpeechTranscript> TranscribeAsync(
        ReadOnlyMemory<float> samples16kMono,
        IReadOnlyList<string>? vocabularyBias,
        CancellationToken cancellationToken);
}

public interface ITts : IDisposable
{
    string ActiveVoice { get; }
    bool IsSpeaking { get; }
    IReadOnlyList<string> ListVoices();
    void SetVoice(string voiceName);
    Task SpeakAsync(string text, CancellationToken cancellationToken);
    void StopImmediately();
}

public interface IUiaBroker : IDisposable
{
    Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken cancellationToken);
    Task<UiObservation?> ObserveWindowAsync(WindowIdentity window, long observationId, CancellationToken cancellationToken);
    Task<bool> InvokeAsync(WindowIdentity window, UiElementInfo target, CancellationToken cancellationToken);
    Task<bool> FocusElementAsync(WindowIdentity window, UiElementInfo target, CancellationToken ct) => Task.FromResult(false);
    Task<bool> HasEditableFocusAsync(WindowIdentity window, UiElementInfo target, CancellationToken ct) => Task.FromResult(false);
    Task<bool> SetValueAsync(WindowIdentity window, UiElementInfo target, string value, CancellationToken cancellationToken);
    Task<bool> ToggleAsync(WindowIdentity window, UiElementInfo target, CancellationToken cancellationToken);
    Task<bool> SelectAsync(WindowIdentity window, UiElementInfo target, CancellationToken cancellationToken);
    Task<bool> ScrollAsync(WindowIdentity window, UiElementInfo target, int verticalAmount, CancellationToken cancellationToken);
    Task<string?> ReadElementValueOrNameAsync(WindowIdentity window, string automationIdOrName, CancellationToken cancellationToken);
    Task<bool> FocusWindowAsync(WindowIdentity window, CancellationToken cancellationToken);
    Task<bool> HitTestPointBelongsToWindowAsync(PointD screenPx, WindowIdentity window, CancellationToken cancellationToken);
    Task<bool> MinimizeWindowAsync(WindowIdentity window, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> MaximizeWindowAsync(WindowIdentity window, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> RestoreWindowAsync(WindowIdentity window, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> CloseWindowAsync(WindowIdentity window, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> SelectTextAsync(WindowIdentity window, UiElementInfo target, int startIndex, int length, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<string?> ReadDocumentTextAsync(WindowIdentity window, UiElementInfo? target, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
}

public sealed record CapturedImage(
    byte[] PngBytes,
    int Width,
    int Height,
    CaptureGeometry Geometry,
    bool IsBlackOrBlank,
    string Method);

public interface ICapture
{
    Task<CapturedImage?> CaptureWindowAsync(
        WindowIdentity window,
        IReadOnlyList<RectD>? maskRectsPx,
        CancellationToken cancellationToken);
    Task<CapturedImage?> CaptureMonitorAsync(MonitorInfo monitor, CancellationToken cancellationToken);
    Task<CapturedImage?> CaptureWindowResizedAsync(
        WindowIdentity window,
        IReadOnlyList<RectD>? maskRectsPx,
        RectD? cropRegionPx,
        int maxDimensionPx,
        CancellationToken cancellationToken) => CaptureWindowAsync(window, maskRectsPx, cancellationToken);
}

public interface IInput
{
    Task<bool> ClickAsync(PointD screenPx, CancellationToken cancellationToken);
    Task<bool> TypeTextAsync(string text, CancellationToken cancellationToken);
    Task<bool> SendHotkeyAsync(IReadOnlyList<ushort> virtualKeys, CancellationToken cancellationToken);
    void ReleaseAllOwnedInput();
    Task<bool> DoubleClickAsync(PointD screenPx, CancellationToken cancellationToken) => ClickAsync(screenPx, cancellationToken);
    Task<bool> RightClickAsync(PointD screenPx, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> DragAndDropAsync(PointD fromPx, PointD toPx, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<bool> HorizontalScrollAsync(PointD screenPx, int wheelDelta, CancellationToken ct) => Task.FromResult(false);
    Task<bool> MouseScrollAsync(PointD screenPx, int wheelDelta, CancellationToken cancellationToken) => Task.FromResult(false);
}

public sealed record InstalledApp(
    string DisplayName,
    string LaunchTarget,
    string SourceKind);

public interface IAppLauncher
{
    IReadOnlyList<InstalledApp> DiscoverApps();
    Task<WindowIdentity?> FocusOrLaunchAsync(
        string appQuery,
        IUiaBroker uia,
        CancellationToken cancellationToken);
}

public enum PointerSpeed
{
    Fast,
    Balanced,
    Deliberate
}

public interface IOverlayPresenter
{
    void ShowHighlight(RectD targetRectPx, string label, bool animatePointer, PointerSpeed speed);
    void PulseTarget(RectD targetRectPx, string label);
    void ClearAnnotations();
    IReadOnlyList<RectD> GetOverlayBoundsPx();
}

public interface ICredentialStore
{
    void SaveSecret(string keyName, string secret);
    string? ReadSecret(string keyName);
    bool DeleteSecret(string keyName);
    bool HasSecret(string keyName);
}

public sealed record ProviderModelInfo(
    string ModelId,
    string DisplayName,
    IReadOnlyList<string> InputModalities,
    IReadOnlyList<string> OutputModalities,
    IReadOnlyList<string> SupportedParameters,
    decimal? PromptPricePerMillion = null,
    decimal? CompletionPricePerMillion = null,
    IReadOnlyList<string>? SupportedReasoningEfforts = null);

public enum CapabilityStatus
{
    Unknown,
    Listed,
    VerifiedForRole,
    Unavailable,
    Expired
}

public enum ModelRole
{
    Chat,
    Planner,
    Vision,
    ScreenActions,
    SpeechInput,
    SpeechOutput,
    Media
}

public sealed record ProviderStreamEvent(
    string Kind, // "text", "tool_call", "usage", "error", "done"
    string? TextDelta = null,
    string? ToolCallId = null,
    string? ToolName = null,
    string? ToolArgumentsJson = null,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    decimal? EstimatedCostUsd = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? EffectiveModel = null,
    string? EffectiveRoute = null,
    int? CachedTokens = null);

public sealed record ProviderTurnRequest(
    string ModelId,
    string SystemPrompt,
    IReadOnlyList<ProviderMessage> Messages,
    IReadOnlyList<ProviderToolDefinition>? Tools = null,
    string? RouteOverride = null,
    bool RequireParameters = true,
    int MaxTokens = 1024,
    string? DataCollectionPolicy = null,
    string? ReasoningEffort = null);

public sealed record ProviderToolCallItem(
    string CallId,
    string Name,
    string ArgumentsJson);

public sealed record ProviderMessage(
    string Role,
    string Text,
    string? ToolCallId = null,
    string? ToolName = null,
    byte[]? ImagePngBytes = null,
    IReadOnlyList<ProviderToolCallItem>? ToolCalls = null);

public enum SessionPermissionMode
{
    ViewOnly,
    SelectedApps,
    AllowRoutineAcrossApps
}

public enum DesktopAgentState
{
    Ready,
    Listening,
    Transcribing,
    Thinking,
    LookingAtScreen,
    Working,
    Verifying,
    Paused,
    WaitingForUser,
    Done,
    Error
}

public sealed record ModelCapabilityProfile(
    string ProviderId,
    string ModelId,
    CapabilityStatus Chat,
    CapabilityStatus Streaming,
    CapabilityStatus StructuredOutput,
    CapabilityStatus Tools,
    CapabilityStatus MultiTurnTools,
    CapabilityStatus Vision,
    CapabilityStatus DesktopControl,
    string Summary,
    DateTimeOffset CheckedAtUtc = default)
{
    public bool CanChat => Chat == CapabilityStatus.VerifiedForRole;
    public bool CanUseVision => Vision == CapabilityStatus.VerifiedForRole;
    public bool CanUseTools => Tools == CapabilityStatus.VerifiedForRole && MultiTurnTools == CapabilityStatus.VerifiedForRole;
    public bool CanControlDesktop => DesktopControl == CapabilityStatus.VerifiedForRole;
}

public sealed record ProviderToolDefinition(
    string Name,
    string Description,
    string ParametersJsonSchema);

public sealed record CapabilityProbeResult(
    ModelRole Role,
    CapabilityStatus Status,
    string Message,
    double LatencyMs,
    string? EffectiveModel = null,
    string? EffectiveRoute = null);

public interface IModelProvider
{
    string ProviderId { get; }
    string DisplayName { get; }
    Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken cancellationToken);
    Task<CapabilityProbeResult> ProbeCapabilityAsync(string modelId, ModelRole role, CancellationToken cancellationToken);
    IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest request, CancellationToken cancellationToken);
}
