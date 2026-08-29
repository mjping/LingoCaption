using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LingoCaption.Models;
using LingoCaption.Services;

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
    private const int PrimaryMaximumLines = 2;
    private const int SecondaryMaximumLines = 1;
    private const double SubtitleLineHeightRatio = 1.2;
    private static readonly TimeSpan PartialUpdateInterval = TimeSpan.FromMilliseconds(250);

    private readonly DispatcherTimer _clearTimer;
    private readonly DispatcherTimer _partialUpdateTimer;
    private readonly SubtitleTextPaginator _primaryPaginator = new();
    private readonly SubtitleTextPaginator _secondaryPaginator = new();
    private TranslationSessionOptions.SessionMode _mode =
        TranslationSessionOptions.SessionMode.Translation;
    private bool _showSecondary;
    private SubtitleUpdate? _pendingPartialUpdate;
    private string _latestSegmentId = string.Empty;
    private long _latestSegmentSequence = -1;
    private bool _latestSegmentIsFinal;

    public OverlayWindow()
    {
        InitializeComponent();
        _clearTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _clearTimer.Tick += (_, _) =>
        {
            ClearSubtitleCore(resetSegmentState: false);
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
        PrimaryText.LineHeight = Math.Ceiling(PrimaryText.FontSize * SubtitleLineHeightRatio);
        SecondaryText.LineHeight = Math.Ceiling(SecondaryText.FontSize * SubtitleLineHeightRatio);
        PrimaryText.MaxHeight = _showSecondary
            ? Math.Min(
                PrimaryWithSecondaryMaxHeight,
                PrimaryText.LineHeight * PrimaryMaximumLines)
            : Math.Min(
                PrimaryOnlyMaxHeight,
                PrimaryText.LineHeight * PrimaryMaximumLines);
        SecondaryText.MaxHeight = Math.Min(
            SecondaryMaxHeight,
            SecondaryText.LineHeight * SecondaryMaximumLines);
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

        if (!PrepareSegment(update))
        {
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

        ClearSubtitleCore(resetSegmentState: true);
    }

    public void ShowSession()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ShowSession);
            return;
        }

        ClearSubtitleCore(resetSegmentState: true);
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

        ClearSubtitleCore(resetSegmentState: true);
        Hide();
    }

    private void ApplySubtitle(SubtitleUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.PrimaryText)
            && string.IsNullOrWhiteSpace(update.SecondaryText))
        {
            ClearSubtitleCore(resetSegmentState: false);
            return;
        }

        PrimaryText.Text = _primaryPaginator.Update(
            update.PrimaryText,
            update.ReceivedAt,
            text => FitsAvailableSpace(PrimaryText, text));
        SecondaryText.Text = _showSecondary
            ? _secondaryPaginator.Update(
                update.SecondaryText,
                update.ReceivedAt,
                text => FitsAvailableSpace(SecondaryText, text))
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
            _latestSegmentIsFinal = true;
            _clearTimer.Start();
        }
    }

    private bool PrepareSegment(SubtitleUpdate update)
    {
        if (update.SegmentSequence < _latestSegmentSequence)
        {
            return false;
        }

        var isNewSegment = update.SegmentSequence > _latestSegmentSequence
            || !string.Equals(update.SegmentId, _latestSegmentId, StringComparison.Ordinal);
        if (!isNewSegment && _latestSegmentIsFinal && !update.IsFinal)
        {
            return false;
        }

        if (!isNewSegment)
        {
            return true;
        }

        _latestSegmentSequence = update.SegmentSequence;
        _latestSegmentId = update.SegmentId;
        _latestSegmentIsFinal = false;
        _primaryPaginator.Reset();
        _secondaryPaginator.Reset();
        _clearTimer.Stop();
        _partialUpdateTimer.Stop();
        _pendingPartialUpdate = null;
        return true;
    }

    private void ClearSubtitleCore(bool resetSegmentState)
    {
        _clearTimer.Stop();
        _partialUpdateTimer.Stop();
        _pendingPartialUpdate = null;
        PrimaryText.Text = string.Empty;
        SecondaryText.Text = string.Empty;
        SecondaryText.Visibility = Visibility.Collapsed;
        SubtitlePanel.Visibility = Visibility.Collapsed;

        if (resetSegmentState)
        {
            _latestSegmentId = string.Empty;
            _latestSegmentSequence = -1;
            _latestSegmentIsFinal = false;
            _primaryPaginator.Reset();
            _secondaryPaginator.Reset();
        }
    }

    private static bool FitsAvailableSpace(TextBlock textBlock, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        var availableWidth = textBlock.ActualWidth;
        if (availableWidth <= 0 || double.IsNaN(availableWidth))
        {
            availableWidth = SubtitleTextAreaWidth;
        }

        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            textBlock.FlowDirection,
            new Typeface(
                textBlock.FontFamily,
                textBlock.FontStyle,
                textBlock.FontWeight,
                textBlock.FontStretch),
            textBlock.FontSize,
            textBlock.Foreground,
            VisualTreeHelper.GetDpi(textBlock).PixelsPerDip)
        {
            MaxTextWidth = availableWidth,
            LineHeight = textBlock.LineHeight
        };

        return formattedText.Height <= textBlock.MaxHeight + 0.5;
    }

    public void ShowPreview()
    {
        var isTranslation = _mode == TranslationSessionOptions.SessionMode.Translation;
        UpdateSubtitle(isTranslation
            ? new SubtitleUpdate(
                "实时翻译窗口已准备就绪。",
                _showSecondary ? "The translation overlay is ready." : string.Empty,
                true,
                DateTimeOffset.Now,
                "preview",
                0)
            : new SubtitleUpdate(
                "实时字幕窗口已准备就绪。",
                string.Empty,
                true,
                DateTimeOffset.Now,
                "preview",
                0));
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
