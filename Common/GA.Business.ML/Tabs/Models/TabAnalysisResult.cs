namespace GA.Business.ML.Tabs.Models;

public record TabAnalysisResult
{
    public List<TabEvent> Events { get; init; } = [];

    /// <summary>
    ///     Detected harmonic cadence at the end of the phrase (if any).
    /// </summary>
    public string? DetectedCadence { get; init; }

    /// <summary>
    ///     Set when the submitted tab explicitly contradicts the only supported tuning (Standard). In that case
    ///     <see cref="Events" /> is empty on purpose: no pitches, chords, key or cadence are inferred from
    ///     standard-tuning placeholders. The submission is preserved here for the caller to echo back.
    /// </summary>
    public UnsupportedTuningDiagnosis? UnsupportedTuning { get; init; }

    /// <summary>
    ///     Set when a same-line row boundary cannot be established, so the submission is declined rather than guessed.
    ///     <see cref="Events" /> is empty on purpose; the submission is preserved verbatim.
    /// </summary>
    public AmbiguousRowBoundaryDiagnosis? AmbiguousBoundary { get; init; }
}

/// <summary>Why a tab was declined as ambiguous, with the submission preserved verbatim.</summary>
public record AmbiguousRowBoundaryDiagnosis(string Message, string SubmittedTab);

/// <summary>Why a tab was not analysed, with the submitted evidence preserved verbatim.</summary>
/// <param name="Message">Human-readable diagnosis.</param>
/// <param name="Blocks">Every tab block of the submission that contradicts Standard tuning.</param>
/// <param name="SubmittedTab">The tab text exactly as submitted.</param>
public record UnsupportedTuningDiagnosis(string Message, IReadOnlyList<UnsupportedTabBlock> Blocks, string SubmittedTab);

/// <param name="BlockIndex">Zero-based index among the blocks the tokenizer found.</param>
/// <param name="LabelsHighToLow">Submitted string labels, top line first ("?" where a line had none).</param>
/// <param name="RawLines">The block's lines as submitted.</param>
public record UnsupportedTabBlock(int BlockIndex, IReadOnlyList<string> LabelsHighToLow, IReadOnlyList<string> RawLines);

public record TabEvent
{
    /// <summary>
    ///     Sequential index of the event (ignoring empty slices).
    /// </summary>
    public int TimestampIndex { get; init; }

    public TabSlice OriginalSlice { get; init; }

    public float[] Embedding { get; init; }

    public ChordVoicingRagDocument Document { get; init; }
}
