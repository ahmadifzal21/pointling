using Clicky.Windows.Companion;

namespace Clicky.Windows.Tests;

/// <summary>The 24 questions from the 10 Nov router study (12 simple, 12 complex).</summary>
public class QuestionComplexityRuleTests
{
    [Theory]
    [InlineData("where is the save button", false)]
    [InlineData("how do I close this dialog", false)]
    [InlineData("what does this icon do", false)]
    [InlineData("where is the help menu", false)]
    [InlineData("how do I undo that", false)]
    [InlineData("what's the shortcut to copy", false)]
    [InlineData("show me my drafts", false)]
    [InlineData("how do I make this text bold", false)]
    [InlineData("which button exports a PDF", false)]
    [InlineData("how do I zoom in", false)]
    [InlineData("where do I change the font size", false)]
    [InlineData("open the settings", false)]
    [InlineData("walk me through setting up a pivot table with this data", true)]
    [InlineData("why is my python script throwing this error", true)]
    [InlineData("summarize this article and compare it with the one I read yesterday", true)]
    [InlineData("write a formula that sums column B where column A is March", true)]
    [InlineData("help me fix the CSS so this layout is centered", true)]
    [InlineData("explain what this contract clause means for me", true)]
    [InlineData("why won't docker start on this machine", true)]
    [InlineData("draft a polite reply to this email declining the invite", true)]
    [InlineData("plan the steps to migrate this database to postgres", true)]
    [InlineData("what's wrong with this chart and how should I redesign it", true)]
    [InlineData("refactor this function so it runs faster", true)]
    [InlineData("set up a github action that runs these tests on every push", true)]
    public void SortsTheStudyQuestions(string question, bool isComplex) =>
        Assert.Equal(isComplex, QuestionComplexityRule.Classify(question).IsComplex);

    [Fact]
    public void ALongQuestionIsComplex_AndTheReasonSaysWhy()
    {
        (bool isComplex, string reason) = QuestionComplexityRule.Classify("can you look at all of these numbers in the table and tell me which ones look off");

        Assert.True(isComplex);
        Assert.Equal("18 words", reason);
        Assert.Equal("\"explain\"", QuestionComplexityRule.Classify("Explain this").Reason);
    }
}
