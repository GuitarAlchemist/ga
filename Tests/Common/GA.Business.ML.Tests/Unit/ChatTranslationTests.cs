namespace GA.Business.ML.Tests.Unit;

using GA.Business.ML.Agents.Language;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

/// <summary>
/// The multilingual probe of 2026-11-29: the same 13 questions in four languages reached a
/// deterministic skill 11 times in English, 4 in French, 3 in Chinese and 0 in Arabic, and the
/// skills answered French and Chinese questions in English.
/// </summary>
[TestFixture]
public sealed class ChatTranslationTests
{
    [TestCase("What key is Am F C G in?")]
    [TestCase("With a capo on fret 3, what key does a G shape sound in?")]
    [TestCase("Cmaj7 voicings")]
    [TestCase("x32010")]
    [TestCase("Transpose C Am F G up a whole step.")]
    [TestCase("Who was Django Reinhardt and what is his guitar style known for?")]
    [TestCase("- **Dm7b5** — harmonic cost 0.60 (Δ L1=1)")]
    [TestCase("Play CΔ7 then Bø7")]
    // A lone letter of another script is a symbol, not a language (Codex on #960): the
    // Grothendieck skill glosses natural transformations as η and the classifier as Ω.
    [TestCase("A natural transformation η maps the functor F to G.")]
    [TestCase("Ω is the subobject classifier of the topos.")]
    public void LooksEnglish_English(string message) =>
        Assert.That(QueryLanguage.LooksEnglish(message), Is.True);

    [TestCase("Dans quelle tonalité est la grille Am F C G ?")]
    [TestCase("Quelles sont les notes de la gamme de Ré majeur ?")]
    [TestCase("Ré majeur ?")]
    [TestCase("Transpose C Am F G un ton plus haut.")]
    [TestCase("¿Qué notas tiene el acorde Cmaj7?")]
    [TestCase("Am F C G 这个和弦进行是什么调？")]
    [TestCase("في أي سلّم موسيقي تقع هذه الأكوردات: Am F C G؟")]
    [TestCase("Какие ноты в аккорде Cmaj7?")]
    public void LooksEnglish_OtherLanguages(string message) =>
        Assert.That(QueryLanguage.LooksEnglish(message), Is.False);

    [Test]
    public void Parse_ReadsTheJsonInsideACodeFence() =>
        Assert.That(
            LlmChatTranslator.Parse("```json\n{\"language\": \"French\", \"english\": \"What key is Am F C G in?\"}\n```"),
            Is.EqualTo(new TranslatedMessage("French", "What key is Am F C G in?")));

    [TestCase("{\"language\": \"English\", \"english\": \"What key is Am F C G in?\"}")]
    [TestCase("not json")]
    [TestCase("{\"language\": \"French\"}")]
    [TestCase("")]
    public void Parse_NoTranslation(string text) =>
        Assert.That(LlmChatTranslator.Parse(text), Is.Null);

    [Test]
    public async Task ToEnglish_EnglishMessage_CostsNoCall()
    {
        var chat = new Mock<IChatClient>(MockBehavior.Strict);
        var translator = new LlmChatTranslator(chat.Object, NullLogger<LlmChatTranslator>.Instance);

        Assert.That(await translator.ToEnglishAsync("What key is Am F C G in?"), Is.Null);
    }

    [Test]
    public async Task ToEnglish_FailedCall_LeavesTheMessageAsWritten()
    {
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));
        var translator = new LlmChatTranslator(chat.Object, NullLogger<LlmChatTranslator>.Instance);

        var toEnglish = await translator.ToEnglishAsync("Dans quelle tonalité est la grille Am F C G ?");
        var fromEnglish = await translator.FromEnglishAsync("The key is C major.", "French");

        Assert.Multiple(() =>
        {
            Assert.That(toEnglish, Is.Null);
            Assert.That(fromEnglish, Is.EqualTo("The key is C major."));
        });
    }

    // A translation cut off at the output limit would replace the whole answer with part of it
    // (Codex on #960); the answer stays in English instead.
    [Test]
    public async Task FromEnglish_TruncatedTranslation_KeepsTheAnswer()
    {
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "La tonalité est"))
            {
                FinishReason = ChatFinishReason.Length,
            });
        var translator = new LlmChatTranslator(chat.Object, NullLogger<LlmChatTranslator>.Instance);

        Assert.That(await translator.FromEnglishAsync("The key is C major.", "French"), Is.EqualTo("The key is C major."));
    }

    [Test]
    public async Task FromEnglish_AnswerAlreadyInTheUsersLanguage_CostsNoCall()
    {
        var chat = new Mock<IChatClient>(MockBehavior.Strict);
        var translator = new LlmChatTranslator(chat.Object, NullLogger<LlmChatTranslator>.Instance);

        Assert.That(await translator.FromEnglishAsync("La grille est en Do majeur.", "French"), Is.EqualTo("La grille est en Do majeur."));
    }
}
