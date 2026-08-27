using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using LingoCaption.Models;

namespace LingoCaption;

public partial class OverlayWindow : Window
{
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
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => UpdateSubtitle(update));
            return;
        }

        SourceText.Text = _showSource ? update.SourceText : string.Empty;
        TargetText.Text = update.TranslatedText;
        SubtitlePanel.Opacity = update.IsFinal ? 1.0 : 0.86;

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
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + (workArea.Width - ActualWidth) / 2;
        Top = workArea.Bottom - ActualHeight - 48;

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
