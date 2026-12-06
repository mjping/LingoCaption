using System.Windows;
using LingoCaption.Models;
using LingoCaption.Services;

namespace LingoCaption;

public partial class OverlayWindow
{
    private string? _timedLayoutKey;
    private string[] _timedPrimaryPages = [];
    private string[] _timedSecondaryPages = [];

    public void UpdateTimedSubtitle(TimedSubtitleFrame frame)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateTimedSubtitle(frame));
            return;
        }
        // Media-time frames always replace speech queues, including their wall-clock clear timers.
        ClearSubtitleCore(resetSegmentState: true);
        if (string.IsNullOrWhiteSpace(frame.PrimaryText)) return;
        var key = $"{frame.PrimaryText}\u001f{frame.SecondaryText}\u001f{PrimaryText.FontSize}\u001f{_showSecondary}";
        if (_timedLayoutKey != key)
        {
            _timedLayoutKey = key;
            _timedPrimaryPages = BuildTimedPages(frame.PrimaryText, text => FitsAvailableSpace(PrimaryText, text));
            _timedSecondaryPages = BuildTimedPages(frame.SecondaryText, text => FitsAvailableSpace(SecondaryText, text));
        }
        var pageCount = Math.Max(1, Math.Max(_timedPrimaryPages.Length, _showSecondary ? _timedSecondaryPages.Length : 0));
        var fraction = Math.Clamp((frame.Position - frame.Start) / Math.Max(.001, frame.End - frame.Start), 0, .999999);
        var pageIndex = frame.End - frame.Start > 3600
            ? Math.Min(pageCount - 1, (int)Math.Max(0, (frame.Position - frame.Start) / 1.8))
            : (int)(fraction * pageCount);
        _primaryTextPresenter.ShowStableText(Page(_timedPrimaryPages, pageIndex));
        if (_showSecondary)
        {
            var secondary = Page(_timedSecondaryPages, pageIndex);
            _secondaryTextPresenter.ShowStableText(secondary);
            SecondaryText.Visibility = string.IsNullOrWhiteSpace(secondary) ? Visibility.Collapsed : Visibility.Visible;
        }
        SubtitlePanel.Opacity = 1;
        SubtitlePanel.Visibility = Visibility.Visible;
    }

    private static string Page(string[] pages, int index) => pages.Length == 0 ? "" : pages[Math.Min(index, pages.Length - 1)];

    private static string[] BuildTimedPages(string text, Func<string, bool> fits)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var paginator = new SubtitleTextPaginator();
        var now = DateTimeOffset.UnixEpoch;
        var first = paginator.Update(text, text.Length, text.Length, text.Length, now, fits);
        var pages = new List<string> { first.Text };
        while (paginator.HasPendingText && pages.Count < 100
            && paginator.TryAdvance(now, TimeSpan.Zero, TimeSpan.Zero, fits, null, out var next))
            pages.Add(next.Text);
        return pages.ToArray();
    }
}
