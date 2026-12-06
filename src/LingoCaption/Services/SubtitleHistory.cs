using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>按语音段保存最新字幕快照，不依赖 UI Dispatcher 的执行时机。</summary>
internal sealed class SubtitleHistory
{
    private readonly object _sync = new();
    private readonly SortedDictionary<(long Epoch, long Sequence), SubtitleUpdate> _latestUpdates = [];
    private readonly Dictionary<(string Media, string Cue), TimedSubtitleFrame> _timedUpdates = [];
    private readonly Dictionary<(string Media, string Cue), (long Epoch, long Sequence)> _timedOrder = [];

    public bool HasCopyableSubtitles
    {
        get
        {
            lock (_sync)
            {
                return _latestUpdates.Values.Any(HasCopyableText) || _timedUpdates.Count > 0;
            }
        }
    }

    public void Update(SubtitleUpdate update, long epoch = 0)
    {
        lock (_sync)
        {
            if (_latestUpdates.TryGetValue((epoch, update.SegmentSequence), out var existing)
                && existing.IsFinal
                && !update.IsFinal)
            {
                return;
            }

            _latestUpdates[(epoch, update.SegmentSequence)] = update;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _latestUpdates.Clear();
            _timedUpdates.Clear();
            _timedOrder.Clear();
        }
    }

    public string CreateCopyText()
    {
        lock (_sync)
        {
            var audio = _latestUpdates.Where(pair => HasCopyableText(pair.Value))
                .Select(pair => (Order: pair.Key, Text: FormatCopyBlock(pair.Value)));
            var timed = _timedUpdates.Select(pair => (Order: _timedOrder[pair.Key], Text:
                string.IsNullOrWhiteSpace(pair.Value.SecondaryText) ? pair.Value.PrimaryText
                    : $"原文：{pair.Value.SecondaryText}{Environment.NewLine}译文：{pair.Value.PrimaryText}"));
            return string.Join($"{Environment.NewLine}{Environment.NewLine}",
                audio.Concat(timed).OrderBy(item => item.Order).Select(item => item.Text));
        }
    }

    public void UpdateTimed(TimedSubtitleFrame frame, long epoch = 0)
    {
        if (string.IsNullOrWhiteSpace(frame.PrimaryText)) return;
        lock (_sync)
        {
            var key = (frame.MediaId, frame.CueId);
            if (!_timedOrder.ContainsKey(key)) _timedOrder[key] = (epoch, _timedOrder.Count);
            _timedUpdates[key] = frame;
        }
    }

    private static bool HasCopyableText(SubtitleUpdate update)
    {
        return !string.IsNullOrWhiteSpace(update.PrimaryText)
            || !string.IsNullOrWhiteSpace(update.SecondaryText);
    }

    private static string FormatCopyBlock(SubtitleUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.SecondaryText))
        {
            return update.PrimaryText;
        }

        if (string.IsNullOrWhiteSpace(update.PrimaryText))
        {
            return update.SecondaryText;
        }

        return $"原文：{update.SecondaryText}{Environment.NewLine}译文：{update.PrimaryText}";
    }
}
