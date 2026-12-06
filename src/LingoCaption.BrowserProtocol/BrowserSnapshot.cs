namespace LingoCaption.BrowserProtocol;

/// <summary>A bounded snapshot of the selected media; URLs and credentials never cross this boundary.</summary>
public sealed record BrowserSnapshot(
    int Version,
    string MediaId,
    string Title,
    string TrackId,
    string TrackLabel,
    string Language,
    string Source,
    long TimelineVersion,
    long Sequence,
    double Position,
    double PlaybackRate,
    bool Paused,
    bool Buffering,
    bool Available,
    bool Ended,
    bool LiveDom,
    BrowserCue[] Cues)
{
    public void Validate()
    {
        if (Version != BrowserWire.Version || string.IsNullOrWhiteSpace(MediaId)
            || !ValidText(MediaId, 200) || !ValidText(Title, 300)
            || !ValidText(TrackId, 200) || !ValidText(TrackLabel, 200)
            || !ValidText(Language, 30) || !ValidText(Source, 40)
            || TimelineVersion < 0 || Sequence < 0 || !double.IsFinite(Position) || Position < 0
            || !double.IsFinite(PlaybackRate) || PlaybackRate is <= 0 or > 16
            || Cues is null || Cues.Length > 32)
        {
            throw new InvalidDataException("浏览器字幕消息无效或版本不兼容。");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cue in Cues)
        {
            if (cue is null || string.IsNullOrWhiteSpace(cue.Id) || !ValidText(cue.Id, 200)
                || !ids.Add(cue.Id) || cue.Revision < 0 || !ValidText(cue.Text, 8000)
                || !double.IsFinite(cue.Start) || !double.IsFinite(cue.End)
                || cue.Start < 0 || cue.End <= cue.Start)
            {
                throw new InvalidDataException("浏览器字幕片段无效。");
            }
        }
    }

    private static bool ValidText(string? value, int limit) => value is not null && value.Length <= limit;
}
