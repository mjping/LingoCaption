using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using LingoCaption.Models;

namespace LingoCaption;

/// <summary>显示流式主字幕和可选辅助字幕的透明置顶窗口。</summary>
public partial class OverlayWindow : Window
{
    // 扩展窗口样式使字幕不抢焦点，并且不出现在任务切换列表中。
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly DispatcherTimer _clearTimer;
    private TranslationSessionOptions.SessionMode _mode =
        TranslationSessionOptions.SessionMode.Translation;
    private bool _showSecondary;

    public OverlayWindow()
    {
        InitializeComponent();
        _clearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _clearTimer.Tick += (_, _) =>
        {
            _clearTimer.Stop();
            PrimaryText.Text = string.Empty;
            SecondaryText.Text = string.Empty;
            SecondaryText.Visibility = Visibility.Collapsed;
        };
    }

    public void Configure(
        TranslationSessionOptions.SessionMode mode,
        bool showSource,
        double fontSize)
    {
        _mode = mode;
        _showSecondary = mode == TranslationSessionOptions.SessionMode.Translation && showSource;
        PrimaryText.FontSize = Math.Clamp(fontSize, 22, 58);
        SecondaryText.FontSize = Math.Clamp(fontSize * 0.58, 16, 28);
        SecondaryText.Visibility = _showSecondary && !string.IsNullOrWhiteSpace(SecondaryText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public void UpdateSubtitle(SubtitleUpdate update)
    {
        // 保留线程保护，使窗口也能安全接收绕过 MainWindow 的未来提供商回调。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateSubtitle(update));
            return;
        }

        PrimaryText.Text = update.PrimaryText;
        SecondaryText.Text = _showSecondary ? update.SecondaryText : string.Empty;
        SecondaryText.Visibility = _showSecondary && !string.IsNullOrWhiteSpace(SecondaryText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        SubtitlePanel.Opacity = update.IsFinal ? 1.0 : 0.86;

        // 局部结果持续留在屏幕上；最终结果静置一段时间后自动清空。
        _clearTimer.Stop();
        if (update.IsFinal)
        {
            _clearTimer.Start();
        }
    }

    public void ShowPreview()
    {
        var isTranslation = _mode == TranslationSessionOptions.SessionMode.Translation;
        UpdateSubtitle(isTranslation
            ? new SubtitleUpdate(
                "实时翻译窗口已准备就绪。",
                _showSecondary ? "The translation overlay is ready." : string.Empty,
                true,
                DateTimeOffset.Now)
            : new SubtitleUpdate(
                "实时字幕窗口已准备就绪。",
                string.Empty,
                true,
                DateTimeOffset.Now));
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 使用工作区而非完整屏幕尺寸，避免字幕覆盖任务栏。
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Bottom - ActualHeight - 48;

        // WPF 没有公开禁止激活的完整窗口样式组合，因此在句柄创建后设置 Win32 样式。
        var handle = new WindowInteropHelper(this).Handle;
        var currentStyle = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(
            handle,
            GwlExStyle,
            new IntPtr(currentStyle | WsExNoActivate | WsExToolWindow));
    }

    private void SubtitlePanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr windowHandle, int index, IntPtr newValue);
}
