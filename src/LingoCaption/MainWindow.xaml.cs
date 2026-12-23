using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LingoCaption.Audio;
using LingoCaption.Browser;
using LingoCaption.Media;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption;

/// <summary>应用的组合入口，负责读取设置、控制实时字幕会话并更新字幕窗口。</summary>
public partial class MainWindow : Window
{
    private static readonly IReadOnlyList<LanguageOption> SourceLanguages =
    [
        new("自动检测一次（单语视频）", TranslationSessionOptions.AutoDetectSourceLanguageCode),
        new("持续自动检测（多语言）", TranslationSessionOptions.ContinuousAutoDetectSourceLanguageCode),
        new("英语", "en"),
        new("中文普通话", "zh"),
        new("粤语", "yue"),
        new("日语", "ja"),
        new("韩语", "ko"),
        new("法语", "fr"),
        new("德语", "de"),
        new("西班牙语", "es"),
        new("俄语", "ru")
    ];

    private static readonly IReadOnlyList<LanguageOption> TargetLanguages =
    [
        new("中文", "zh"),
        new("英语", "en"),
        new("日语", "ja"),
        new("韩语", "ko"),
        new("法语", "fr"),
        new("德语", "de"),
        new("西班牙语", "es"),
        new("俄语", "ru")
    ];

    private static readonly IReadOnlyList<VadPresetChoice> VadPresets =
    [
        new(
            TranslationSessionOptions.VadPreset.Balanced,
            "日常使用（推荐）",
            "速度与完整性平衡 · 视频、会议",
            "停顿片刻后确认一句，在速度和完整性之间平衡。不确定时选这个。"),
        new(
            TranslationSessionOptions.VadPreset.Fast,
            "尽快确认一句",
            "更快，但可能拆句 · 聊天、直播",
            "较短停顿就确认当前句，最终字幕更快；说话中间稍作停顿时，可能会被拆成两句。适合短句对话和直播。"),
        new(
            TranslationSessionOptions.VadPreset.Accurate,
            "尽量保留长句",
            "不易拆句，但稍慢 · 课程、演讲",
            "等待更长停顿再确认，不容易把长句从中间切开；最终字幕会稍晚。适合课程、演讲和语速较慢的内容。")
    ];

    private readonly SettingsService _settingsService = new();
    private readonly ApiCredentialService _apiCredentialService = new();
    private readonly ApplicationConfigurationService _configurationService;
    private readonly TranslationSessionController _controller;
    private readonly VideoSummaryWorkflowController _videoSummaryController;
    private readonly HttpClient _videoSummaryHttpClient;
    private readonly HttpClient _textHttpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private long _displayOutputVersion = -1;
    private AliyunBailianOptions _providerOptions = new();
    private AliyunVideoSummaryOptions _videoSummaryOptions = new();
    private AliyunTextTranslationOptions _textTranslationOptions = new();
    private string? _configurationError;
    private readonly SubtitleHistory _subtitleHistory = new();
    private OverlayWindow? _overlay;
    private bool _isVideoSummaryRunning;
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();

        _configurationService = new ApplicationConfigurationService(
            AppContext.BaseDirectory,
            _apiCredentialService);
        ApiConfigurationWorkspace.AttachCredentialService(_apiCredentialService);
        ApiConfigurationWorkspace.AttachConnectionTestService(
            new AliyunApiConnectionTestService(
                _textHttpClient,
                () => _textTranslationOptions.Model));
        ApiConfigurationWorkspace.ConfigurationChanged += ApiConfigurationWorkspace_ConfigurationChanged;
        ReloadConfiguration();

        // UI 只在组合入口选择具体实现，后续交互全部通过控制器与抽象接口完成。
        _controller = new TranslationSessionController(
            new SystemLoopbackCaptureService(),
            new AliyunBailianTranslationService(() => _providerOptions),
            new NamedPipeBrowserSubtitleSource(),
            new AliyunTextTranslationService(() => _textTranslationOptions, _textHttpClient));
        _controller.SubtitleUpdated += Controller_SubtitleUpdated;
        _controller.StatusChanged += Controller_StatusChanged;
        _controller.StatisticsUpdated += Controller_StatisticsUpdated;
        _controller.SessionStateChanged += Controller_SessionStateChanged;
        _controller.TimedSubtitleUpdated += Controller_TimedSubtitleUpdated;
        _controller.BrowserDiagnosticsUpdated += Controller_BrowserDiagnosticsUpdated;

        _videoSummaryHttpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _videoSummaryController = new VideoSummaryWorkflowController(
            new FfmpegVideoAudioExtractor(),
            new FfmpegVideoFrameExtractor(),
            new AliyunBatchSpeechTranscriptionService(
                () => _videoSummaryOptions,
                _videoSummaryHttpClient),
            new AliyunVideoSummarizationService(
                () => _videoSummaryOptions,
                _videoSummaryHttpClient),
            new MarkdownSummaryDocumentWriter());
        VideoSummaryWorkspace.AttachController(_videoSummaryController);
        VideoSummaryWorkspace.RunningStateChanged += VideoSummaryWorkspace_RunningStateChanged;
        VideoSummaryWorkspace.OutputDirectoryChanged += VideoSummaryWorkspace_OutputDirectoryChanged;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SourceLanguageBox.ItemsSource = SourceLanguages;
        TargetLanguageBox.ItemsSource = TargetLanguages;
        VadPresetBox.ItemsSource = VadPresets;

        var settings = _settingsService.Load();
        InputModeBox.SelectedIndex = (int)settings.InputMode;
        SourceLanguageBox.SelectedValue = settings.SourceLanguage;
        TargetLanguageBox.SelectedValue = settings.TargetLanguage;
        ShowSourceCheckBox.IsChecked = settings.ShowSourceText;
        FontSizeSlider.Value = settings.SubtitleFontSize;
        VadPresetBox.SelectedValue = settings.VoiceActivityDetectionPreset;
        VideoSummaryWorkspace.SetOutputDirectory(settings.SummaryOutputDirectory);

        SourceLanguageBox.SelectedIndex = SourceLanguageBox.SelectedIndex < 0 ? 0 : SourceLanguageBox.SelectedIndex;
        TargetLanguageBox.SelectedIndex = TargetLanguageBox.SelectedIndex < 0 ? 0 : TargetLanguageBox.SelectedIndex;
        VadPresetBox.SelectedIndex = VadPresetBox.SelectedIndex < 0 ? 0 : VadPresetBox.SelectedIndex;
        TranslationModeButton.IsChecked = settings.Mode == TranslationSessionOptions.SessionMode.Translation;
        CaptionModeButton.IsChecked = settings.Mode == TranslationSessionOptions.SessionMode.Caption;
        ApplyModeToUi();
        ApplyRunningState(isRunning: false);
        UpdateVadPresetDescription();
        UpdateStatistics(TranslationSessionStatistics.Empty);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_videoSummaryController.IsRunning)
        {
            MessageBox.Show(
                "视频总结任务运行时不能启动实时字幕。",
                "任务正在运行",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        ApplyRunningState(isRunning: false, isBusy: true);
        try
        {
            var settings = ReadSettingsFromUi();
            ValidateSettings(settings);
            _settingsService.Save(settings);

            _subtitleHistory.Clear();
            CopySubtitlesButton.IsEnabled = false;
            UpdateStatistics(TranslationSessionStatistics.Empty);

            EnsureOverlay(settings);
            _overlay!.ShowSession(settings.InputMode == SubtitleInputMode.SystemAudio
                ? "正在监听系统声音…" : "正在等待浏览器字幕…");
            await _controller.StartAsync(new TranslationSessionOptions(
                settings.Mode,
                settings.SourceLanguage,
                settings.Mode == TranslationSessionOptions.SessionMode.Translation
                    ? settings.TargetLanguage
                    : null,
                settings.Mode == TranslationSessionOptions.SessionMode.Translation
                    && settings.ShowSourceText,
                settings.VoiceActivityDetectionPreset,
                settings.InputMode));

            ApplyRunningState(isRunning: true);
        }
        catch (Exception ex)
        {
            _overlay?.HideSession();
            SetStatus("启动失败");
            MessageBox.Show(ex.Message, "无法开始字幕会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            ApplyRunningState(isRunning: false);
        }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs e)
    {
        await StopSessionAsync();
    }

    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = ReadSettingsFromUi();
        EnsureOverlay(settings);
        _overlay!.ShowPreview();
    }

    private void FontSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        FontSizeValueText.Text = Math.Round(e.NewValue).ToString();
        _overlay?.Configure(
            GetSelectedMode(),
            ShowSourceCheckBox.IsChecked == true,
            e.NewValue);
    }

    private void ModeButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyModeToUi();
    }

    private void CaptionWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        ApiConfigurationWorkspace.HideApiKey();
        CaptionWorkspace.Visibility = Visibility.Visible;
        VideoSummaryWorkspace.Visibility = Visibility.Collapsed;
        ApiConfigurationWorkspace.Visibility = Visibility.Collapsed;
    }

    private void VideoSummaryWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        ApiConfigurationWorkspace.HideApiKey();
        CaptionWorkspace.Visibility = Visibility.Collapsed;
        VideoSummaryWorkspace.Visibility = Visibility.Visible;
        ApiConfigurationWorkspace.Visibility = Visibility.Collapsed;
    }

    private void ApiConfigurationWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        CaptionWorkspace.Visibility = Visibility.Collapsed;
        VideoSummaryWorkspace.Visibility = Visibility.Collapsed;
        ApiConfigurationWorkspace.Visibility = Visibility.Visible;
    }

    private void ApiConfigurationWorkspace_ConfigurationChanged(object? sender, EventArgs e)
    {
        ReloadConfiguration();
    }

    private void ReloadConfiguration()
    {
        // 配置错误延迟到用户启动会话时展示，使主窗口仍可正常打开。
        try
        {
            _providerOptions = _configurationService.LoadAliyunBailianOptions();
            _videoSummaryOptions = _configurationService.LoadAliyunVideoSummaryOptions();
            _textTranslationOptions = _configurationService.LoadAliyunTextTranslationOptions();
            _configurationError = null;
        }
        catch (InvalidOperationException ex)
        {
            _providerOptions = new AliyunBailianOptions();
            _videoSummaryOptions = new AliyunVideoSummaryOptions();
            _textTranslationOptions = new AliyunTextTranslationOptions();
            _configurationError = ex.Message;
        }

        var videoSummaryConfigurationError = _configurationError;
        if (videoSummaryConfigurationError is null)
        {
            try
            {
                _videoSummaryOptions.Validate();
            }
            catch (InvalidOperationException ex)
            {
                videoSummaryConfigurationError = ex.Message;
            }
        }

        VideoSummaryWorkspace.SetConfigurationError(videoSummaryConfigurationError);
        ApiConfigurationWorkspace.RefreshStatus(_providerOptions, _configurationError);
    }

    private void VideoSummaryWorkspace_RunningStateChanged(object? sender, EventArgs e)
    {
        _isVideoSummaryRunning = VideoSummaryWorkspace.IsRunning;
        ApplyRunningState(_controller.IsRunning);
    }

    private void VideoSummaryWorkspace_OutputDirectoryChanged(object? sender, EventArgs e)
    {
        try
        {
            _settingsService.Save(ReadSettingsFromUi());
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "无法保存设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowSourceCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _overlay?.Configure(
            GetSelectedMode(),
            ShowSourceCheckBox.IsChecked == true,
            FontSizeSlider.Value);
    }

    private void VadPresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateVadPresetDescription();
    }

    private void CopySubtitlesButton_Click(object sender, RoutedEventArgs e)
    {
        var copyText = _subtitleHistory.CreateCopyText();
        if (string.IsNullOrWhiteSpace(copyText))
        {
            return;
        }

        try
        {
            Clipboard.SetText(copyText);
            SetStatus("本次字幕已复制");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "无法复制字幕",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void Controller_SubtitleUpdated(object? sender, SubtitleUpdate update)
    {
        var version = _controller.OutputVersion;

        // 捕获和 WebSocket 回调都不保证位于 UI 线程。
        Dispatcher.BeginInvoke(() =>
        {
            if (_controller.OutputVersion != version || !_controller.IsRunning || _controller.UsingBrowser) return;
            ResetOutputIfChanged();
            _subtitleHistory.Update(update, version);
            _overlay?.UpdateSubtitle(update);
            CopySubtitlesButton.IsEnabled = _subtitleHistory.HasCopyableSubtitles;
        });
    }

    private void Controller_StatisticsUpdated(
        object? sender,
        TranslationSessionStatistics statistics)
    {
        Dispatcher.BeginInvoke(() => UpdateStatistics(statistics));
    }

    private void Controller_StatusChanged(object? sender, string status)
    {
        var version = _controller.OutputVersion;
        Dispatcher.BeginInvoke(() => { if (_controller.OutputVersion == version) SetStatus(status); });
    }

    private void Controller_SessionStateChanged(
        object? sender,
        TranslationSessionStateChangedEventArgs state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_controller.IsRunning != state.IsRunning) return;
            ApplyRunningState(state.IsRunning);
            if (!state.IsRunning)
            {
                _overlay?.HideSession();
            }
        });
    }

    private async Task StopSessionAsync()
    {
        ApplyRunningState(isRunning: true, isBusy: true);
        _overlay?.HideSession();
        try
        {
            await _controller.StopAsync();
            SetStatus("已停止");
        }
        catch (Exception ex)
        {
            SetStatus("停止失败");
            MessageBox.Show(ex.Message, "无法停止字幕会话", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ApplyRunningState(isRunning: false);
        }
    }

    private void EnsureOverlay(AppSettings settings)
    {
        if (_overlay is null)
        {
            _overlay = new OverlayWindow();
            _overlay.Closed += (_, _) => _overlay = null;
        }

        _overlay.Configure(settings.Mode, settings.ShowSourceText, settings.SubtitleFontSize);
    }

    private AppSettings ReadSettingsFromUi()
    {
        return new AppSettings
        {
            Mode = GetSelectedMode(),
            InputMode = (SubtitleInputMode)Math.Max(0, InputModeBox.SelectedIndex),
            SourceLanguage = SourceLanguageBox.SelectedValue as string
                ?? TranslationSessionOptions.AutoDetectSourceLanguageCode,
            TargetLanguage = TargetLanguageBox.SelectedValue as string ?? "zh",
            ShowSourceText = ShowSourceCheckBox.IsChecked == true,
            SubtitleFontSize = FontSizeSlider.Value,
            VoiceActivityDetectionPreset = GetSelectedVadPreset(),
            SummaryOutputDirectory = VideoSummaryWorkspace.OutputDirectory
        };
    }

    private void ValidateSettings(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(_configurationError))
        {
            throw new InvalidOperationException(_configurationError);
        }

        if (!Enum.IsDefined(settings.Mode))
        {
            throw new InvalidOperationException("请选择工作模式。");
        }

        if (string.IsNullOrWhiteSpace(settings.SourceLanguage))
        {
            throw new InvalidOperationException("请选择音频语言。");
        }

        if (settings.Mode == TranslationSessionOptions.SessionMode.Translation
            && string.IsNullOrWhiteSpace(settings.TargetLanguage))
        {
            throw new InvalidOperationException("请选择目标语言。");
        }

        if (!Enum.IsDefined(settings.VoiceActivityDetectionPreset))
        {
            throw new InvalidOperationException("请选择有效的断句方式。");
        }
    }

    private TranslationSessionOptions.SessionMode GetSelectedMode()
    {
        return CaptionModeButton.IsChecked == true
            ? TranslationSessionOptions.SessionMode.Caption
            : TranslationSessionOptions.SessionMode.Translation;
    }

    private TranslationSessionOptions.VadPreset GetSelectedVadPreset()
    {
        return VadPresetBox.SelectedValue is TranslationSessionOptions.VadPreset preset
            ? preset
            : TranslationSessionOptions.VadPreset.Balanced;
    }

    private void ApplyModeToUi()
    {
        var isTranslation = GetSelectedMode() == TranslationSessionOptions.SessionMode.Translation;
        TargetLanguagePanel.Visibility = isTranslation ? Visibility.Visible : Visibility.Collapsed;
        TargetLanguageColumn.Width = isTranslation ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        LanguageGapColumn.Width = isTranslation ? new GridLength(18) : new GridLength(0);
        ShowSourceCheckBox.Visibility = isTranslation ? Visibility.Visible : Visibility.Collapsed;

        LanguageSectionTitle.Text = isTranslation ? "翻译语言" : "识别语言";
        SourceLanguageLabel.Text = isTranslation ? "源语言" : "音频语言";
        ModeDescriptionText.Text = isTranslation
            ? "翻译为目标语言，可选择是否同时请求原文。"
            : "显示浏览器原字幕，或识别系统声音，不生成翻译内容。";
        ActionHintText.Text = isTranslation
            ? "浏览器字幕按视频进度显示；回退系统音频时会包含其他应用声音。"
            : "浏览器字幕直接显示；仅在系统音频来源下请求语音识别。";
        StartButton.Content = isTranslation ? "开始翻译" : "开始字幕";
        UpdateVadPresetDescription();

        _overlay?.Configure(
            GetSelectedMode(),
            ShowSourceCheckBox.IsChecked == true,
            FontSizeSlider.Value);
    }

    private void ApplyRunningState(bool isRunning, bool isBusy = false)
    {
        var protocolOptionsEnabled = !isRunning && !isBusy;
        TranslationModeButton.IsEnabled = protocolOptionsEnabled;
        CaptionModeButton.IsEnabled = protocolOptionsEnabled;
        SourceLanguageBox.IsEnabled = protocolOptionsEnabled;
        TargetLanguageBox.IsEnabled = protocolOptionsEnabled;
        ShowSourceCheckBox.IsEnabled = protocolOptionsEnabled;
        VadPresetBox.IsEnabled = protocolOptionsEnabled;
        InputModeBox.IsEnabled = protocolOptionsEnabled;

        StartButton.IsEnabled = !isRunning && !isBusy && !_isVideoSummaryRunning;
        StopButton.IsEnabled = isRunning && !isBusy;
        PreviewButton.IsEnabled = !isBusy;
        VideoSummaryWorkspace.SetExternalBusy(isRunning || isBusy);
        ApiConfigurationWorkspace.SetExternalBusy(isRunning || isBusy || _isVideoSummaryRunning);
    }

    private void UpdateVadPresetDescription()
    {
        if (VadPresetDescriptionText is null)
        {
            return;
        }

        VadPresetDescriptionText.Text = VadPresetBox.SelectedItem is VadPresetChoice choice
            ? choice.Description
            : "停顿片刻后确认一句，在速度和完整性之间平衡。不确定时选这个。";
    }

    private void UpdateStatistics(TranslationSessionStatistics statistics)
    {
        SegmentCountText.Text = statistics.DetectedSegmentCount.ToString();
        CompletionRateText.Text = statistics.ResultCompletionRate is double completionRate
            ? $"{completionRate:P0}"
            : "—";
        FirstResultLatencyText.Text = FormatLatency(
            statistics.AverageFirstResultLatencyMilliseconds);

        double? estimatedFinalLatency = statistics.AverageFinalResultLatencyMilliseconds is double finalLatency
            ? finalLatency + statistics.VadSilenceDurationMilliseconds
            : null;
        FinalResultLatencyText.Text = estimatedFinalLatency is double value
            ? $"≈ {FormatLatency(value)}"
            : "—";

        DroppedAudioText.Text = statistics.DroppedAudioBytes == 0
            ? "0 ms"
            : FormatLatency(statistics.DroppedAudioDuration.TotalMilliseconds);
        SessionStatisticsNote.Text =
            $"完成 {statistics.CompletedSegmentCount} 个，失败 {statistics.FailedSegmentCount} 个；"
            + $"丢帧 {statistics.DroppedAudioFrameCount} 帧（{statistics.AudioDropRate:P1}），"
            + $"过滤长静音 {FormatLatency(statistics.SuppressedSilentAudioDuration.TotalMilliseconds)}，"
            + $"服务异常 {statistics.ProviderErrorCount} 次。"
            + "句末等待为估算值；完整结果不代表文字准确率。";
    }

    private static string FormatLatency(double? milliseconds)
    {
        if (milliseconds is null)
        {
            return "—";
        }

        return milliseconds < 1_000
            ? $"{milliseconds:0} ms"
            : $"{milliseconds / 1_000:0.0} 秒";
    }

    private void SetStatus(string status)
    {
        StatusText.Text = status;
        var isError = status.Contains("失败", StringComparison.Ordinal)
                      || status.Contains("错误", StringComparison.Ordinal)
                      || status.Contains("中断", StringComparison.Ordinal);
        var isIdle = status is "未启动" or "已停止";
        StatusDot.Fill = (Brush)FindResource(
            isError ? "DangerBrush" : isIdle ? "TextMutedBrush" : "SuccessBrush");
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isClosing)
        {
            return;
        }

        if (_videoSummaryController.IsRunning
            && MessageBox.Show(
                "视频总结仍在处理。关闭应用将取消本地任务；已提交的云端转写可能继续运行至临时文件过期。确定关闭吗？",
                "任务仍在处理",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }

        // 首次关闭先取消 WPF 默认流程，异步释放完成后再次调用 Close 真正退出。
        e.Cancel = true;
        _isClosing = true;
        IsEnabled = false;

        try
        {
            _settingsService.Save(ReadSettingsFromUi());
            _controller.SubtitleUpdated -= Controller_SubtitleUpdated;
            _controller.StatusChanged -= Controller_StatusChanged;
            _controller.StatisticsUpdated -= Controller_StatisticsUpdated;
            _controller.SessionStateChanged -= Controller_SessionStateChanged;
            _controller.TimedSubtitleUpdated -= Controller_TimedSubtitleUpdated;
            _controller.BrowserDiagnosticsUpdated -= Controller_BrowserDiagnosticsUpdated;
            VideoSummaryWorkspace.RunningStateChanged -= VideoSummaryWorkspace_RunningStateChanged;
            VideoSummaryWorkspace.OutputDirectoryChanged -= VideoSummaryWorkspace_OutputDirectoryChanged;
            ApiConfigurationWorkspace.ConfigurationChanged -= ApiConfigurationWorkspace_ConfigurationChanged;
            ApiConfigurationWorkspace.CancelConnectionTest();
            VideoSummaryWorkspace.DetachController();
            await _videoSummaryController.DisposeAsync();
            await _controller.DisposeAsync();
            _videoSummaryHttpClient.Dispose();
            _textHttpClient.Dispose();
            _overlay?.Close();
        }
        finally
        {
            // DisposeAsync 在空闲状态可能同步完成。延后到当前 Closing 事件返回后再关闭，
            // 避免 WPF 抛出“窗口关闭期间无法再次 Close”。
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private sealed record VadPresetChoice(
        TranslationSessionOptions.VadPreset Preset,
        string DisplayName,
        string ChoiceSummary,
        string Description);
}
