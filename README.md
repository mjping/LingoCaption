# LingoCaption

LingoCaption 是一个 Windows 11 桌面应用 MVP：捕获电脑正在播放的声音，通过阿里云百炼千问实时同传模型生成双语字幕，并显示在透明置顶窗口中。

## 已实现

- WASAPI 系统回环音频捕获，不需要“立体声混音”设备
- `qwen3.5-livetranslate-flash-realtime` 连续语音翻译
- 源语言原文与目标语言译文流式输出
- 透明、置顶、鼠标穿透的字幕窗口
- 字幕字号、双语显示、启动与停止控制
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

普通用户只需选择视频语言和字幕语言，然后点击“开始监听”。系统通知和其他应用的声音也会进入系统回环流。DRM 保护内容、独占模式音频以及部分独占全屏程序可能无法捕获或覆盖显示。

## 项目结构

- `Audio`：WASAPI 捕获
- `Translation`：可替换的语音翻译接口和阿里云百炼实现
- `Services`：会话协调、应用配置与用户偏好持久化
- `Models`：配置、语言和字幕数据
- `OverlayWindow`：透明字幕窗口

完整的组件关系、实时数据流和生命周期说明见[项目架构](docs/architecture.md)。
