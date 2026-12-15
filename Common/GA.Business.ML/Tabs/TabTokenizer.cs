namespace GA.Business.ML.Tabs;

using System.Text.RegularExpressions;
using Models;

/// <summary>
///     Tokenizes raw ASCII text into structured TabBlocks and TabSlices.
/// </summary>
public class TabTokenizer
{
    // Regex to identify a tab line (unanchored to allow text prefixes).
    // Examples that match: "e|---3---|", "D |---3---|" (label, spaces, bar), "D---3---|", "E|---3---|", "---3-----|", "|---0-2-0|"
    // Examples that DON'T match (used to be false-positives, now rejected):
    //   "0146"                        — bare pitch-class-set notation
    //   "12-bar blues form"           — '12-b' has no pipe
    //   "Released --12-04-- last week" — hyphenated date, no pipe
    //   "Are 0146 and 0137 z-related?" — algebra query, no pipe
    //
    // Why the trailing `(?=[-0-9|hbp/\\svx~]*\|)` lookahead matters:
    // tab notation always carries at least one bar-line `|` somewhere on
    // the line — that's the inherent measure separator. Without that
    // anchor the regex matches any digit/dash/letter run from prose
    // (algebra set descriptors, "12-bar blues", dates) and the
    // tokenizer dispatched theory questions to tab analysis. The
    // lookahead requires a `|` to appear within the next run of
    // tab-content characters, so:
    //   - "e|---3---|" still matches (pipe in matched run)
    //   - "---3-----0-----|" still matches (pipe at end)
    //   - "0146" no longer matches (no pipe anywhere)
    // Anonymous-row tab without pipes (extremely rare in the wild) IS
    // rejected — pinned by Tokenize_BareDigitProseInputs_NoLongerProduceNoteSlices
    // and the existing anonymous-row positive control which uses pipes.
    // Shared row grammar. TabLineRegex (multiline rows) and InlineSplitRegex (row boundaries inside one line)
    // are both composed from these pieces so the two layouts cannot drift apart.
    private const string Label = @"[A-Ga-g][#b]?";
    private const string OptLabel = @"[A-Ga-g]?[#b]?";
    private const string BodyChars = @"[-0-9|hbp/\\svx~]";

    // Row starts, in the one order both layouts use:
    //   "L |"  label, horizontal spaces, bar      "L|" / "|"  optional label, bar      "L" / ""  optional label, no bar
    private const string BarRowStart = $@"(?<label>{Label})[ \t]+(?=\|)|(?<label>{OptLabel})\|";
    private const string BarlessRowStart = $@"(?<label>{OptLabel})";

    // Complete row predicate (multiline): a row start, a closing bar somewhere in the same run of body characters,
    // and at least one body character.
    private static readonly Regex
        TabLineRegex = new(
            $@"({BarRowStart}|\||{BarlessRowStart})(?={BodyChars}*\|){BodyChars}+",
            RegexOptions.Compiled);

    // Splits inline tabs (e.g. "e|---| B|---|") at horizontal whitespace that follows a bar and precedes a row that
    // satisfies the SAME complete predicate as TabLineRegex. Horizontal whitespace only: a blank line between two
    // blocks must stay a block boundary.
    // The one deliberate narrowing: inline, a row without an opening bar must carry a label whose first body
    // character is a dash, digit, muted marker (x) or the opening bar itself ("D|0---5----" has no closing bar:
    // the opening bar satisfies the closing-bar lookahead exactly as it does for multiline) and have at least 3 body characters (so "D0---5----|" and "E--0--|" split, while
    // prose such as "| 3-5-7 |", "| B-flat major |" or "| 7-5 |" never becomes a row). Anonymous bar-less rows
    // ("0---5----|") are fundamentally ambiguous with prose inline and are NOT split; see TabRowRecognitionParityTests.
    // Row-boundary rule (one predicate, two preceding contexts):
    //   after a bar            -> any row start (as before);
    //   after a non-bar char   -> only a LABELLED row start. The previous row simply has no closing bar
    //                             ("|0---|5---" then "D|0---|5---|"). A label is the evidence that makes the boundary
    //                             unambiguous. An anonymous "|" successor is not: see AmbiguousBoundaryRegex.
    private const string LabelledRowStart =
        $@"(?<label>{Label})[ \t]+(?=\|)|(?<label>{Label})\|";
    private const string InlineBarlessLabelled = $@"(?<label>{Label})(?=[-0-9|x])(?={BodyChars}{{3}})";
    // An anonymous row opened by a bar needs no closing bar of its own (the opening bar is its bar, exactly as in
    // multiline), but inline it must look like a row: an opening bar, then a dash/digit/muted marker, then body.
    // Whether such a token is really a string or trailing prose ("|--- end", "|120 bpm") is NOT decided here by
    // looking at what follows it: Tokenize decides on the whole block (see IsProseTail), using row width.
    private const string AnonymousBarredRow = $@"(?=\|[-0-9x]{BodyChars}{{2}}){BodyChars}+";
    private const string NonBarBodyChar = @"[-0-9hbp/\\vx~]";

    private static readonly Regex InlineSplitRegex =
        new($@"(?:(?<=\|)([ \t]+)(?=(?:(?:{BarRowStart}|{InlineBarlessLabelled})(?={BodyChars}*\|){BodyChars}+|{AnonymousBarredRow}))"
            + $@"|(?<={NonBarBodyChar})([ \t]+)(?=(?:{LabelledRowStart}|{InlineBarlessLabelled})(?={BodyChars}*\|){BodyChars}+))",
            RegexOptions.Compiled);

    // A token with an opening bar but no closing bar, whitespace, then an ANONYMOUS barred token ("|0---|5--- |0---|5---|").
    // Rows cannot contain whitespace, so this is either two rows or one row written with a space between measures;
    // the two readings give different strings and different timing, and nothing in the text decides between them.
    private static readonly Regex AmbiguousBoundaryRegex =
        new($@"(?<=(?:^|\s)(?:{Label})?\|[-0-9hbp/\\vx~|]*{NonBarBodyChar})[ \t]+(?=\|[-0-9hbp/\\vx~|]{{3,}})",
            RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    ///     True when a same-line boundary between two rows cannot be established (see <see cref="AmbiguousBoundaryRegex" />).
    ///     Callers decline analysis instead of guessing; newline-separated input never reports this.
    /// </summary>
    public bool HasAmbiguousRowBoundary(string asciiTab) =>
        !string.IsNullOrWhiteSpace(asciiTab) && Scan(asciiTab).Ambiguous;

    public List<TabBlock> Tokenize(string asciiTab) => Scan(asciiTab).Blocks;

    /// <summary>
    ///     Ordered read of the text for statistical consumers. Each item is either a musical block or a rejected span
    ///     (<see cref="TabReadItem.Block" /> is null): a span whose row boundary could not be established and for which
    ///     the parser emits no musical block. The public <see cref="Tokenize" /> never exposes such spans, so no empty
    ///     or playable block is fabricated; consumers that pair notes across positions must treat a rejected span as a
    ///     barrier.
    /// </summary>
    internal List<TabReadItem> Read(string asciiTab) => Scan(asciiTab).Items;

    // One recognition pass shared by Tokenize and HasAmbiguousRowBoundary, so both always agree on which rows exist
    // and which boundaries could not be established.
    private static (List<TabBlock> Blocks, List<TabReadItem> Items, bool Ambiguous) Scan(string asciiTab)
    {
        var items = new List<TabReadItem>();
        var ambiguous = false;      // any block in the text had an unresolved boundary
        var blockAmbiguous = false; // the CURRENT block did; ambiguity never leaks into the next block
        var blocks = new List<TabBlock>();
        if (string.IsNullOrWhiteSpace(asciiTab))
        {
            return (blocks, items, false);
        }

        // 1. Pre-process to handle inline tabs (Q22), line by line, so a same-line ambiguity (AmbiguousBoundaryRegex)
        // can be assigned to the block that line's rows belong to. Both ambiguity families (that one and the
        // seventh-row case below) set the same per-block flag; the global answer is derived from it.
        // "e|--| B|--|" -> "e|--|\nB|--|"
        var allLines = new List<string>();
        var ambiguousSourceLine = new List<bool>();
        foreach (var sourceLine in asciiTab.Split(["\r\n", "\r", "\n"], StringSplitOptions.None))
        {
            var lineAmbiguous = AmbiguousBoundaryRegex.IsMatch(sourceLine);
            foreach (var part in InlineSplitRegex.Replace(sourceLine, "\n" + InlineMark).Split('\n'))
            {
                allLines.Add(part);
                ambiguousSourceLine.Add(lineAmbiguous);
            }
        }

        var currentBlockLines = new List<string>();
        var currentBlockLabels = new List<string?>();
        var currentBlockBodies = new List<string>();

        for (var lineNo = 0; lineNo < allLines.Count; lineNo++)
        {
            var line = allLines[lineNo];
            var inline = line.StartsWith(InlineMark);
            var trimmed = (inline ? line[1..] : line).Trim();
            var match = TabLineRegex.Match(trimmed);

            var rowLabel = match.Success ? match.Groups["label"].Value : "";
            var unclosedAnonymousInline = match.Success && inline && rowLabel.Length == 0 && currentBlockBodies.Count > 0
                                          && !IsProseTail(StripOuterPrefix(match.Value, rowLabel), currentBlockBodies[^1])
                                          && !match.Value.EndsWith('|');
            if (unclosedAnonymousInline && currentBlockBodies.Count >= MaxGuitarStrings)
            {
                // A seventh row-like token with no label and no closing bar: nothing decides between "another string"
                // and trailing text, and accepting it would shift every string's identity. Refuse, never guess.
                ambiguous = blockAmbiguous = true;
            }

            if (ambiguousSourceLine[lineNo] && match.Success && match.Length > 3)
            {
                // Same-line boundary that nothing in the text decides ("|0---|5--- |0---|5---|"): the block this row
                // belongs to is an incomplete reading. Rows stay in it (display data), but it is flagged.
                ambiguous = blockAmbiguous = true;
            }

            if (ambiguousSourceLine[lineNo] && !(match.Success && match.Length > 3))
            {
                // The raw source line is ambiguous but the grammar emits no row for it (e.g. the fragment "D|0" of
                // "D|0 |---5---|" is too short to be a row). The diagnostic is recorded from the source line, never
                // from the success of emitting a row: the global answer is set, and the rows already read in this block
                // (or the rows directly adjacent after it, no blank line between) are an incomplete reading.
                ambiguous = blockAmbiguous = true;
            }

            if (blockAmbiguous && match.Success && match.Length > 3 && !ambiguousSourceLine[lineNo])
            {
                // Rest of a block whose boundary is unresolved: not added (the block is flagged incomplete), but it
                // does not end the block either; only a non-row line (e.g. a blank line) does.
                continue;
            }

            // A label is explicit evidence of row identity and is never discarded because of the row's length.
            // Only an UNLABELLED inline row without a closing bar is judged by width (see IsProseTail).
            if (match.Success && match.Length > 3
                && !(inline && rowLabel.Length == 0 && currentBlockBodies.Count > 0
                     && IsProseTail(StripOuterPrefix(match.Value, rowLabel), currentBlockBodies[^1])))
            {
                // Extract only the tab part to ensure vertical alignment (removes "Analyze: " prefix)
                var tabContent = match.Value;
                currentBlockLines.Add(tabContent);
                var label = match.Groups["label"].Value;
                currentBlockLabels.Add(label.Length > 0 ? label : null);
                currentBlockBodies.Add(StripOuterPrefix(tabContent, label));
            }
            else
            {
                // End of a block?
                if (currentBlockLines.Count > 0)
                {
                    EmitBlock(currentBlockLines, currentBlockLabels, currentBlockBodies, blocks, items, blockAmbiguous);
                    currentBlockLines.Clear();
                    currentBlockLabels.Clear();
                    currentBlockBodies.Clear();
                }
                else if (blockAmbiguous)
                {
                    // Rejected span with no rows read before it: the parser emits no block, but the position is kept.
                    AddBarrier(items);
                }

                // Only an ambiguous non-row line keeps the flag, for rows directly adjacent to it. Any other
                // non-row line (e.g. a blank line) ends the scope, so the flag never reaches an unrelated block.
                blockAmbiguous = ambiguousSourceLine[lineNo];
            }
        }

        // Final block
        if (currentBlockLines.Count > 0)
        {
            EmitBlock(currentBlockLines, currentBlockLabels, currentBlockBodies, blocks, items, blockAmbiguous);
        }
        else if (blockAmbiguous)
        {
            AddBarrier(items);
        }

        return (blocks, items, ambiguous);
    }

    private const int MaxGuitarStrings = 6;

    // Emits the block; when the block is rejected by shape (ProcessBlock adds nothing) while its scope is flagged, the
    // position is still recorded as a barrier.
    private static void EmitBlock(List<string> rawLines, List<string?> labels, List<string> bodies,
        List<TabBlock> blocks, List<TabReadItem> items, bool ambiguousBoundary)
    {
        var before = blocks.Count;
        ProcessBlock(rawLines, labels, bodies, blocks, ambiguousBoundary);
        if (blocks.Count > before)
        {
            items.Add(new(blocks[^1]));
        }
        else if (ambiguousBoundary)
        {
            AddBarrier(items);
        }
    }

    private static void AddBarrier(List<TabReadItem> items)
    {
        if (items.Count == 0 || items[^1].Block is not null)
        {
            items.Add(new(null));
        }
    }

    // Marks a line that started at an inline (same-line) row boundary. Not whitespace, so Trim keeps it until stripped.
    private const char InlineMark = '\u0001';

    /// <summary>
    ///     Whole-block decision for an inline row WITHOUT a closing bar ("|0---5----", "|--- end", "|120 bpm"): it is a
    ///     string of the block only if it is as wide as the row before it (closing bar not counted). A narrower or wider
    ///     token is trailing prose. Rows with a closing bar, and every newline-separated row, are never filtered.
    /// </summary>
    private static bool IsProseTail(string body, string previousBody) =>
        !body.EndsWith('|') && body.Length != previousBody.TrimEnd('|').Length;

    /// <summary>
    ///     The musical body of a row: the matched text without its optional outer prefix (string label, horizontal
    ///     whitespace after the label, one opening bar). Temporal columns are computed on bodies only, so prefix
    ///     notation can never shift them. Interior and closing bars belong to the body and are kept.
    /// </summary>
    private static string StripOuterPrefix(string matched, string label)
    {
        var start = label.Length;
        while (start < matched.Length && (matched[start] == ' ' || matched[start] == '\t'))
        {
            start++;
        }

        if (start < matched.Length && matched[start] == '|')
        {
            start++;
        }

        return matched[start..];
    }

    private static void ProcessBlock(List<string> rawLines, List<string?> labels, List<string> bodies, List<TabBlock> blocks,
        bool ambiguousBoundary)
    {
        // Raw lines are display data; columns are computed on the normalized bodies.
        var lines = bodies;
        // Heuristic: Allow single string (bass line/riff) to 8 strings.
        if (lines.Count < 1 || lines.Count > 8)
        {
            return;
        }

        var block = new TabBlock
        {
            StringCount = lines.Count,
            RawLines = [.. rawLines],
            StringLabels = [.. labels],
            AmbiguousBoundary = ambiguousBoundary
        };

        // Normalize line lengths
        var minLength = lines.Min(l => l.Length);

        // Iterate columns using a while loop to handle variable step size (1 or 2 chars)
        var i = 0;
        while (i < minLength)
        {
            var notes = new List<TabNote>();
            var isBarLineSlice = true;
            var anyDigit = false;

            // First pass: Check what we have at this column
            for (var lineIdx = 0; lineIdx < lines.Count; lineIdx++)
            {
                if (i >= lines[lineIdx].Length)
                {
                    continue; // Safety
                }

                var c = lines[lineIdx][i];
                if (c != '|' && c != '/')
                {
                    isBarLineSlice = false; // Allow / as barline sometimes? Strict | for now.
                }

                if (char.IsDigit(c))
                {
                    anyDigit = true;
                }
            }

            if (isBarLineSlice)
            {
                block.Slices.Add(new() { IsBarLine = true });
                i++;
                continue;
            }

            if (!anyDigit)
            {
                i++;
                continue;
            }

            // We have digits. Parse them.
            // Check if any string has a 2-digit number starting at i.
            var doubleDigitFound = false;
            if (i + 1 < minLength)
            {
                for (var lineIdx = 0; lineIdx < lines.Count; lineIdx++)
                {
                    if (i + 1 >= lines[lineIdx].Length)
                    {
                        continue;
                    }

                    if (char.IsDigit(lines[lineIdx][i]) && char.IsDigit(lines[lineIdx][i + 1]))
                    {
                        doubleDigitFound = true;
                        break;
                    }
                }
            }

            // Extract notes
            for (var lineIdx = 0; lineIdx < lines.Count; lineIdx++)
            {
                if (i >= lines[lineIdx].Length)
                {
                    continue;
                }

                // String Index: 0 = Bottom string in visual (Low E if standard), usually.
                // Standard Tab: Top line is High E (String 0 or 5 depending on indexing).
                // GA Standard: String 0 = Low E. Tab Line 0 = High E.
                // So StringIdx = lines.Count - 1 - lineIdx.
                var stringIdx = lines.Count - 1 - lineIdx;

                var c = lines[lineIdx][i];

                if (char.IsDigit(c))
                {
                    var fret = 0;
                    if (doubleDigitFound && i + 1 < minLength && i + 1 < lines[lineIdx].Length &&
                        char.IsDigit(lines[lineIdx][i + 1]))
                    {
                        // 2-digit number found on this string
                        var s = new string([c, lines[lineIdx][i + 1]]);
                        int.TryParse(s, out fret);
                    }
                    else
                    {
                        // Single digit
                        fret = c - '0';
                    }

                    notes.Add(new(stringIdx, fret));
                }
            }

            if (notes.Count > 0)
            {
                block.Slices.Add(new() { Notes = notes });
            }

            // Advance
            i += doubleDigitFound ? 2 : 1;
        }

        blocks.Add(block);
    }
}

/// <summary>One position of <see cref="TabTokenizer.Read" />: a musical block, or (Block is null) a rejected span.</summary>
internal readonly record struct TabReadItem(TabBlock? Block);
