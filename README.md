<div align="center">
  <img src="brand/Kitecue.png" width="88" alt="">
  <h1>Kitecue</h1>
  <p><strong>Speak a task. Watch it happen on Windows.</strong></p>
  <p>Local speech recognition · Hands-free follow-ups · Silent on-screen replies</p>
  <p><a href="https://github.com/Pratham2511/Kitecue/releases/download/v0.5.1/Kitecue-0.5.1-win-x64.zip"><strong>Previous stable release · 0.5.1</strong></a> &nbsp; · &nbsp; <a href="https://github.com/Pratham2511/Kitecue/releases/tag/v0.5.1">Release notes and checksum</a> &nbsp; · &nbsp; <a href="#build-from-source">Build from source</a></p>
  <img src="docs/working-example.png" width="458" alt="Example overlay showing an active microphone and a task in progress">
</div>

## New in 0.6.1

Under **Settings → Voice → Pause before acting**, choose 0.9, 1.4 (default) or 2.2 seconds. In hands-free mode, brief pauses allow local decoding to start early. Only a final transcript reaches the planner. Speaking again during the pause invalidates the draft. For precise control, select push-to-talk and hold the hotkey until you finish. The audio buffer allows up to about a minute per turn.

Windows accessibility reads have a time budget. Large trees may be partial, and timed-out scans invalidate old controls. Drag gestures now use intermediate positions, check focus and release on interruption. Confirm the result in the target app.

For a numeric chart choose **Edit data** to change rows, paste two columns or load CSV/TSV. Manual edits stay out of automatic chart context for the model. If the data contains negatives or has no positive total, a pie or doughnut switches to bars.


### Graphical answers

Ask a tool-capable model for a chart using the numbers you say, type, or show in a window it can inspect. For example, “Compare 34 orders on Monday, 51 on Tuesday and 28 on Wednesday, then pin a note with the busiest day.” Ask for a new chart type or a revision in your next turn. The chart window offers **Copy** and **Save PNG** at 2000 × 1240. Use **… → Chart** to reopen the latest figure or view a labeled example if none exists.

Kitecue supports pie, doughnut, line and bar charts, flowcharts, hub-and-spoke diagrams and custom node networks with arrows. It accepts up to 12 labels or eight sequential flow steps. Check figures against the source. A model can misread numbers, and a diagram is only as accurate as its input.

The model can combine tools to look up information in a window, generate a chart, display a note and continue working. Chart data is used as context for follow-up requests. To clear a pinned note, say “Clear note”. This preview uses local speech recognition, UI Automation and on-demand window images with compatible models. It does not stream video to an AI service.

### Desktop and voice

- **Replies** float separately from the control bar. Say “Make your text bigger”, “Set your text to 32”, “Move your text to the top right” or “Reset captions”. The **…** menu has size and placement buttons. Responses pass clicks through to the application. History keeps longer replies.
- **Scrolling** supports direct commands like “Scroll down”, “Scroll up 2 steps” and “Scroll right a little”. Use a connected tool-capable provider for requests like “Scroll down until you find pricing”. Some apps expose no scroll position to Windows.
- **Documents** can take full multiline output. Try “Open a new Notepad document and write a short production checklist”. The document tool checks for a single empty editor before writing and reads the text back.
- **Kdenlive drafts** require a saved project. Use **… → Kdenlive project…** to attach it, then use a connected tool-capable model in Auto or Do mode. Ask “Trim the timeline from 2 to 14 seconds, add a white title called Field notes from 0 to 3, and add a black title card called Take two from 4 to 6.” Follow up with “Change the title Field notes to orange.” Choose **Open draft** to review the latest copy. Use × to detach.

Edits run in order. Times refer to the timeline after each preceding edit. Each successful edit writes a new .kdenlive file next to the attached one. Changes in an open editor must be saved before attachment. Draft editing uses project timing and your instructions. It cannot infer the best shots from the footage. Keep your originals and check the result in Kdenlive. Locked tracks, keyframes, subtitles and some project structures can prevent editing.

<p align="center"><img src="docs/caption.png" alt="Floating text response" width="340"></p>

## What can I say?

| Try this | What to expect |
| --- | --- |
| “Can you hear me?” | A short text response in the overlay. |
| “Open Calculator” | A built-in Windows command. No AI key needed. |
| “What can I do in this window?” | A connected model can interpret available screen context. |
| “Actually, open Notepad” | Kitecue cancels the current objective and queues your correction. |

Kitecue listens across requests during an active session. It uses Silero VAD to detect speech and Whisper to transcribe it locally. For more complex tasks, a connected model can inspect desktop context and request actions through Windows UI Automation. Model tools and vision support vary. You can also type a request.

## Get started

**Windows x64 · 0.6.1 local preview · Portable and unsigned**

For the local preview, use the 0.6.1 ZIP from the artifacts folder. Compare its SHA-256 with the companion checksum using PowerShell.

```powershell
Get-FileHash .\Kitecue-0.6.1-win-x64.zip -Algorithm SHA256
```

Run **Kitecue.exe** from the extracted folder. Keep all DLLs and assets beside it. Quit any previous version from its tray menu first. This portable build is unsigned and includes its own .NET runtime.

## Hands-free mode

1. Select **… → Settings → Models** to check the provider and model. For ChatGPT the reasoning menu includes **Low**. Choose **Provider default** if a model rejects explicit effort. Existing sign-in data stays in the Windows account.
2. Under **Permissions & Agent**, select the apps you want to control. To avoid repeat approval for routine steps, choose **Allow routine desktop actions across applications for this session** and save. The grant ends on session stop, workstation lock, suspend or exit. Opening settings during a session stops it.
3. Press **Start session** once, or use **Ctrl + Alt + Space**. Look for **Mic on**. Say “Can you hear me?” and then “What time is it?” without pressing another button. Responses appear on the overlay. Drag the left edge to move it.
4. Try “Open Calculator” then “Calculate eighteen percent of four thousand seven hundred and fifty.” The second task needs a tool-capable AI model. Check the result yourself before trusting a workflow with important data.

| Control | What happens |
| --- | --- |
| “Wait” or pause button | Pause the active agent task. Say “Continue” or press Resume. |
| “Stop” or “Cancel” | Cancel pending work and keep listening. Already completed actions cannot always be reversed. |
| “Actually, …” | Cancel the old objective and queue your correction. |
| “Mute” or microphone button | Stop capture. Click the mic or press the talk hotkey to unmute. |
| “Stop session” or red square | End capture and cancel pending actions. |
| Ctrl + Alt + Backspace | Emergency stop. Ctrl + Alt + Esc is the fallback if the first shortcut is busy. |
| Keyboard icon | Type a request. |
| … | Settings, history, Auto, Ask, Show, Do and hide to tray. |

Hands-free mode is silent. The optional spoken reply setting applies to single-request input. Push-to-talk uses the talk hotkey. Speech decoding runs locally. Transcripts and relevant desktop observations may go to your selected provider. Screenshots need a verified vision capability. Available cloud providers are ChatGPT, OpenRouter and Amazon Bedrock Mantle.

<p align="center">
  <img src="docs/ready.png" width="420" alt="Start session control"><br>
  <img src="docs/reply-example.png" width="420" alt="Example text reply to a microphone check">
</p>

## Privacy and limits

Provider usage may count against your plan or cost money. Start with a disposable document and close sensitive windows. Scrolling, custom controls and multi-step editing can be unreliable. Read the [security policy](SECURITY.md) before reporting a sensitive issue.

Use a quiet environment. Nearby speech may be recognized as instructions. The microphone stays active until muted or stopped. Do not rely on speech as an instantaneous emergency stop. Use the red square or shortcut. If recognition is poor, select the right microphone and try Whisper Small under Settings. If a device disconnects, check it and restart the session when prompted.

Desktop control depends on accessible controls, the provider's tools and the current foreground window. Kitecue can refuse ambiguous targets. The app cannot bypass Windows elevation or a locked desktop. Verification checks observable effects and can miss a complex task's intended outcome. Review before sending, deleting or saving important work.

## Build from source

On Windows x64 with PowerShell 7, clone this repository and run the following in its root. The bootstrap script downloads a repository-local .NET 10 SDK. Fetching models downloads both quantized Whisper files. The default test script excludes live provider tests. For the full offline suite install Kdenlive with FFmpeg and FFprobe in its standard Windows location and enable an English Windows speech voice. FixtureGen creates synthetic test clips in the ignored .work directory. You can skip FixtureGen and the test command if you only need to build the app.

```powershell
./scripts/bootstrap.ps1
./scripts/fetch-models.ps1 -IncludeSmallWhisper
./scripts/build.ps1
./.build/dotnet/dotnet.exe ./fixtures/Kitecue.FixtureGen/bin/Release/net10.0-windows/Kitecue.FixtureGen.dll
./scripts/test.ps1 -NoBuild
./scripts/package.ps1
```

The package is written to `artifacts/`. Packaging expects a fresh output directory. See the [architecture and offline checks](docs/Kitecue-0.5.0-architecture.md) for session behavior and how to run the scripted desktop tests.

## Help improve Kitecue

[Report a bug or suggest a feature](https://github.com/Pratham2511/Kitecue/issues/new/choose) · [Contributing](CONTRIBUTING.md) · [Code of conduct](CODE_OF_CONDUCT.md)

## License and credit

Kitecue is available under the [Apache License 2.0](LICENSE). If you redistribute it or a derivative, preserve applicable attribution in [NOTICE](NOTICE) and follow the license terms. A link back to [Kitecue](https://github.com/Pratham2511/Kitecue) in your credits is appreciated. Bundled dependencies and speech models have [their own terms](THIRD-PARTY-NOTICES.txt).
