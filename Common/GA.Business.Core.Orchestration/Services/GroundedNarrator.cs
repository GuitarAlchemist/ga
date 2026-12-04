namespace GA.Business.Core.Orchestration.Services;

using GA.Business.Core.Orchestration.Abstractions;
using GA.Business.Core.Orchestration.Clients;
using GA.Business.Core.Orchestration.Models;
using GA.Business.ML.Notation;
using Microsoft.Extensions.Logging;

/// <summary>
/// Narrator that writes natural language responses through <see cref="ITextGenerator"/> (the chat client).
/// Falls back to simple formatting if generation fails.
/// </summary>
public class GroundedNarrator(
    ResponseValidator validator,
    ITextGenerator generator,
    ILogger<GroundedNarrator> logger) : IGroundedNarrator
{
    public async Task<string> NarrateAsync(string query, IReadOnlyList<CandidateVoicing> candidates)
    {
        string prompt = GroundedPromptBuilder.Build(query, candidates);

        try
        {
            var response   = await generator.GenerateAsync(prompt, temperature: 0.7f, numPredict: 512);
            var validation = validator.Validate(response, candidates);
            return validation.CleanedMessage;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Narrator] Generation failed, using fallback formatting");
            return FormatFallback(query, candidates);
        }
    }

    private static string FormatFallback(string query, IReadOnlyList<CandidateVoicing> candidates)
    {
        if (candidates.Count == 0)
            return "No matching voicings found in the database.";

        List<string> lines = [$"Found {candidates.Count} voicing(s) for '{query}':"];

        foreach (var c in candidates.Take(5))
        {
            lines.Add($"  • {c.DisplayName} ({c.Shape}) - Score: {c.Score:F2}");
            if (PlayableNotationFormatter.TryFormatChordDiagramAsMarkdownFence(c.Shape) is { } notation)
                lines.Add(notation);

            if (!string.IsNullOrWhiteSpace(c.ExplanationText))
                lines.Add($"    {c.ExplanationText}");
        }

        return string.Join("\n", lines);
    }
}
