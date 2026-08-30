namespace LingoCaption.Translation;

public sealed partial class AliyunBailianTranslationService
{
    private sealed class SubtitleSegmentState
    {
        public SubtitleSegmentState(string id, long sequence)
        {
            Id = id;
            Sequence = sequence;
        }

        public string Id { get; }
        public long Sequence { get; }
        public string PrimaryText { get; set; } = string.Empty;
        public string SecondaryText { get; set; } = string.Empty;
        public SubtitleHypothesisStabilizer PrimaryHypothesisStabilizer { get; } = new();
        public SubtitleHypothesisStabilizer SecondaryHypothesisStabilizer { get; } = new();
        public int PrimaryStableTextLength { get; set; }
        public int SecondaryStableTextLength { get; set; }
        public int PrimaryPredictedStableTextLength { get; set; }
        public int SecondaryPredictedStableTextLength { get; set; }
        public bool PrimaryIsFinal { get; set; }
        public bool SecondaryIsFinal { get; set; }
        public bool SpeechStarted { get; set; }
        public bool SpeechStopped { get; set; }
        public long SpeechStartedTimestamp { get; set; }
        public long SpeechStoppedTimestamp { get; set; }
        public bool FirstResultLatencyRecorded { get; set; }
        public bool FinalResultLatencyRecorded { get; set; }
        public SegmentOutcome Outcome { get; set; }
        public string LastPublishedPrimaryText { get; set; } = string.Empty;
        public string LastPublishedSecondaryText { get; set; } = string.Empty;
        public bool LastPublishedIsFinal { get; set; }
        public bool LastPublishedSpeechStopped { get; set; }
        public int LastPublishedPrimaryStableTextLength { get; set; } = -1;
        public int LastPublishedSecondaryStableTextLength { get; set; } = -1;
        public int LastPublishedPrimaryPredictedStableTextLength { get; set; } = -1;
        public int LastPublishedSecondaryPredictedStableTextLength { get; set; } = -1;
    }

    private enum SegmentOutcome
    {
        Pending,
        Completed,
        Failed
    }

}
