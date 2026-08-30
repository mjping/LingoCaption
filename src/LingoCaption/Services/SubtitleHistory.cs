using LingoCaption.Models;

namespace LingoCaption.Services;

/// <summary>按语音段保存最新字幕快照，不依赖 UI Dispatcher 的执行时机。</summary>
internal sealed class SubtitleHistory
{
    private readonly object _sync = new();
    private readonly SortedDictionary<long, SubtitleUpdate> _latestUpdates = [];

    public bool HasCopyableSubtitles
    {
        get
        {
            lock (_sync)
            {
                return _latestUpdates.Values.Any(HasCopyableText);
            }
        }
    }

    public void Update(SubtitleUpdate update)
    {
        lock (_sync)
        {
            if (_latestUpdates.TryGetValue(update.SegmentSequence, out var existing)
                && existing.IsFinal
                && !update.IsFinal)
            {
                return;
            }

            _latestUpdates[update.SegmentSequence] = update;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _latestUpdates.Clear();
        }
    }

    public string CreateCopyText()
    {
        SubtitleUpdate[] updates;
        lock (_sync)
        {
            updates = _latestUpdates.Values
                .Where(HasCopyableText)
                .ToArray();
        }

        var blocks = updates.Select(FormatCopyBlock);
        return string.Join($"{Environment.NewLine}{Environment.NewLine}", blocks);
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
