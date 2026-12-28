# LingoCaption

[简体中文](README.md) | English

A Windows 11 desktop app for **real-time live captions & translation** (browser subtitle capture with automatic system-audio fallback) and **local video AI summarization**.

> **Note**: The desktop UI labels are currently in Simplified Chinese, while speech recognition, real-time translation, and **Alibaba Cloud Model Studio international endpoints** (`dashscope-intl.aliyuncs.com`, `ap-southeast-1`) work globally.

## 🤖 One-Click AI Setup

Paste the prompt below into an AI coding assistant with terminal access (Claude Code, Codex, Cursor, Antigravity, etc.) to set up and launch LingoCaption automatically:

```text
Please set up and run LingoCaption (https://github.com/mjping/LingoCaption) on this Windows 11 machine:

1. Check prerequisites: confirm Windows 11 x64 and .NET 10 SDK (help me install via winget if missing).
2. Clone the repository and ask me two optional preferences:
   - Local video AI summary: if I want it, run .\tools\Get-FFmpeg.ps1 to download and SHA-256 verify FFmpeg.
   - Browser subtitle priority mode: if I want it, guide me to load the browser-extension/ folder as an unpacked extension in Chrome or Edge, then run .\tools\Register-BrowserBridge.ps1 -ExtensionId '<32-char-extension-id>'.
3. Launch the app with: dotnet run --project .\src\LingoCaption\LingoCaption.csproj
4. Guide me to open the in-app API Configuration ("API 配置") tab, enter my Alibaba Cloud Model Studio API key and endpoint (International: https://dashscope-intl.aliyuncs.com/compatible-mode/v1 or China: https://dashscope.aliyuncs.com/compatible-mode/v1), and run the connection test.
```

## Key Features

- **Browser Subtitles First + System Audio Fallback**: Companion Chrome / Edge extension reads web captions directly (standard HTML5 `TextTrack`, YouTube, Bilibili, Coursera, Udemy) and seamlessly falls back to WASAPI system audio loopback (no Stereo Mix required) when captions aren't available.
- **Floating Caption Overlay**: Transparent, always-on-top, click-through overlay with auto language detection, configurable VAD segmentation presets, and one-click final caption copy.
- **Local Video AI Summarization**: Import MP4 / MKV / WebM / MOV files to extract audio and adaptive keyframes locally and generate a structured Markdown report with timestamped chapters and representative frames (the full video is never uploaded).
- **In-App API Configuration**: Configure your Alibaba Cloud Model Studio API key and endpoint right inside the app with built-in connection testing and per-user encrypted local storage. Supports both international (`ap-southeast-1`) and China (`cn-beijing`) endpoints.

## Quick Start

**Requirements**: Windows 11 x64, `.NET 10 SDK`, and an Alibaba Cloud Model Studio (DashScope) API Key.

```powershell
git clone https://github.com/mjping/LingoCaption.git
cd LingoCaption

# Optional: only required for Local Video AI Summarization (downloads & verifies FFmpeg)
.\tools\Get-FFmpeg.ps1

# Launch the desktop app
dotnet run --project .\src\LingoCaption\LingoCaption.csproj
```

In the app, open the **API Configuration (`API 配置`)** tab on the left:
- Enter your API Key and endpoint:
  - **International (Singapore)**: `https://dashscope-intl.aliyuncs.com/compatible-mode/v1`
  - **China (Beijing)**: `https://dashscope.aliyuncs.com/compatible-mode/v1`
  - Custom Model Studio workspace endpoints (`https://<workspace-id>.<region>.maas.aliyuncs.com/...`) are also supported.
- Click Test & Save, then start live captions or translation from the main tab.
- Developers can also copy `src\LingoCaption\appsettings.local.example.json` to `appsettings.local.json` (git-ignored).

## Browser Subtitles Mode (Optional)

1. Open `chrome://extensions` or `edge://extensions`, enable **Developer mode**, click **Load unpacked**, select `browser-extension/`, and note the 32-character Extension ID.
2. Register the user-level Native Messaging bridge from the repo root (no admin rights required):

```powershell
.\tools\Register-BrowserBridge.ps1 -ExtensionId '<your-32-char-extension-id>'
```

3. Open a video with captions, bind it in the extension popup, then start a session in the desktop app using Auto-Prefer Subtitles or Browser Subtitles Only. See [docs/browser-subtitles.md](docs/browser-subtitles.md) for details and uninstall steps.

## Tests

```powershell
dotnet test .\LingoCaption.sln
```

## License

This project is licensed under the [GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE). Any distribution of modified versions, or operating a modified version over a network service, must provide the corresponding complete source code under AGPL-3.0.
