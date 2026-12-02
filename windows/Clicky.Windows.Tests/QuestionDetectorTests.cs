using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public class QuestionDetectorTests
{
    [Theory]
    // Ends with a question mark.
    [InlineData("What's the timeline for the migration?")]
    [InlineData("We ship on Friday, right?")]
    [InlineData("Okay so the budget is fifty thousand?")]
    [InlineData("What I mean is, can we ship it?")]
    [InlineData("So, um, what do you think about the pricing?")]
    // Question words, no question mark (the punctuation was missed).
    [InlineData("How does the caching layer handle invalidation")]
    [InlineData("When will the beta be ready")]
    [InlineData("Where are we on the hiring plan")]
    [InlineData("Who owns the billing service")]
    [InlineData("Which option would you pick")]
    [InlineData("Why did we drop the second vendor")]
    [InlineData("How much does the enterprise tier cost")]
    [InlineData("What’s the plan for the third quarter")]
    [InlineData("Right, so how would that scale")]
    // Auxiliary verb then a subject.
    [InlineData("Can you walk me through the architecture")]
    [InlineData("Do you have numbers on churn")]
    [InlineData("Does it support single sign-on")]
    [InlineData("Is the API rate limited")]
    [InlineData("Are there any blockers for Friday")]
    [InlineData("Have you tried the new build")]
    [InlineData("Has anyone looked at the logs")]
    [InlineData("Could we push the launch by a week")]
    [InlineData("Would you be open to a pilot")]
    [InlineData("Should we loop in legal")]
    [InlineData("Did they sign the contract")]
    [InlineData("Will that work with our current setup")]
    [InlineData("Was it worth the extra cost")]
    [InlineData("Don't you think that's risky")]
    // Requests.
    [InlineData("Any thoughts on the roadmap")]
    [InlineData("Thoughts on moving the deadline")]
    [InlineData("Tell me more about the security model.")]
    [InlineData("Walk me through how onboarding works.")]
    [InlineData("Explain the difference between the two plans.")]
    [InlineData("I'm curious how you handle refunds.")]
    public void IsQuestion_True(string text)
    {
        Assert.True(QuestionDetector.IsQuestion(text));
    }

    [Theory]
    // Short fragments and reactions.
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Right?")]
    [InlineData("Okay?")]
    [InlineData("Really?")]
    [InlineData("You know?")]
    [InlineData("Why?")]
    [InlineData("How much?")]
    [InlineData("Um, okay, right?")]
    [InlineData("Um, uh, yeah, okay.")]
    [InlineData("... ?")]
    // Check-ins and small talk.
    [InlineData("Does that make sense?")]
    [InlineData("You know what I mean?")]
    [InlineData("Can everyone see my screen?")]
    [InlineData("Can you hear me?")]
    [InlineData("How are you doing?")]
    [InlineData("So, how's it going?")]
    // Statements that open like questions.
    [InlineData("What I mean is we should wait.")]
    [InlineData("What we did last quarter worked well.")]
    [InlineData("How we handle it is up to the team.")]
    [InlineData("When I joined, the team was smaller.")]
    [InlineData("What a great demo.")]
    [InlineData("What an interesting idea.")]
    [InlineData("Will do, thanks.")]
    [InlineData("Have a good weekend, everyone.")]
    [InlineData("Should be fine by Monday.")]
    [InlineData("Can't wait to see the results.")]
    [InlineData("Don't worry about the invoice.")]
    [InlineData("Is what it is.")]
    // Plain statements.
    [InlineData("We should ship the beta on Friday.")]
    [InlineData("The numbers look good this quarter.")]
    [InlineData("I think that covers everything.")]
    [InlineData("Explained it to them yesterday.")]
    public void IsQuestion_False(string text)
    {
        Assert.False(QuestionDetector.IsQuestion(text));
    }
}
