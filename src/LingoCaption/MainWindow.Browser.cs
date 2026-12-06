using System.Windows;
using System.Windows.Controls;
using LingoCaption.Models;

namespace LingoCaption;

public partial class MainWindow
{
    private void InputModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VadSettingsCard is null) return;
        VadSettingsCard.Visibility = InputModeBox.SelectedIndex == (int)SubtitleInputMode.BrowserOnly
            ? Visibility.Collapsed : Visibility.Visible;
        BrowserSourceText.Text = InputModeBox.SelectedIndex switch
        {
            (int)SubtitleInputMode.BrowserOnly => "在 Chrome / Edge 扩展中绑定视频；此模式不会捕获系统声音。",
            (int)SubtitleInputMode.SystemAudio => "捕获系统播放声音，包含其他应用声音。",
            _ => "在 Chrome / Edge 扩展中绑定视频；字幕不可用时自动回退系统音频。"
        };
    }

    private void ResetOutputIfChanged()
    {
        var version = _controller.OutputVersion;
        if (_displayOutputVersion == version) return;
        _displayOutputVersion = version;
        _overlay?.ClearSubtitle();
    }

    private void Controller_TimedSubtitleUpdated(object? sender, TimedSubtitleFrame frame)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_controller.IsCurrentFrame(frame)) return;
            ResetOutputIfChanged();
            _overlay?.UpdateTimedSubtitle(frame);
            if (_overlay?.IsVisible == true && !string.IsNullOrWhiteSpace(frame.PrimaryText))
            {
                _subtitleHistory.UpdateTimed(frame, _controller.OutputVersion);
                _controller.AcknowledgePresentation(frame);
            }
            CopySubtitlesButton.IsEnabled = _subtitleHistory.HasCopyableSubtitles;
        });
    }

    private void Controller_BrowserDiagnosticsUpdated(object? sender, BrowserSessionDiagnostics diagnostic)
    {
        var version = _controller.OutputVersion;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_controller.IsRunning || _controller.OutputVersion != version) return;
            ResetOutputIfChanged();
            BrowserSourceText.Text = $"{diagnostic.Title} · {diagnostic.Track} · {diagnostic.Source}";
            BrowserDiagnosticsText.Text = $"{diagnostic.Reason}\n文本请求 {diagnostic.TranslationRequests} 次；缓存复用 {diagnostic.CacheHits} 条；"
                + $"已显示 {diagnostic.DisplayedCues} 条，准时 {diagnostic.OnTimeCues} 条；首条译文 "
                + (diagnostic.FirstTranslationMilliseconds is { } latency ? $"{latency:F0} ms" : "—");
            VadSettingsCard.Visibility = diagnostic.UsingBrowser || InputModeBox.SelectedIndex == (int)SubtitleInputMode.BrowserOnly
                ? Visibility.Collapsed : Visibility.Visible;
        });
    }
}
