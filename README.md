# LingoCaption

简体中文 | [English](README.en.md)

Windows 11 实时字幕翻译与本地视频 AI 总结桌面工具，支持**浏览器字幕优先读取**与**系统音频回环**。

## 🤖 AI 一键部署与启动

将下方提示词发给具备终端能力的 AI 助手（Claude Code / Codex / Cursor / Antigravity 等），即可自动拉取代码、安装依赖并启动：

```text
请帮我在当前 Windows 11 电脑上部署并启动 LingoCaption（https://github.com/mjping/LingoCaption）：

1. 检查环境：确认本机为 Windows 11 x64 且已安装 .NET 10 SDK（未安装则指导或用 winget 安装）。
2. 克隆仓库并询问我两个可选项：
   - 是否需要「本地视频 AI 总结」：如需要，执行 .\tools\Get-FFmpeg.ps1 自动下载校验 FFmpeg 运行组件。
   - 是否需要「浏览器字幕优先」：如需要，引导我在 Chrome / Edge 开发者模式加载 browser-extension 目录，拿到 32 位扩展 ID 后帮我执行 .\tools\Register-BrowserBridge.ps1 -ExtensionId '<扩展ID>'。
3. 执行 dotnet run --project .\src\LingoCaption\LingoCaption.csproj 启动程序，并提示我在软件内「API 配置」页填入阿里云百炼（国内 dashscope.aliyuncs.com 或国际 dashscope-intl.aliyuncs.com）API Key 后测试连接即可使用。
```

## 核心特性

- **浏览器字幕优先 + 系统音频回环**：配套 Chrome / Edge 扩展优先直读网页字幕（支持标准 TextTrack 及 YouTube、Bilibili、Coursera、Udemy），无字幕时自动回退 WASAPI 系统回环（无需“立体声混音”）。
- **实时字幕与翻译悬浮窗**：透明、置顶、鼠标穿透，支持自动语种检测、多档断句灵敏度与一键复制最终字幕。
- **本地视频 AI 总结**：导入 MP4 / MKV / WebM / MOV，本地提取音轨与自适应关键帧，输出带时间戳章节与代表画面的 Markdown 总结（不上传完整视频）。
- **应用内 API 配置**：在软件「API 配置」页直接填写阿里云百炼 / Model Studio API Key 与端点，支持连通性测试并加密保存在当前用户本地（同时兼容国内 `cn-beijing` 与国际 `ap-southeast-1` 端点）。

## 快速开始

**环境要求**：Windows 11 x64、`.NET 10 SDK`、阿里云百炼（Model Studio）API Key。

```powershell
git clone https://github.com/mjping/LingoCaption.git
cd LingoCaption

# 可选：仅「本地视频 AI 总结」需要，自动下载并校验 FFmpeg 运行组件
.\tools\Get-FFmpeg.ps1

# 启动桌面应用
dotnet run --project .\src\LingoCaption\LingoCaption.csproj
```

启动后进入左侧 **「API 配置」**：
- 填入 API Key 与端点（国内标准端点：`https://dashscope.aliyuncs.com/compatible-mode/v1`；国际标准端点：`https://dashscope-intl.aliyuncs.com/compatible-mode/v1`；或百炼业务空间地址），点击测试连接并保存即可开始使用。
- 开发者也可复制 `src\LingoCaption\appsettings.local.example.json` 为 `appsettings.local.json` 进行本地配置（已被 Git 忽略）。

## 浏览器字幕优先（可选）

1. 在 `chrome://extensions` 或 `edge://extensions` 开启开发者模式，加载仓库中的 `browser-extension` 目录并记下 32 位扩展 ID。
2. 在仓库根目录注册用户级 Native Messaging 桥接（免管理员权限）：

```powershell
.\tools\Register-BrowserBridge.ps1 -ExtensionId '<你的32位扩展ID>'
```

3. 播放网页视频后先在扩展中绑定视频，再在桌面端选择「自动优先字幕」或「仅浏览器字幕」开始会话。详细说明与卸载方法见 [docs/browser-subtitles.md](docs/browser-subtitles.md)。

## 测试

```powershell
dotnet test .\LingoCaption.sln
```

## 开源协议

本项目基于 [GNU Affero General Public License v3.0 (AGPL-3.0)](LICENSE) 开源。任何对本项目的修改分发，或基于修改版提供网络服务，均须遵循 AGPL-3.0 条款公开完整源代码。
