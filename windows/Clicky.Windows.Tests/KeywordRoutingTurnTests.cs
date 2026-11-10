using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Display;
using Clicky.Windows.Overlay;

namespace Clicky.Windows.Tests;

/// <summary>E12 T12.5 through the real answer path: a question picks its backend, and its walkthrough follow-ups keep it.</summary>
public class KeywordRoutingTurnTests
{
    private sealed class CountingBackend(ChatBackendKind backendKind) : ICompanionChatBackend
    {
        public int CallCount { get; private set; }
        public ChatBackendKind BackendKind => backendKind;
        public string DisplayName => backendKind.ToString();

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            CallCount++;
            return Task.FromResult("Here you go.");
        }
    }

    [Fact]
    public void AComplexQuestionGoesToCodex_ItsFollowUpStaysThere_AndASimpleOneGoesToClaude() => StaTestThread.Run(() =>
    {
        using DisplayMonitorCatalog displayMonitorCatalog = new();
        using CursorOverlayManager cursorOverlayManager = new(displayMonitorCatalog, isCursorAlwaysVisible: false);
        CountingBackend claude = new(ChatBackendKind.ClaudeCodeCli), codex = new(ChatBackendKind.CodexCli);
        ChatBackendRouter router = new(() => new JobBackendRouting
        {
            Answer = ChatBackendKind.ClaudeCodeCli, Fallback = null, Complex = ChatBackendKind.CodexCli
        }, [claude, codex]);
        TypedScreenQuestionRunner runner = new(cursorOverlayManager, displayMonitorCatalog, router, new CompanionConversationHistory());

        StaTestThread.WaitFor(runner.AnswerAsync("why is my python script throwing this error"));
        Assert.Equal((0, 1), (claude.CallCount, codex.CallCount));

        StaTestThread.WaitFor(runner.AnswerFollowUpAsync(new TurnTrigger(TurnTriggerKind.ClickedTarget, WalkthroughStep: 1)));
        Assert.Equal((0, 2), (claude.CallCount, codex.CallCount));

        StaTestThread.WaitFor(runner.AnswerAsync("where is the save button"));
        Assert.Equal((1, 2), (claude.CallCount, codex.CallCount));
    });
}
