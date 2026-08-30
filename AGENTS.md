# Repository Guidelines

## Project overview

LingoCaption is a Windows 11 WPF application targeting .NET 10 and C# 14. It captures system playback through WASAPI loopback, sends 16 kHz/16-bit/mono PCM audio to Alibaba Cloud Model Studio Qwen LiveTranslate over WebSocket, and renders translated captions in a transparent always-on-top overlay.

This is a Windows-only application. Do not assume that build or runtime behavior can be validated on Linux or macOS.

## Repository layout

- `LingoCaption.sln`: solution entry point.
- `src/LingoCaption`: the WPF application.
- `Audio`: audio capture abstractions and the WASAPI implementation.
- `Translation`: speech translation abstractions and the Alibaba Cloud Model Studio implementation.
- `Services`: session orchestration and settings persistence.
- `Models`: settings, options, and subtitle data contracts.
- `MainWindow.xaml*`: configuration and session controls.
- `OverlayWindow.xaml*`: caption display and native window behavior.
- `tests/LingoCaption.Tests`: deterministic unit, protocol, reconnect, and WPF smoke tests.

Keep these boundaries intact. New translation providers should implement `ISpeechTranslationService`; new capture backends should implement `IAudioCaptureService`. Coordinate them through `TranslationSessionController` instead of coupling providers directly to the UI.

## Common commands

Run commands from the repository root in PowerShell.

```powershell
dotnet restore .\LingoCaption.sln
dotnet build .\LingoCaption.sln --no-restore
dotnet test .\LingoCaption.sln --no-build
dotnet run --project .\src\LingoCaption\LingoCaption.csproj
```

Restore again after changing package references. Automated tests live in `tests/LingoCaption.Tests`; report test results only after running them.

## Implementation conventions

- Follow the existing C# style: file-scoped namespaces, nullable reference types, four-space indentation, and one public type per file.
- Name asynchronous methods with an `Async` suffix and propagate `CancellationToken` where an operation can be canceled.
- Reserve `async void` for WPF event handlers. Use `Task` or `ValueTask` elsewhere.
- Treat capture and WebSocket callbacks as non-UI threads. Marshal UI changes through the WPF dispatcher.
- Keep the capture format and provider input format synchronized. Both currently use 16 kHz, 16-bit, mono PCM.
- Preserve lifecycle symmetry: unsubscribe events, finish active translation sessions, stop send/receive loops, and dispose native, audio, cancellation, and WebSocket resources on every success, failure, and shutdown path.
- Keep user-facing UI and status text in Simplified Chinese unless the product language is intentionally changed as a whole.
- Prefer small, focused changes. Do not edit generated content under `bin` or `obj`, and do not commit IDE state.

## Secrets and settings

Never commit Alibaba Cloud Model Studio API keys, populated `appsettings.local.json` files, captured audio, or a user's settings file. Provider credentials belong in the Git-ignored project-local configuration supplied by the developer or deployment pipeline. `SettingsService` stores only non-secret user preferences under the current user's local application data.

Do not claim that a long-lived API key embedded in a distributed desktop application is secret. Public distribution requires a controlled backend that holds the provider credential.

## Validation

For every code or XAML change:

1. Build the solution, run the automated tests, and resolve all warnings, errors, and test failures introduced by the change.
2. For UI changes, launch the app and check the main window and overlay at common display scaling values when an interactive Windows session is available.
3. For capture or translation changes, manually verify start, live partial captions, final captions, stop, restart, and app shutdown. An Alibaba Cloud Model Studio API key, workspace ID, and actual system playback are required for this end-to-end check.
4. Confirm failure paths do not leak resources or expose the provider key in UI messages, logs, exceptions, or committed files.

If an end-to-end check cannot be run because credentials, audio playback, or an interactive desktop are unavailable, state that explicitly in the handoff.
