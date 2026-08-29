# LingoCaption

LingoCaption 是一个 Windows 11 桌面应用 MVP：捕获电脑正在播放的声音，通过阿里云百炼生成实时翻译或同语种字幕，并显示在透明置顶窗口中。

## 已实现

- WASAPI 系统回环音频捕获，不需要“立体声混音”设备
- 实时翻译：使用 `qwen3.5-livetranslate-flash-realtime` 输出目标语言字幕
- 实时字幕：使用 `qwen3-asr-flash-realtime` 直接输出语音识别结果
- 翻译原文默认关闭；开启后才请求并显示识别原文
- 透明、置顶、鼠标穿透的字幕窗口
- 模式、语言、字幕字号、原文显示、启动与停止控制
- 服务凭据由开发者配置，普通用户界面不显示密钥输入
- 会话结束、异常和应用关闭时安全释放资源

## 环境

- Windows 11 x64
- .NET 10 SDK
- 阿里云百炼华北 2（北京）业务空间、API Key

## 开发者配置

复制本地配置模板：

```powershell
Copy-Item .\src\LingoCaption\appsettings.local.example.json `
  .\src\LingoCaption\appsettings.local.json
```

在 `appsettings.local.json` 中填写百炼 API Key 和业务空间 ID。该文件已被 Git 忽略，不得提交真实凭据。模型和地域的非敏感默认值位于 `appsettings.json`。

桌面程序中的本地配置无法防止有本机访问权限的用户提取长期密钥。本方案适合内部使用和 MVP；公开分发前，应改为由受控后端持有百炼密钥，桌面端只连接该后端。

## 运行

```powershell
dotnet restore .\LingoCaption.sln
dotnet run --project .\src\LingoCaption\LingoCaption.csproj
```

普通用户在“字幕工作台”选择模式和音频语言：实时翻译还需选择目标语言，可按需开启识别原文；实时字幕只显示识别语言选项。设置完成后点击“开始翻译”或“开始字幕”。运行中会锁定模式、语言和原文选项，停止后可再次修改；这些偏好和字幕字号会在下次启动时恢复。

翻译模式关闭原文时，客户端会在会话协议中显式关闭额外的 ASR 原文输出，而不是仅在界面隐藏它；开启原文会产生额外识别输出。字幕模式只建立 ASR 会话，不请求翻译内容。实际计费与配额以阿里云百炼当前规则为准。

系统通知和其他应用的声音也会进入系统回环流。DRM 保护内容、独占模式音频以及部分独占全屏程序可能无法捕获或覆盖显示。

## 项目结构

- `Audio`：WASAPI 捕获
- `Translation`：可替换的语音字幕接口和阿里云百炼翻译/识别实现
- `Services`：会话协调、应用配置与用户偏好持久化
- `Models`：配置、语言和字幕数据
- `OverlayWindow`：透明字幕窗口

完整的组件关系、实时数据流和生命周期说明见[项目架构](docs/architecture.md)。
