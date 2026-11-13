using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public sealed class DictationRuleCleanupTests
{
    [Theory]
    // Fillers go, with the commas the speech model put around them.
    [InlineData("Hi Sarah, um, I wanted to follow up", "Hi Sarah, I wanted to follow up")]
    [InlineData("also uh please book the room", "Also please book the room")]
    [InlineData("um so hmm we're done", "So we're done")]
    // Stutters of short words collapse; real repeats of other words stay.
    [InlineData("the the budget looks good", "The budget looks good")]
    [InlineData("I I think it is is fine", "I think it is fine")]
    [InlineData("what we had had was enough", "What we had had was enough")]
    // Spoken layout commands.
    [InlineData("dear team new paragraph thanks for coming", "Dear team\n\nThanks for coming")]
    [InlineData("first item new line second item", "First item\nSecond item")]
    // Spoken punctuation (13 Nov test: "exclamation mark" was typed as words).
    [InlineData("this is really exciting exclamation mark", "This is really exciting!")]
    [InlineData("hello comma how are you question mark fine full stop", "Hello, how are you? Fine.")]
    [InlineData("wow exclamation point exclamation point", "Wow!!")]
    [InlineData("a period of time", "A period of time")]
    // 13 Nov test: "period" as a command, a mark the speech model doubled, a comma before a pause.
    [InlineData("what is happening period works properly", "What is happening. Works properly")]
    [InlineData("the trial period ends today", "The trial period ends today")]
    [InlineData("do you understand emotions question mark?", "Do you understand emotions?")]
    [InlineData("works properly comma", "Works properly,")]
    // "scratch that" deletes back to the sentence end.
    [InlineData("Lunch is at noon. bring a coat scratch that bring an umbrella", "Lunch is at noon. Bring an umbrella")]
    [InlineData("meet me at five scratch that", "")]
    // Capitals and a lone "i".
    [InlineData("hello. how are you? i am fine", "Hello. How are you? I am fine")]
    // Words containing filler letters are left alone.
    [InlineData("umbrella under the hummus", "Umbrella under the hummus")]
    [InlineData("", "")]
    public void Clean_AppliesTheRules(string dictated, string expected) =>
        Assert.Equal(expected, DictationRuleCleanup.Clean(dictated));

    [Fact]
    public void Clean_IsStableWhenRunAgain()
    {
        string once = DictationRuleCleanup.Clean("so um the the plan new line is ready, uh, i think");
        Assert.Equal(once, DictationRuleCleanup.Clean(once));
    }
}
