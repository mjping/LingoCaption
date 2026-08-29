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
    private const double PrimaryOnlyMaxHeight = 126;
    private const double PrimaryWithSecondaryMaxHeight = 84;
    private const double SecondaryMaxHeight = 48;
    private const double SubtitleTextAreaWidth = 900;
    private const int OverflowBoundaryLookahead = 24;
    private const int OverflowChunkSize = 16;
    private const int MinimumVisibleTailLength = 12;
    private static readonly TimeSpan PartialUpdateInterval = TimeSpan.FromMilliseconds(250);

    private readonly DispatcherTimer _clearTimer;
    private readonly DispatcherTimer _partialUpdateTimer;
    private TranslationSessionOptions.SessionMode _mode =
        TranslationSessionOptions.SessionMode.Translation;
    private bool _showSecondary;
    private SubtitleUpdate? _pendingPartialUpdate;

    public OverlayWindow()
    {
        InitializeComponent();
        _clearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _clearTimer.Tick += (_, _) =>
        {
            ClearSubtitleCore();
        };
        _partialUpdateTimer = new DispatcherTimer { Interval = PartialUpdateInterval };
        _partialUpdateTimer.Tick += (_, _) =>
        {
            _partialUpdateTimer.Stop();
            var update = _pendingPartialUpdate;
            _pendingPartialUpdate = null;
            if (update is not null)
            {
                ApplySubtitle(update);
            }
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
        PrimaryText.MaxHeight = _showSecondary
            ? PrimaryWithSecondaryMaxHeight
            : PrimaryOnlyMaxHeight;
        SecondaryText.MaxHeight = SecondaryMaxHeight;
        SecondaryText.Visibility = _showSecondary && !string.IsNullOrWhiteSpace(SecondaryText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public void UpdateSubtitle(SubtitleUpdate update)
    {
        // 保留线程保护，使窗口也能安全接收绕过 MainWindow 的未来提供商回调。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateSubtitle(update));
            return;
        }

        if (update.IsFinal)
        {
            _partialUpdateTimer.Stop();
            _pendingPartialUpdate = null;
            ApplySubtitle(update);
            return;
        }

        // 高频局部结果只保留最新快照，降低 TextBlock 重排和视觉跳动。
        _pendingPartialUpdate = update;
        if (!_partialUpdateTimer.IsEnabled)
        {
            _partialUpdateTimer.Start();
        }
    }

    public void ClearSubtitle()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ClearSubtitle);
            return;
        }

        ClearSubtitleCore();
    }

    public void ShowSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ShowSession);
            return;
        }

        ClearSubtitleCore();
        PrimaryText.Text = "正在监听系统声音…";
        SubtitlePanel.Opacity = 0.86;
        SubtitlePanel.Visibility = Visibility.Visible;
        ShowOverlay();
    }

    public void HideSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(HideSession);
            return;
        }

        ClearSubtitleCore();
        Hide();
    }

    private void ApplySubtitle(SubtitleUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.PrimaryText)
            && string.IsNullOrWhiteSpace(update.SecondaryText))
        {
            ClearSubtitleCore();
            return;
        }

        PrimaryText.Text = CreateDisplayText(
            update.PrimaryText,
            CalculateMaximumTextLength(PrimaryText.FontSize, PrimaryText.MaxHeight));
        SecondaryText.Text = _showSecondary
            ? CreateDisplayText(
                update.SecondaryText,
                CalculateMaximumTextLength(SecondaryText.FontSize, SecondaryText.MaxHeight))
            : string.Empty;
        SecondaryText.Visibility = _showSecondary && !string.IsNullOrWhiteSpace(SecondaryText.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        SubtitlePanel.Opacity = update.IsFinal ? 1.0 : 0.86;
        SubtitlePanel.Visibility = Visibility.Visible;

        // 局部结果持续留在屏幕上；最终结果静置一段时间后自动清空。
        _clearTimer.Stop();
        if (update.IsFinal)
        {
            _clearTimer.Start();
        }
    }

    private void ClearSubtitleCore()
    {
        _clearTimer.Stop();
        _partialUpdateTimer.Stop();
        _pendingPartialUpdate = null;
        PrimaryText.Text = string.Empty;
        SecondaryText.Text = string.Empty;
        SecondaryText.Visibility = Visibility.Collapsed;
        SubtitlePanel.Visibility = Visibility.Collapsed;
    }

    private static int CalculateMaximumTextLength(double fontSize, double maximumHeight)
    {
        // 以全角字符宽度估算可见容量；TextTrimming 负责不同字体下的最终兜底。
        var lineHeight = fontSize * 1.2;
        var lineCount = Math.Max(1, (int)Math.Floor(maximumHeight / lineHeight));
        var charactersPerLine = Math.Max(8, (int)Math.Floor(SubtitleTextAreaWidth / fontSize));
        return lineCount * charactersPerLine;
    }

    private static string CreateDisplayText(string text, int maximumLength)
    {
        var trimmedText = text.Trim();
        if (trimmedText.Length <= maximumLength)
        {
            return trimmedText;
        }

        var minimumStart = trimmedText.Length - maximumLength;
        var boundarySearchEnd = Math.Min(
            minimumStart + OverflowBoundaryLookahead,
            trimmedText.Length - MinimumVisibleTailLength);
        var start = -1;
        for (var index = minimumStart; index < boundarySearchEnd; index++)
        {
            if (IsSubtitleBoundary(trimmedText[index]))
            {
                start = index + 1;
                break;
            }
        }

        // 没有合适的标点时按固定块翻页，避免每新增一个字就向前滚动一个字。
        if (start < 0)
        {
            start = Math.Min(
                trimmedText.Length - 1,
                (int)Math.Ceiling(minimumStart / (double)OverflowChunkSize) * OverflowChunkSize);
        }

        if (start < trimmedText.Length && char.IsLowSurrogate(trimmedText[start]))
        {
            start--;
        }

        return $"…{trimmedText[start..].TrimStart()}";
    }

    private static bool IsSubtitleBoundary(char value)
    {
        return value is '，' or '。' or '！' or '？' or '；' or '：'
            or ',' or '.' or '!' or '?' or ';' or ':' or '\n';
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
        ShowOverlay();
    }

    private void ShowOverlay()
    {
        if (!IsVisible)
        {
            Show();
        }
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
