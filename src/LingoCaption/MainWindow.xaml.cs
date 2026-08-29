using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using LingoCaption.Audio;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption;

/// <summary>应用的组合入口，负责读取设置、控制实时字幕会话并更新字幕窗口。</summary>
public partial class MainWindow : Window
{
    private static readonly IReadOnlyList<LanguageOption> SourceLanguages =
    [
        new("自动检测", TranslationSessionOptions.AutoDetectSourceLanguageCode),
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

    private readonly SettingsService _settingsService = new();
    private readonly TranslationSessionController _controller;
    private readonly string? _configurationError;
    private OverlayWindow? _overlay;
    private bool _isClosing;

    public MainWindow()
    {
        InitializeComponent();

        // 配置错误延迟到用户启动会话时展示，使主窗口仍可正常打开。
        AliyunBailianOptions providerOptions;
        try
        {
            providerOptions = new ApplicationConfigurationService()
                .LoadAliyunBailianOptions();
        }
        catch (InvalidOperationException ex)
        {
            providerOptions = new AliyunBailianOptions();
            _configurationError = ex.Message;
        }

        // UI 只在组合入口选择具体实现，后续交互全部通过控制器与抽象接口完成。
        _controller = new TranslationSessionController(
            new SystemLoopbackCaptureService(),
            new AliyunBailianTranslationService(providerOptions));
        _controller.SubtitleUpdated += Controller_SubtitleUpdated;
        _controller.StatusChanged += Controller_StatusChanged;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        SourceLanguageBox.ItemsSource = SourceLanguages;
        TargetLanguageBox.ItemsSource = TargetLanguages;

        var settings = _settingsService.Load();
        SourceLanguageBox.SelectedValue = settings.SourceLanguage;
        TargetLanguageBox.SelectedValue = settings.TargetLanguage;
        ShowSourceCheckBox.IsChecked = settings.ShowSourceText;
        FontSizeSlider.Value = settings.SubtitleFontSize;

        SourceLanguageBox.SelectedIndex = SourceLanguageBox.SelectedIndex < 0 ? 0 : SourceLanguageBox.SelectedIndex;
        TargetLanguageBox.SelectedIndex = TargetLanguageBox.SelectedIndex < 0 ? 0 : TargetLanguageBox.SelectedIndex;
        TranslationModeButton.IsChecked = settings.Mode == TranslationSessionOptions.SessionMode.Translation;
        CaptionModeButton.IsChecked = settings.Mode == TranslationSessionOptions.SessionMode.Caption;
        ApplyModeToUi();
        ApplyRunningState(isRunning: false);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyRunningState(isRunning: false, isBusy: true);
        try
        {
            var settings = ReadSettingsFromUi();
            ValidateSettings(settings);
            _settingsService.Save(settings);

            EnsureOverlay(settings);
            _overlay!.ShowSession();
            await _controller.StartAsync(new TranslationSessionOptions(
                settings.Mode,
                settings.SourceLanguage,
                settings.Mode == TranslationSessionOptions.SessionMode.Translation
                    ? settings.TargetLanguage
                    : null,
                settings.Mode == TranslationSessionOptions.SessionMode.Translation
                    && settings.ShowSourceText));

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

    private void ShowSourceCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _overlay?.Configure(
            GetSelectedMode(),
            ShowSourceCheckBox.IsChecked == true,
            FontSizeSlider.Value);
    }

    private void Controller_SubtitleUpdated(object? sender, SubtitleUpdate update)
    {
        // 捕获和 WebSocket 回调都不保证位于 UI 线程。
        Dispatcher.BeginInvoke(() => _overlay?.UpdateSubtitle(update));
    }

    private void Controller_StatusChanged(object? sender, string status)
    {
        Dispatcher.BeginInvoke(() =>
        {
            SetStatus(status);
            if (status.Contains("中断", StringComparison.Ordinal))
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
            SourceLanguage = SourceLanguageBox.SelectedValue as string
                ?? TranslationSessionOptions.AutoDetectSourceLanguageCode,
            TargetLanguage = TargetLanguageBox.SelectedValue as string ?? "zh",
            ShowSourceText = ShowSourceCheckBox.IsChecked == true,
            SubtitleFontSize = FontSizeSlider.Value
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
    }

    private TranslationSessionOptions.SessionMode GetSelectedMode()
    {
        return CaptionModeButton.IsChecked == true
            ? TranslationSessionOptions.SessionMode.Caption
            : TranslationSessionOptions.SessionMode.Translation;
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
            : "仅识别系统声音，不生成翻译内容。";
        ActionHintText.Text = isTranslation
            ? "原文默认关闭；开启后会额外请求语音识别输出。"
            : "字幕模式只请求语音识别，不产生翻译输出。";
        StartButton.Content = isTranslation ? "开始翻译" : "开始字幕";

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

        StartButton.IsEnabled = !isRunning && !isBusy;
        StopButton.IsEnabled = isRunning && !isBusy;
        PreviewButton.IsEnabled = !isBusy;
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

        // 首次关闭先取消 WPF 默认流程，异步释放完成后再次调用 Close 真正退出。
        e.Cancel = true;
        _isClosing = true;
        IsEnabled = false;

        try
        {
            _settingsService.Save(ReadSettingsFromUi());
            _controller.SubtitleUpdated -= Controller_SubtitleUpdated;
            _controller.StatusChanged -= Controller_StatusChanged;
            await _controller.DisposeAsync();
            _overlay?.Close();
        }
        finally
        {
            Close();
        }
    }
}
