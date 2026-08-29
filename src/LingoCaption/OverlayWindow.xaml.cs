using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LingoCaption.Models;

namespace LingoCaption;

/// <summary>显示流式双语字幕的透明置顶窗口。</summary>
public partial class OverlayWindow : Window
{
    // 扩展窗口样式使字幕不抢焦点、不出现在任务切换列表中，并允许鼠标穿透。
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly DispatcherTimer _clearTimer;
    private bool _showSource = true;

    public OverlayWindow()
    {
        InitializeComponent();
        _clearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _clearTimer.Tick += (_, _) =>
        {
            _clearTimer.Stop();
            SourceText.Text = string.Empty;
            TargetText.Text = string.Empty;
        };
    }

    public void Configure(bool showSource, double fontSize)
    {
        _showSource = showSource;
        SourceText.Visibility = showSource ? Visibility.Visible : Visibility.Collapsed;
        TargetText.FontSize = Math.Clamp(fontSize, 22, 58);
    }

    public void UpdateSubtitle(SubtitleUpdate update)
    {
        // 保留线程保护，使窗口也能安全接收绕过 MainWindow 的未来提供商回调。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateSubtitle(update));
            return;
        }

        SourceText.Text = _showSource ? update.SourceText : string.Empty;
        TargetText.Text = update.TranslatedText;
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
        UpdateSubtitle(new SubtitleUpdate(
            "The subtitle overlay is ready.",
            "实时字幕窗口已准备就绪。",
            true,
            DateTimeOffset.Now));
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // 使用工作区而非完整屏幕尺寸，避免字幕覆盖任务栏。
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Bottom - ActualHeight - 48;

        // WPF 没有公开鼠标穿透和禁止激活的完整组合，因此在句柄创建后设置 Win32 样式。
        var handle = new WindowInteropHelper(this).Handle;
        var currentStyle = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(
            handle,
            GwlExStyle,
            new IntPtr(currentStyle | WsExTransparent | WsExNoActivate | WsExToolWindow));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr windowHandle, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr windowHandle, int index, IntPtr newValue);
}
