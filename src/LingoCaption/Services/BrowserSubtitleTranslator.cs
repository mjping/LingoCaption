using LingoCaption.BrowserProtocol;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Services;

/// <summary>Single-owner media clock and bounded translation scheduler. Provider tasks never mutate presentation state.</summary>
internal sealed class BrowserSubtitleTranslator(ITextTranslationService translator, TranslationSessionOptions options,
    TimeProvider clock) : IAsyncDisposable
{
    private readonly Dictionary<string, string> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _displayed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ready = new(StringComparer.Ordinal);
    private HashSet<string> _previousActive = new(StringComparer.Ordinal);
    private int _cacheHitCount;
    private readonly List<TranslationJob> _jobs = [];
    private BrowserSnapshot? _snapshot;
    private long _receivedAt;
    private long _generation;
    private readonly int _requestBaseline = translator.RequestCount;
    private int _onTime;
    private double? _firstTranslation;
    private long _startedAt = clock.GetTimestamp();

    public int Requests => translator.RequestCount - _requestBaseline;
    public int CacheHits => _cacheHitCount;
    public int Displayed => _displayed.Count;
    public int OnTime => _onTime;
    public double? FirstTranslationMilliseconds => _firstTranslation;
    public string? Error { get; private set; }

    public void Update(BrowserSnapshot snapshot)
    {
        if (ReferenceEquals(_snapshot, snapshot)) return;
        var mediaChanged = _snapshot?.MediaId != snapshot.MediaId || _snapshot?.TrackId != snapshot.TrackId;
        if (mediaChanged || _snapshot?.TimelineVersion != snapshot.TimelineVersion)
        {
            _generation++;
            foreach (var job in _jobs) job.Cancellation.Cancel();
            _failed.Clear();
            if (mediaChanged) _cache.Clear();
        }
        _snapshot = snapshot;
        _receivedAt = clock.GetTimestamp();
    }

    public TimedSubtitleFrame Tick()
    {
        var snapshot = _snapshot;
        if (snapshot is null) return Empty();
        var position = snapshot.Position + (snapshot.Paused || snapshot.Buffering ? 0
            : clock.GetElapsedTime(_receivedAt).TotalSeconds * snapshot.PlaybackRate);
        var candidates = snapshot.Cues.Where(c => c.End > position && c.Start <= position + 20)
            .OrderBy(c => c.Start <= position ? 0 : 1).ThenBy(c => c.Start).Take(12).ToArray();
        var wanted = candidates.Select(c => Key(snapshot, c)).ToHashSet(StringComparer.Ordinal);
        foreach (var job in _jobs.ToArray())
        {
            if (!wanted.Contains(job.Key)) job.Cancellation.Cancel();
            if (!job.Task.IsCompleted) continue;
            _jobs.Remove(job);
            try
            {
                var result = job.Task.GetAwaiter().GetResult();
                if (!job.Cancellation.IsCancellationRequested && job.Generation == _generation)
                {
                    _cache[job.Key] = result;
                    _firstTranslation ??= clock.GetElapsedTime(_startedAt).TotalMilliseconds;
                }
            }
            catch (OperationCanceledException) { }
            catch (UnauthorizedAccessException) { throw; }
            catch (Exception)
            {
                if (job.Generation == _generation && !job.Cancellation.IsCancellationRequested)
                {
                    _failed.Add(job.Key);
                    Error = "部分字幕翻译失败，当前显示原文";
                }
            }
            finally { job.Cancellation.Dispose(); }
        }

        var direct = options.Mode == TranslationSessionOptions.SessionMode.Caption
            || SameLanguage(snapshot.Language, options.TargetLanguage ?? "zh");
        if (!direct)
        {
            var currentKeys = candidates.Where(c => c.Start <= position).Select(c => Key(snapshot, c)).ToHashSet();
            if (_jobs.Count >= 2 && currentKeys.Any(key => !_cache.ContainsKey(key) && !_failed.Contains(key)
                && !_jobs.Any(job => job.Key == key)))
            {
                // A newly loaded/revised current cue takes the next slot from speculative work.
                // Keep the canceled task counted until it exits, preserving the concurrency cap.
                _jobs.LastOrDefault(job => !currentKeys.Contains(job.Key))?.Cancellation.Cancel();
            }
            foreach (var cue in candidates)
            {
                if (_jobs.Count >= 2) break;
                var key = Key(snapshot, cue);
                if (_cache.ContainsKey(key) || _failed.Contains(key) || _jobs.Any(j => j.Key == key)) continue;
                var cancellation = new CancellationTokenSource();
                var language = string.IsNullOrWhiteSpace(snapshot.Language) ? "auto" : snapshot.Language;
                _jobs.Add(new TranslationJob(key, _generation, cancellation,
                    TranslateAsync(cue.Text, language, options.TargetLanguage ?? "zh", cancellation.Token)));
            }
        }

        // Overlapping cues are displayed together, in their original track order.
        var active = candidates.Where(c => c.Start <= position && c.End > position).ToArray();
        if (active.Length == 0) { _previousActive.Clear(); return Empty(position); }
        var primary = new List<string>();
        var secondary = new List<string>();
        var translated = true;
        foreach (var cue in active)
        {
            var key = Key(snapshot, cue);
            var ready = direct || _cache.ContainsKey(key);
            if (!direct && ready && !_previousActive.Contains(key) && _ready.Contains(key)) _cacheHitCount++;
            translated &= ready;
            primary.Add(direct ? cue.Text : _cache.GetValueOrDefault(key, cue.Text));
            if (options.RequestSourceText && !direct && ready) secondary.Add(cue.Text);
            if (ready) _ready.Add(key);
        }
        _previousActive = active.Select(c => Key(snapshot, c)).ToHashSet(StringComparer.Ordinal);
        // Bound memory even on very long live streams. Evict completed old translations only.
        if (_cache.Count > 5000)
        {
            foreach (var key in _cache.Keys.Where(k => !wanted.Contains(k)).Take(1000).ToArray()) _cache.Remove(key);
        }
        return new TimedSubtitleFrame(_generation, snapshot.MediaId, snapshot.TrackId + ":" + string.Join("|", active.Select(c => c.Id)),
            string.Join("\n", primary), string.Join("\n", secondary), position,
            active.Min(c => c.Start), active.Min(c => c.End), translated,
            active.Where(c => direct || _cache.ContainsKey(Key(snapshot, c))).Select(c => c.Id).ToArray());
    }

    public void AcknowledgePresentation(TimedSubtitleFrame frame)
    {
        if (_snapshot is null || frame.Generation != _generation || frame.MediaId != _snapshot.MediaId) return;
        foreach (var id in frame.ReadyCueIds ?? [])
        {
            var cue = _snapshot.Cues.FirstOrDefault(c => c.Id == id);
            if (cue is null || frame.Position < cue.Start || frame.Position >= cue.End) continue;
            if (_displayed.Add(Key(_snapshot, cue)) && frame.Position - cue.Start <= .25) _onTime++;
        }
    }

    private async Task<string> TranslateAsync(string text, string source, string target, CancellationToken cancellationToken)
        => await translator.TranslateAsync(text, source, target, cancellationToken);

    public void Suspend()
    {
        foreach (var job in _jobs) job.Cancellation.Cancel();
        _previousActive.Clear();
    }

    private string Key(BrowserSnapshot snapshot, BrowserCue cue) => string.Join('\u001f',
        snapshot.MediaId, snapshot.TrackId, cue.Id, cue.Revision.ToString(), cue.Text,
        snapshot.Language, options.TargetLanguage ?? "");

    private TimedSubtitleFrame Empty(double position = 0) => new(_generation, _snapshot?.MediaId ?? "",
        "", "", "", position, position, position + 1, true);

    private static bool SameLanguage(string source, string target) => !string.IsNullOrWhiteSpace(source)
        && string.Equals(source.Split('-')[0], target.Split('-')[0], StringComparison.OrdinalIgnoreCase);

    public async ValueTask DisposeAsync()
    {
        foreach (var job in _jobs) job.Cancellation.Cancel();
        foreach (var job in _jobs)
        {
            try { await job.Task; } catch { /* Every canceled or failed task is observed. */ }
            job.Cancellation.Dispose();
        }
        _jobs.Clear();
        _cache.Clear();
    }

    private sealed record TranslationJob(string Key, long Generation, CancellationTokenSource Cancellation, Task<string> Task);
}
