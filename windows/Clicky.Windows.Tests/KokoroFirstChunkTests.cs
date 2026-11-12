using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;
using KokoroSharp;
using KokoroSharp.Core;
using KokoroSharp.Processing;

namespace Clicky.Windows.Tests;

/// <summary>How the reply's first line is cut into its first chunk (voice.kokoroFirstChunk), on the real tokenizer.</summary>
[Collection(KokoroVoices.Collection)]
public class KokoroFirstChunkTests
{
    private static readonly string LangCode = KokoroLangCodeHelper.GetLangCode(KokoroVoiceManager.GetVoice(KokoroLocalSpeaker.DefaultVoiceName));

    private static string[] Chunks(string line, KokoroFirstChunk firstChunk) =>
        [.. KokoroLocalSpeaker.SplitFirstLine(Tokenizer.Tokenize(line, LangCode), firstChunk, LangCode)
            .Select(chunk => new string(chunk.Select(token => Tokenizer.TokenToChar[token]).ToArray()).Trim())];

    [Fact]
    public void Clause_EndsTheFirstChunkAtTheFirstComma_WhereWordsCutsInsideThePhrase()
    {
        const string Line = "the Windows start button is at the bottom, in the taskbar.";

        string[] clause = Chunks(Line, KokoroFirstChunk.Clause), words = Chunks(Line, KokoroFirstChunk.Words);

        Assert.Equal(2, clause.Length);
        Assert.EndsWith(",", clause[0]); // "...at the bottom," as one clause.
        Assert.False(words[0].EndsWith(','), "the baseline cuts at about 30 tokens, inside the phrase");
    }

    [Theory]
    [InlineData("okay, the start button is the Windows logo in the taskbar.")] // A comma too early: under 10 tokens.
    [InlineData("click the X at the top right corner of the window to close it.")] // No punctuation before the end.
    public void Clause_FallsBackToWords_WithoutAClauseOf10To45Tokens(string line) =>
        Assert.Equal(Chunks(line, KokoroFirstChunk.Words), Chunks(line, KokoroFirstChunk.Clause));

    [Fact]
    public void Phrase_NeverEndsTheFirstChunkOnASmallWord_WhereWordsDoes()
    {
        const string Line = "do you want me to open the display setting for you?";

        Assert.EndsWith("ðə", Chunks(Line, KokoroFirstChunk.Words)[0]); // "...to open the | display": "the" said as a sentence end.
        string[] phrase = Chunks(Line, KokoroFirstChunk.Phrase);
        Assert.EndsWith("ˈOpᵊn", phrase[0]); // "...to open | the display setting for you?"
        Assert.StartsWith("ðə", phrase[1]);
    }

    [Fact]
    public void Line_KeepsAShortLineWhole_AndSplitsALongOneLikePhrase()
    {
        Assert.Single(Chunks("do you want me to open the display setting for you?", KokoroFirstChunk.Line));
        const string LongLine = "select your whole table first, then go to the insert tab at the top of the window and choose pivot table from the list.";
        Assert.Equal(Chunks(LongLine, KokoroFirstChunk.Phrase), Chunks(LongLine, KokoroFirstChunk.Line));
    }

    [Fact]
    public void NoChunkSplitsAWord()
    {
        foreach (KokoroFirstChunk firstChunk in Enum.GetValues<KokoroFirstChunk>())
        {
            string[] chunks = Chunks("the total is $1,249.50, about 12.5% more than March 3rd, so check the Q3 figures again.", firstChunk);
            string whole = new(Tokenizer.Tokenize("the total is $1,249.50, about 12.5% more than March 3rd, so check the Q3 figures again.", LangCode)
                .Select(token => Tokenizer.TokenToChar[token]).ToArray());
            Assert.All(chunks, chunk => Assert.Contains($" {chunk} ", $" {whole} ")); // Every cut falls on a space or punctuation.
        }
    }
}

/// <summary>Test classes that load Kokoro voices run one at a time: KokoroSharp's voice manager isn't safe to load in parallel.</summary>
public static class KokoroVoices
{
    public const string Collection = "Kokoro voices";
}

public class SpeechTextTests
{
    [Theory]
    [InlineData("the total is $1,249.50, about 12.5% more.", "the total is $1249.50, about 12.5% more.")]
    [InlineData("$1,234,567.89 in total", "$1234567.89 in total")]
    [InlineData("1,249 rows and $2,000 and $12.99", "1,249 rows and $2,000 and $12.99")] // Only dollar amounts with cents change.
    public void ADollarAmountWithCents_LosesItsThousandsCommas(string text, string spoken) =>
        Assert.Equal(spoken, KokoroLocalSpeaker.PrepareForSpeech(text));
}
