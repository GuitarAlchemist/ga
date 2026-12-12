namespace GA.Business.ML.Tabs.Models;

/// <summary>
///     Represents a parsed block of tablature (typically 6 lines).
/// </summary>
public record TabBlock
{
    /// <summary>
    ///     The sequence of time slices extracted from the block.
    /// </summary>
    public List<TabSlice> Slices { get; init; } = [];

    /// <summary>
    ///     Number of strings detected (default 6).
    /// </summary>
    public int StringCount { get; init; } = 6;

    /// <summary>
    ///     Raw text lines for debugging/display.
    /// </summary>
    public List<string> RawLines { get; init; } = [];

    /// <summary>
    ///     String label as submitted on each line of <see cref="RawLines" /> (same order, top line first), or null
    ///     when the line carries none. Captured by the tokenizer from the same match that accepted the line, so the
    ///     label forms the parser accepts (<c>D|</c>, <c>D---</c>, <c>D |</c>) are exactly the ones recognised.
    /// </summary>
    public List<string?> StringLabels { get; init; } = [];
}
