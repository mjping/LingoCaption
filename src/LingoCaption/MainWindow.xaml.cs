using System.ComponentModel;
using System.Windows;
using LingoCaption.Audio;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption;

/// <summary>应用的组合入口，负责读取设置、控制翻译会话并更新字幕窗口。</summary>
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
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        StartButton.IsEnabled = false;
        try
        {
            var settings = ReadSettingsFromUi();
            ValidateSettings(settings);
            _settingsService.Save(settings);

            EnsureOverlay(settings);
            await _controller.StartAsync(new TranslationSessionOptions(
                settings.SourceLanguage,
                settings.TargetLanguage));

            StopButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            SetStatus("启动失败");
            MessageBox.Show(ex.Message, "无法开始翻译", MessageBoxButton.OK, MessageBoxImage.Warning);
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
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
        _overlay?.Configure(ShowSourceCheckBox.IsChecked == true, e.NewValue);
    }

    private void Controller_SubtitleUpdated(object? sender, SubtitleUpdate update)
    {
        // 捕获和 WebSocket 回调都不保证位于 UI 线程。
        Dispatcher.Invoke(() => _overlay?.UpdateSubtitle(update));
    }

    private void Controller_StatusChanged(object? sender, string status)
    {
        Dispatcher.Invoke(() => SetStatus(status));
    }

    private async Task StopSessionAsync()
    {
        StopButton.IsEnabled = false;
        try
        {
            await _controller.StopAsync();
        }
        finally
        {
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
        }
    }

    private void EnsureOverlay(AppSettings settings)
    {
        if (_overlay is null)
        {
            _overlay = new OverlayWindow();
            _overlay.Closed += (_, _) => _overlay = null;
            _overlay.Show();
        }

        _overlay.Configure(settings.ShowSourceText, settings.SubtitleFontSize);
    }

    private AppSettings ReadSettingsFromUi()
    {
        return new AppSettings
        {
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

        if (string.IsNullOrWhiteSpace(settings.SourceLanguage))
        {
            throw new InvalidOperationException("请选择视频语言。");
        }

        if (string.IsNullOrWhiteSpace(settings.TargetLanguage))
        {
            throw new InvalidOperationException("请选择字幕语言。");
        }
    }

    private void SetStatus(string status)
    {
        StatusText.Text = status;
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
