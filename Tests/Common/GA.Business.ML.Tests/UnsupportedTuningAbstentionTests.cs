namespace GA.Business.ML.Tests;

using GA.Business.Core.Orchestration.Models;
using GA.Business.Core.Orchestration.Services;
using GA.Business.ML.Embeddings;
using GA.Business.ML.Musical.Enrichment;
using GA.Business.ML.Musical.Explanation;
using GA.Business.ML.Retrieval;
using GA.Business.ML.Tabs;
using GA.Business.ML.Wavelets;
using GA.Domain.Services.Fretboard.Analysis;
using TestInfrastructure;

/// <summary>
///     When submitted tab labels explicitly contradict the only supported tuning (Standard), the tab pipeline must
///     preserve the submission and abstain. It must not analyse or optimise standard-tuning placeholder pitches.
///     Everything runs through the real ASCII tokenizer, <see cref="TabAnalysisService" /> and the two public
///     deterministic entry points of <see cref="TabAnalysisOrchestrationService" /> (no model, no OPTIC-K index).
/// </summary>
[TestFixture]
public class UnsupportedTuningAbstentionTests
{
    // Six aligned strings, high to low. e/B/G/D silent; the two bass strings play 0 then 5.
    // Standard (low E): events [40,45] then [45,50]. Drop D (low D): [38,45] then [43,50].
    private static string Fixture(string lowLabel) => string.Join("\n",
        "e|---------|",
        "B|---------|",
        "G|---------|",
        "D|---------|",
        "A|--0---5--|",
        $"{lowLabel}|--0---5--|");

    [Test]
    public async Task AnalyzeTab_DropD_AbstainsWithDiagnosis_AndInfersNothing()
    {
        var response = await CreateOrchestration().AnalyzeTabAsync(Fixture("D"));

        AssertAbstained(response);
        Assert.That(response.NaturalLanguageAnswer, Does.Contain("D|--0---5--|"), "submitted tab/labels are preserved");
    }

    [Test]
    public async Task OptimizePath_DropD_AbstainsWithDiagnosis_NoTabNoAlternativesNoCost()
    {
        var response = await CreateOrchestration().OptimizePathAsync(Fixture("D"));

        AssertAbstained(response);
        Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
        Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("Alternative Styles"));
        Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("physical cost"));
        Assert.That(response.DebugParams?.ToString(), Does.Not.Contain("Cost"));
    }

    [Test]
    public async Task StandardControl_OnlyLowLabelChanged_StillAnalysesAndOptimises_WithIndependentStandardPitches()
    {
        var orchestration = CreateOrchestration();

        var analysis = await TestServices.CreateTabAnalysisService().AnalyzeAsync(Fixture("E"));
        Assert.That(analysis.Events.Select(e => e.Document.MidiNotes.OrderBy(m => m).ToArray()),
            Is.EqualTo(new[] { new[] { 40, 45 }, new[] { 45, 50 } }), "independent Standard MIDI: E2+A2 then A2+D3");
        Assert.That(analysis.Events.Select(e => e.Document.TuningId), Is.All.EqualTo("Standard"));

        var analyzed = await orchestration.AnalyzeTabAsync(Fixture("E"));
        Assert.That(analyzed.NaturalLanguageAnswer, Does.Contain("harmonic events"));
        Assert.That(analyzed.NaturalLanguageAnswer, Does.Not.Contain("unsupported tuning").IgnoreCase);

        var optimized = await orchestration.OptimizePathAsync(Fixture("E"));
        Assert.That(optimized.NaturalLanguageAnswer, Does.Contain("Optimized Tab"));
    }

    // ---- every label/spacing form the tokenizer accepts ---------------------------------------------------

    // {0} is the string label; the three shapes are the label/spacing forms TabTokenizer.TabLineRegex accepts.
    [TestCase("{0}|---0---|", "D", TestName = "Drop D, label then pipe")]
    [TestCase("{0}---0---|", "D", TestName = "Drop D, label without leading pipe")]
    [TestCase("{0} |---0---|", "D", TestName = "Drop D, label space pipe")]
    public async Task EveryAcceptedLabelForm_ContradictingStandard_Abstains(string rowForm, string lowLabel)
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(SixRows(rowForm, lowLabel));

        Assert.That(result.Events, Is.Empty, $"low-D label form '{rowForm}' must not yield placeholder events");
    }

    [TestCase("{0}|---0---|", TestName = "Standard, label then pipe")]
    [TestCase("{0}---0---|", TestName = "Standard, label without leading pipe")]
    [TestCase("{0} |---0---|", TestName = "Standard, label space pipe")]
    public async Task EveryAcceptedLabelForm_MatchingStandard_StillAnalyses(string rowForm)
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(SixRows(rowForm, "E"));

        Assert.That(result.Events, Has.Count.EqualTo(1));
        Assert.That(result.Events[0].Document.MidiNotes.OrderBy(m => m), Is.EqualTo(new[] { 40, 45, 50, 55, 59, 64 }));
    }

    [Test]
    public async Task OpenStringsInHyphenatedRows_DoNotTakeTheCompactShortcut_AndDiscardKnownTuning()
    {
        // Each row contains "0-0-0-0-0-0"; the compact/hyphen diagram shortcut must not hijack a real labelled block.
        const string row = "-0-0-0-0-0-0-|";
        var tab = string.Join("\n", $"e|{row}", $"B|{row}", $"G|{row}", $"D|{row}", $"A|{row}", $"D|{row}");

        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);

        Assert.That(result.Events, Is.Empty, "Drop D labels must survive; no Standard placeholder events");
    }

    [Test]
    public async Task SupportedThenUnsupportedThenSupported_AbstainsWholeProgression()
    {
        var supported = Fixture("E");
        var unsupported = Fixture("D");
        var tab = string.Join("\n\nthen\n\n", supported, unsupported, supported);

        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        Assert.That(result.Events, Is.Empty, "unsupported middle block must not be dropped and the rest reconnected");

        var response = await CreateOrchestration().AnalyzeTabAsync(tab);
        AssertAbstained(response);
    }

    [Test]
    public async Task OptimizePath_SupportedThenUnsupportedThenSupported_AbstainsWholeProgression()
    {
        var tab = string.Join("\n\nand then\n\n", Fixture("E"), Fixture("D"), Fixture("E"));

        var response = await CreateOrchestration().OptimizePathAsync(tab);

        AssertAbstained(response);
        Assert.That(response.NaturalLanguageAnswer, Does.Not.Contain("Optimized Tab"));
    }

    [Test]
    public async Task UnsupportedTuning_IsPreservedOnTheAnalysisResult()
    {
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(Fixture("D"));

        Assert.Multiple(() =>
        {
            Assert.That(result.Events, Is.Empty);
            Assert.That(result.DetectedCadence, Is.Null);
            Assert.That(result.UnsupportedTuning, Is.Not.Null);
            Assert.That(result.UnsupportedTuning!.Blocks.Single().LabelsHighToLow, Is.EqualTo(new[] { "e", "B", "G", "D", "A", "D" }));
            Assert.That(result.UnsupportedTuning.SubmittedTab, Is.EqualTo(Fixture("D")));
        });
    }

    [Test]
    public async Task UnlabelledTab_KeepsDefaultStandardConvention()
    {
        var tab = string.Join("\n", "|---0---|", "|---0---|", "|---0---|", "|---0---|", "|---0---|", "|---0---|");
        var result = await TestServices.CreateTabAnalysisService().AnalyzeAsync(tab);
        Assert.That(result.Events, Has.Count.EqualTo(1));
        Assert.That(result.Events[0].Document.TuningId, Is.EqualTo("Standard"));
    }

    [Test]
    public async Task CompactAndHyphenDiagrams_KeepWorking()
    {
        var service = TestServices.CreateTabAnalysisService();
        Assert.That((await service.AnalyzeAsync("x02210")).Events, Has.Count.EqualTo(1));
        Assert.That((await service.AnalyzeAsync("x-0-2-2-1-0")).Events, Has.Count.EqualTo(1));
    }

    // ---- helpers -------------------------------------------------------------------------------------------

    private static string SixRows(string rowForm, string lowLabel) => string.Join("\n",
        string.Format(rowForm, "e"), string.Format(rowForm, "B"), string.Format(rowForm, "G"),
        string.Format(rowForm, "D"), string.Format(rowForm, "A"), string.Format(rowForm, lowLabel));

    internal static void AssertAbstained(ChatResponse response)
    {
        var text = response.NaturalLanguageAnswer;
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("unsupported tuning").IgnoreCase, "explicit diagnosis");
            Assert.That(response.Candidates, Is.Empty, "no inferred chords");
            Assert.That(text, Does.Not.Contain("harmonic events"), "no analysis claim");
            Assert.That(text, Does.Not.Contain("Harmonic Motion"));
            Assert.That(text, Does.Not.Contain("Key Drift"));
            Assert.That(text, Does.Not.Contain("Ergonomic"));
            Assert.That(text, Does.Not.Contain("Style Prediction"));
            Assert.That(text, Does.Not.Contain("40").And.Not.Contain("45-50"), "no standard placeholder pitches");
        });
    }

    internal static TabAnalysisOrchestrationService CreateOrchestration()
    {
        var generator = TestServices.CreateGenerator();
        var index = TestServices.CreateTempIndex();
        var solver = TestServices.CreateAdvancedTabSolver(index);
        var signal = new ProgressionSignalService();
        var presenter = new TabPresentationService(
            new VoicingExplanationService(new ModalFlavorService()),
            signal,
            new StyleClassifierService(new ProgressionEmbeddingService(signal, new WaveletTransformService())));

        return new TabAnalysisOrchestrationService(
            TestServices.CreateTabAnalysisService(),
            solver,
            new AlternativeFingeringService(solver),
            generator,
            new ModulationAnalyzer(generator),
            new NextChordSuggestionService(new SpectralRetrievalService(index), new PhysicalCostService()),
            presenter);
    }
}
