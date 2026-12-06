# 浏览器字幕优先：安装、实现与验收

验证日期：2026-09-05。首版实现 Chrome / Edge 配套扩展、当前用户 Native Messaging 桥接、文本翻译、媒体时间呈现和自动回退。四个站点的适配器已实现并通过受控页面测试；真实站点、登录课程视频和同批视频的语音对照验收尚未完成，不能据此宣称四站全部兼容。

## 安装与使用

需要 Windows 11 x64、.NET 10 SDK、Chrome 或 Edge，以及桌面原有的开发者百炼配置。扩展不接收 API Key。桥接采用依赖框架的发布方式，运行时需要 .NET 10。

1. 在 `chrome://extensions` 或 `edge://extensions` 开启开发者模式，选择“加载已解压的扩展程序”，选择仓库的 `browser-extension` 目录。也可解压交付的扩展 ZIP 后加载。记录扩展页面显示的 32 位 ID。
2. 从仓库根目录执行用户级注册；Chrome / Edge ID 不同可同时传入：

   ```powershell
   .\tools\Register-BrowserBridge.ps1 -ExtensionId '替换为实际扩展ID'
   # 两个浏览器分别加载时：
   # .\tools\Register-BrowserBridge.ps1 -ExtensionId @('Chrome实际ID', 'Edge实际ID')
   ```

   脚本发布独立桥接到 `%LOCALAPPDATA%\LingoCaption\BrowserBridge`，写入精确的扩展来源白名单，并注册 HKCU 下的 Chrome / Edge NativeMessagingHosts 项。无需管理员权限。移动扩展目录可能改变开发版 ID，需要重新注册。
3. 打开视频和网站字幕，点击扩展，刷新视频列表，明确选择一个视频并绑定。跨域 iframe 需要在扩展中填入实际播放器来源地址并授权，再刷新。只处理已授权网页和 frame。
4. 在桌面选择“自动优先字幕”或“仅浏览器字幕”并开始会话。先绑定再启动可避免因初次操作超过 3 秒而进入音频回退。扩展原生进程可以先等待桌面连接。
5. 源语言优先依据轨道元数据。扩展可手动选轨；目标语言轨和桌面“实时字幕”模式直接显示原文，不调用文本翻译。DOM 来源没有可靠语言元数据时使用源语言设置或自动检测。
6. 桌面显示绑定视频标题、当前轨道、实际来源、回退原因及文本调用诊断。切换标签页不改变绑定。关闭绑定视频、播放结束、解除绑定或桌面停止会结束本次会话；下一次需重新绑定。完整页面离开会结束绑定，同页动态换视频会更新媒体标识。

标准文本轨优先，其次是本站字幕响应，最后是明确的字幕容器。已在绑定前加载完毕、且未暴露 TextTrack 的站点，可能需要关闭后重新开启网站字幕以产生新的字幕响应。扩展不会另行请求私有接口或绕过付费、登录、DRM 等访问限制。

卸载注册：

```powershell
.\tools\Unregister-BrowserBridge.ps1
```

然后在浏览器删除扩展。卸载脚本只移除本功能的用户级注册，不递归删除文件；桥接目录可在退出应用和浏览器后自行移除。扩展尚未打包上架，仓库不会自动安装到日常浏览器配置。

## 配置与数据流

非敏感默认值 `AliyunBailian:TextTranslationModel` 为 `qwen-mt-flash`。API Key、业务空间及地域复用桌面开发者配置；文本翻译独立建模，不改变实时语音模型。实现支持北京和新加坡业务空间端点。每段只发送一个 user 文本消息，通过官方 `translation_options.source_lang/target_lang` 指定语言。

```text
单个绑定视频 → MV3 扩展 → Native Messaging → 独立 .NET Host
  → 当前用户命名管道 → IBrowserSubtitleSource
  → TranslationSessionController → ITextTranslationService
  → TimedSubtitleFrame → WPF 悬浮窗
```

消息采用协议版本 1、UTF-8 JSON、4 字节小端长度前缀，最多 256 KiB。只传字幕文本、标题、语言、媒体/轨道/片段标识、修订号、时间区间及播放状态；不转发请求 URL、Cookie、授权头、音频或云端密钥。管道名包含当前用户 SID，并使用 `CurrentUserOnly`。Native Host 额外检查启动来源是否在注册白名单中；这不构成同一 Windows 用户下不可信程序之间的隔离。

桌面原有语音实现保留在 `AudioTranslationSessionController`，公开的 `TranslationSessionController` 负责统一生命周期。字幕有效时不启动音频捕获或语音服务。切换来源先使旧输出失效、停止旧链路，再启动新链路；系统音频回退仍包含其他应用的声音。

## 调度和同步规则

- 扩展发送播放事件、字幕变化，并每 200 ms 校准播放状态；桌面用单调时钟插值，每 50 ms 更新字幕。暂停和缓冲停止插值。
- 预翻译未来 20 秒、最多 12 条，并发最多 2；新出现或修订的当前句会取消一个未来句任务以优先获得空位。取消任务退出前仍占并发名额。
- 临时网络错误、429 和 5xx 最多重试两次；单次 HTTP 请求超时 12 秒。鉴权失败停止并提示。其他失败暂显原文，不把失败当成译文。自动字幕可能保留网站上游识别错误。
- 会话缓存按媒体、轨道、片段、文本修订、原文及语言隔离；回看可复用。换视频/换轨释放译文缓存。长会话缓存超过 5,000 条时分批淘汰旧译文。
- 跳转和换轨更新时间轴版本，取消旧任务；迟到结果不能覆盖新字幕。DOM 原文修改、消失或拖动后仍残留旧文本时，旧译文立即失效。DOM 只能翻译当前可见文本，没有可靠的未来时间表。
- 长句按当前字幕区间分页，暂停时页面冻结，到期清屏；不进入语音字幕等待队列。历史仅在悬浮窗实际显示片段时更新，按媒体/轨道/片段去重，不记录预翻译的未来内容。
- 自动模式初次探测等待最多 3 秒。已建立字幕来源后的普通对白空隙不回退；不可用信号持续 5 秒或连接/进度消息失联 5 秒后回退。恢复需连续健康至少 1 秒且距上次切换至少 10 秒。失效时的回退不因冷却而继续挂住旧画面。
- 绑定期间桥接断开按 1、2、4、8、10 秒上限持续重连；桌面停止或解除绑定会终止探测。仅浏览器模式始终不启动系统音频。

## 诊断与测量口径

“文本请求”统计实际发起的 HTTP 尝试，包含重试和预翻译，不等同于云端确认计费次数。“缓存复用”统计回到已有译文的片段次数。“已显示/准时”只统计得到界面呈现确认的已就绪片段，准时指媒体位置距片段起点不超过 250 ms；DOM 字幕起点是本地观察时刻，不能据此衡量相对真实台词的延迟。“首条译文”从本次浏览器会话开始至首条云端译文完成，可能包含初次探测和预翻译等待。

云端纯请求延迟应另测；本次固定英文测试句的单次真实 `qwen-mt-flash` 调用成功，耗时 494 ms。此数字只有一个样本，不能代表 P95、稳定性、准确率或节省比例。

## 自动化验证

从仓库根目录执行：

```powershell
dotnet restore .\LingoCaption.sln
dotnet build .\LingoCaption.sln --no-restore
dotnet test .\LingoCaption.sln --no-build
Push-Location browser-extension
npm install
npm test
npm run test:browser
$env:LINGOCAPTION_BROWSER_CHANNEL = 'msedge'
npm run test:browser
Remove-Item Env:LINGOCAPTION_BROWSER_CHANNEL
Pop-Location
```

浏览器测试依赖 Playwright 1.62.1 和本机 Chrome / Edge。它在独立临时配置中加载扩展，通过 CDP 加载能力，不修改用户日常配置。原生端口在浏览器测试中用替身替代；实际 Native Host 子进程、双向帧协议和命名管道在 .NET 测试中独立验证。测试结束关闭浏览器，临时 profile 留在系统临时目录供失败诊断。

本次 Windows Debug 构建零警告、零错误；164 项 .NET 测试通过。覆盖协议边界、实际 Host 进程、管道重连、翻译协议/重试/脱敏、并发/缓存/时间轴、字幕优先零音频、回退恢复、停止重启、异常清理以及 WPF 显示。浏览器纯逻辑与消息测试共 15 项。

WPF 本地已就绪字幕的 10 片段测试通过 P95 ≤ 250 ms 断言；此测试覆盖桌面控制器到 WPF 的呈现，未把浏览器传输或云端请求延迟计入。真正跨浏览器进程的同步 P95 尚待对照测量。主窗和双语悬浮窗已在 96/144/192 DPI 渲染图中检查；实际 Windows 100%/150%/200% 显示缩放切换与跨显示器拖动尚未完成。

本地人工测试页：

```powershell
node .\browser-extension\tests\fixture-server.cjs
```

浏览器打开 `http://127.0.0.1:8765`。夹具为自行生成的 6 秒无声 VP9 WebM、英/中文 VTT，不含真实录音。自动化同样使用此视频验证真实播放、暂停、跳转和 0.5/2 倍速。视频可用仓库 FFmpeg 重新生成：

```powershell
.\src\LingoCaption\ffmpeg\ffmpeg.exe -f lavfi -i 'color=c=0x19304d:s=320x180:r=10:d=6' -an -c:v libvpx-vp9 -b:v 40k -y .\browser-extension\tests\fixtures\clock.webm
```

## 兼容性记录

以下均为 2026-09-05，Chrome 152.0.7977.82 / Edge 152.0.4191.62。

| 验收对象 | 读取方式 | 已完成验证 | 真实站点状态 |
|---|---|---|---|
| 标准文本轨网页 | `video.textTracks` / VTT | 本地真实视频、隐藏轨恢复、预加载、播放暂停跳转及倍速 | 本地夹具通过；任意第三方播放器未逐一验证 |
| YouTube | `/api/timedtext` JSON3、字幕容器 | 两浏览器受控页面、页面响应观察、DOM 修订/消失/替换、同页导航 | 未验证真实公开视频、地区/账号差异 |
| Bilibili | 字幕 JSON `body`、播放器字幕面板 | 两浏览器受控字幕响应及 DOM | 未验证真实播放器、人工/自动字幕权限 |
| Coursera | 标准轨、VTT/TTML 字幕响应、vjs 字幕区 | 两浏览器受控字幕响应及 DOM | 未验证登录课程；没有使用课程账号 |
| Udemy | 标准轨、caption VTT/TTML、字幕容器 | 两浏览器受控字幕响应及 DOM | 未验证登录课程；没有使用课程账号 |
| 多视频/iframe | 明确绑定单视频、已授权跨域 frame | 两浏览器列表及 frame 发现 | 未验证所有嵌套/播放器组合 |

站点观察器只匹配各自字幕端点；无法把响应准确归属到多个视频时，回退标准轨/明确的字幕容器。未涵盖 TTML 全部高级时间表达、多窗口滚动字幕所有变体、封闭 Shadow DOM、禁止访问的 iframe。标准轨不暴露或站点改版时可能进入回退。YouTube 实现不使用要求视频编辑权限的官方字幕下载 API。

待完成的交付验收：真实四站视频与同批系统音频对照、语音云端实际播放的启动/停止/重启/退出、完整扩展至 WPF 联机 P95，以及实际 Windows 三档缩放。尚未执行的项目不标记通过。对照表应逐个视频填写以下字段，保留原始样本并独立记录翻译云端延迟：

| 日期/浏览器/视频/轨道/读取方式 | 来源 | 获取成功 | 首条译文 ms | 准时片段/总片段 | 缓存复用 | HTTP 尝试 | 音频上传字节 |
|---|---|---|---|---|---|---|---|
| 待真实视频对照 | 浏览器 / 系统音频各一行 | 待测 | 待测 | 待测 | 待测 | 待测 | 待测 |

## 参考协议

- [HTML 标准：TextTrack](https://html.spec.whatwg.org/multipage/media.html#texttrack)
- [Chrome Native Messaging](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging)
- [Edge Native Messaging](https://learn.microsoft.com/en-us/microsoft-edge/extensions/developer-guide/native-messaging)
- [百炼 Qwen-MT API](https://help.aliyun.com/zh/model-studio/qwen-mt-api)
- [YouTube captions.download 权限说明](https://developers.google.com/youtube/v3/docs/captions/download)

首版不包含画面烧录字幕 OCR、访问限制绕过、Firefox 或离线视频总结改造。
