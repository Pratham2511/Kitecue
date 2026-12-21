# Kitecue 0.5.x architecture

## Session lifetime

App.xaml.cs binds the tray, window, talk and emergency shortcuts. HandsFree.cs owns voice-session lifetime, the single command queue and cancellation. StartVoice starts only on a user gesture. Capture, detection, recognition and provider work have separate lifetimes. A session can receive more speech during a running turn. Mute disposes capture and unmute creates a fresh stream after prior teardown. A device-loss error stops the current work and permits up to two reconnect attempts. Lock, suspend, quit and session stop disarm input. The saved provider, model, account and device remain in place. Older settings read as silent hands-free on migration, then persist on Save.

## Speech path

WASAPI → 16 kHz mono → bounded channel of 128 packets → Silero VAD → channel of four utterances → local Whisper → dispatcher routing.

The session reuses a Whisper factory and VAD state machine. Short phrases have a reduced encoder context, padded and aligned to 64 positions. The pre-roll is 384 ms. Silence thresholds are 420, 560 or 680 ms according to voiced duration. The utterance cap is 24 seconds. An overrun aborts the affected session instead of sending clipped speech as a new command. Recognition commits finalized utterances. The overlay shows voice activity and transcription state while waiting for the completed text. Partial words are not sent to the planner. Long requests, background conversations and unusual names require extra care.

## Control and execution

The dispatcher serializes typed and spoken requests with a six-entry pending queue. Duplicate immediate repeated transcripts are suppressed. Local interruption phrases bypass network inference. Pause preserves the agent's task, cancel invalidates work, and a correction replaces pending objectives. Session end cancels the token and revokes the current grant. Incoming speech gates new mutating tool calls and text input steps until the local transcript is routed. A Windows action already delivered cannot be recalled.

DesktopSession routes simple local commands and provider requests. DesktopAgentOrchestrator sequences observation, provider response, policy check, execution, re-observation and verification. UI Automation runs on its own MTA worker. The physical overlay geometry is cached as an immutable snapshot and refreshed on window events. Worker calls use snapshot values and native bounds without accessing WPF controls. UI operations use the window dispatcher. A stale turn cannot replace the current overlay progress. The local waveform is driven by measured microphone levels.

## Verification and limits

A model's finish flag cannot prove an action. Do mode needs an executed step and action evidence. Text uses readback, minimize and maximize use window flags, and actions without a direct postcondition can use verify_action with a newly observed string. These checks cover observable changes and cannot prove every multi-step human objective. Some custom controls expose insufficient metadata. There is no claim of general OCR or guaranteed parity with other products.

The provider supports ChatGPT effort selection on the Responses payload. Tool support and desktop verification are distinct. A tool probe labels compatible desktop control as supported. Vision requires a positive check. OpenRouter and Mantle retain their respective integrations. Session-wide routine access is process-local and reset on Stop. The policy still checks sensitive actions and private fields. Avoid operating high-stakes workflows unattended.

## Reproduction

Run scripts/test.ps1 from the source folder. Build scripts use the repository-local SDK. Run scripts/package.ps1 with a fresh version output path. The self-contained executable accepts the following offline switches. Each --out should point to a separate disposable evidence folder.

- --selftest overlay tests the overlay, single-turn audio replay, stop and local typed input. Example screenshots use sample task text.
- --selftest hands-free synthesizes five English phrases repeated four times, injects silence and low-amplitude noise, and simulates a device disconnect. No cloud calls or physical microphone.
- --selftest session uses a scripted provider and Windows UI Automation on a disposable WPF window. App launch, unrestricted input and other-window observations are blocked. The two labeled controls stand in for the project and profile paths. They are not tests of actual Kdenlive projects or a GitHub account.
