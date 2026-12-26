namespace GA.Business.Core.Tests.Atonal;

using GA.Business.Config;
using GA.Domain.Core.Theory.Atonal;

/// <summary>
///     Holds the checked-in <c>AtonalModalFamilies.yaml</c> to the engine that generates it. #436 fixed
///     the generator but left the file as it was, so the major scale stayed labelled 7-1 for six months.
///     After a failure here, run <c>dotnet run --project Demos/AtonalModalFamiliesGenerator</c>.
/// </summary>
[TestFixture]
public class AtonalModalFamiliesArtifactTests
{
    // Counted from the pitch classes, without GA's IntervalClassVector: the engine's own vector ids once
    // carried a digit and wrote the chromatic aggregate as <1 1 1 1 0 6>.
    private static string CountIntervalClasses(string pitchClasses)
    {
        var pcs = pitchClasses.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(ParsePitchClass).ToArray();
        var counts = new int[7];
        for (var i = 0; i < pcs.Length; i++)
            for (var j = i + 1; j < pcs.Length; j++)
            {
                var interval = Math.Abs(pcs[i] - pcs[j]);
                counts[Math.Min(interval, 12 - interval)]++;
            }

        return $"<{string.Join(' ', counts.Skip(1))}>";
    }

    private static int ParsePitchClass(string token) => token switch
    {
        "T" => 10,
        "E" => 11,
        _ => int.Parse(token),
    };

    [Test]
    public void EveryFamily_CarriesTheVectorOfItsModes()
    {
        var families = AtonalModalFamiliesConfig.GetAll().ToList();

        Assert.That(families, Has.Count.EqualTo(200));
        Assert.Multiple(() =>
        {
            foreach (var family in families)
                foreach (var mode in family.Modes)
                    Assert.That(CountIntervalClasses(mode.PitchClasses), Is.EqualTo(family.IntervalClassVector), mode.PitchClasses);
        });
    }

    [Test]
    public void EveryFamily_CarriesTheCatalogueLabelsOfItsModes() =>
        Assert.Multiple(() =>
        {
            foreach (var family in AtonalModalFamiliesConfig.GetAll())
            {
                var expected = family.Modes
                    .Select(mode => ForteCatalog.GetForteNumber(new PitchClassSetId(mode.PitchClassSetId).ToPitchClassSet())?.ToString())
                    .Distinct();
                Assert.That(family.ForteNumbers, Is.EquivalentTo(expected), family.IntervalClassVector);
            }
        });

    // Textbook values (Forte 1973), independent of GA's catalogue.
    [TestCase("<0 0 1 1 1 0>", "3-11")]
    [TestCase("<0 0 4 0 0 2>", "4-28")]
    [TestCase("<0 3 2 1 4 0>", "5-35")]
    [TestCase("<0 6 0 6 0 3>", "6-35")]
    [TestCase("<2 5 4 3 6 1>", "7-35")]
    [TestCase("<4 4 8 4 4 4>", "8-28")]
    public void WellKnownFamily_HasItsTextbookLabel(string intervalClassVector, string forte) =>
        Assert.That(
            AtonalModalFamiliesConfig.TryGetByIntervalClassVector(intervalClassVector).Value.ForteNumbers,
            Is.EquivalentTo(new[] { forte }));
}
