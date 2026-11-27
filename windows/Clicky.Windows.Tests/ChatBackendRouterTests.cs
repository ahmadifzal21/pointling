using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.Tests;

public class ChatBackendRouterTests
{
    private static readonly CompanionChatRequest SampleRequest = new("system", [], [], "hello");

    [Fact]
    public async Task RoutesTheAnswerToItsConfiguredBackend()
    {
        const ChatBackendKind expectedBackend = ChatBackendKind.CodexCli;
        var backends = AllBackends();
        var router = new ChatBackendRouter(() => new JobBackendRouting
        {
            Answer = expectedBackend, Fallback = ChatBackendKind.ClaudeCodeCli
        }, backends);

        RoutedChatResponse response = await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None);

        Assert.Equal(expectedBackend, response.AnsweringBackendKind);
        Assert.Equal($"reply from {expectedBackend}", response.ResponseText);
        Assert.Equal([expectedBackend], backends.Where(backend => backend.CallCount > 0).Select(backend => backend.BackendKind));
    }

    [Fact]
    public async Task RoutingIsReadPerRequest()
    {
        var routing = new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli };
        var router = new ChatBackendRouter(() => routing, AllBackends());
        Assert.Equal(ChatBackendKind.ClaudeCodeCli, (await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, default)).AnsweringBackendKind);

        routing.Answer = ChatBackendKind.CodexCli;

        Assert.Equal(ChatBackendKind.CodexCli, (await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, default)).AnsweringBackendKind);
    }

    [Fact]
    public async Task FailedBackendFallsBackExactlyOnce()
    {
        var backends = AllBackends(failing: ChatBackendKind.ClaudeCodeCli);
        var router = new ChatBackendRouter(() => new JobBackendRouting { Fallback = ChatBackendKind.CodexCli }, backends);

        RoutedChatResponse response = await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None);

        Assert.Equal(ChatBackendKind.CodexCli, response.AnsweringBackendKind);
        Assert.Equal([1, 1, 0], backends.Select(backend => backend.CallCount));
        Assert.False(backends[0].LastRequest!.IsFallback);
        Assert.True(backends[1].LastRequest!.IsFallback); // So Codex answers without web search.
    }

    [Fact]
    public async Task BothFailing_ReportsBothErrorsWithoutAThirdTry()
    {
        var backends = AllBackends(failing: [ChatBackendKind.ClaudeCodeCli, ChatBackendKind.CodexCli]);
        var router = new ChatBackendRouter(() => new JobBackendRouting { Fallback = ChatBackendKind.CodexCli }, backends);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None));

        Assert.Equal("ClaudeCodeCli broke. Fallback CodexCli display also failed: CodexCli broke.", exception.Message);
        Assert.Equal([1, 1, 0], backends.Select(backend => backend.CallCount));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ChatBackendKind.ClaudeCodeCli)]
    public async Task NoFallbackOrSameBackend_RethrowsOriginalError(ChatBackendKind? fallback)
    {
        var backends = AllBackends(failing: ChatBackendKind.ClaudeCodeCli);
        var router = new ChatBackendRouter(() => new JobBackendRouting { Fallback = fallback }, backends);

        var exception = await Assert.ThrowsAsync<TimeoutException>(() =>
            router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None));

        Assert.Equal("ClaudeCodeCli broke.", exception.Message);
        Assert.Equal([1, 0, 0], backends.Select(backend => backend.CallCount));
    }

    [Fact]
    public async Task CallerCancellation_DoesNotTriggerFallback()
    {
        using var cancellationSource = new CancellationTokenSource();
        var backends = AllBackends();
        backends[0].OnCall = () => { cancellationSource.Cancel(); throw new OperationCanceledException(cancellationSource.Token); };
        var router = new ChatBackendRouter(() => new JobBackendRouting { Fallback = ChatBackendKind.CodexCli }, backends);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, cancellationSource.Token));
        Assert.Equal(0, backends[1].CallCount);
    }

    [Fact]
    public async Task MissingBackend_IsAnErrorThatCanFallBack()
    {
        var codex = new FakeChatBackend(ChatBackendKind.CodexCli);
        var router = new ChatBackendRouter(() => new JobBackendRouting { Fallback = ChatBackendKind.CodexCli }, [codex]);

        Assert.Equal(ChatBackendKind.CodexCli, (await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, default)).AnsweringBackendKind);
    }

    [Fact]
    public async Task FailureAfterTextHasStreamed_DoesNotFallBack_SoNothingIsSaidTwice()
    {
        var backends = AllBackends();
        backends.Single(backend => backend.BackendKind == ChatBackendKind.ClaudeCodeCli).OnCallWithDelta = onTextDelta =>
        {
            onTextDelta?.Invoke("first words ");
            throw new InvalidOperationException("stream broke");
        };
        var router = new ChatBackendRouter(() => new JobBackendRouting
        {
            Answer = ChatBackendKind.ClaudeCodeCli, Fallback = ChatBackendKind.CodexCli
        }, backends);
        List<string> deltas = [];

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None, deltas.Add));

        Assert.Equal("stream broke", exception.Message);
        Assert.Equal(["first words "], deltas);
        Assert.Equal(0, backends.Single(backend => backend.BackendKind == ChatBackendKind.CodexCli).CallCount);
    }

    [Fact]
    public async Task FailureBeforeAnyText_StillFallsBack_AndTheFallbackStreams()
    {
        var backends = AllBackends(ChatBackendKind.ClaudeCodeCli);
        backends.Single(backend => backend.BackendKind == ChatBackendKind.CodexCli).OnCallWithDelta =
            onTextDelta => onTextDelta?.Invoke("from the fallback");
        var router = new ChatBackendRouter(() => new JobBackendRouting
        {
            Answer = ChatBackendKind.ClaudeCodeCli, Fallback = ChatBackendKind.CodexCli
        }, backends);
        List<string> deltas = [];

        RoutedChatResponse response = await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None, deltas.Add);

        Assert.Equal(ChatBackendKind.CodexCli, response.AnsweringBackendKind);
        Assert.Equal(["from the fallback"], deltas);
    }

    [Fact]
    public void Prestart_GoesToTheBackendTheJobIsRoutedTo_AndDiscardReachesEveryBackend()
    {
        var backends = AllBackends();
        var router = new ChatBackendRouter(() => new JobBackendRouting { Answer = ChatBackendKind.CodexCli }, backends);

        router.Prestart(CompanionJobKind.Answer, "system", []);
        router.DiscardPrestarted();

        Assert.Equal([ChatBackendKind.CodexCli], backends.Where(backend => backend.PrestartCount > 0).Select(backend => backend.BackendKind));
        Assert.All(backends, backend => Assert.Equal(1, backend.DiscardCount));
    }

    [Theory]
    [InlineData("where is the save button", ChatBackendKind.ClaudeCodeCli)]
    [InlineData("write a formula that sums column B where column A is March", ChatBackendKind.CodexCli)]
    public void ChooseBackendForQuestion_SendsComplexQuestionsToTheComplexBackend(string question, ChatBackendKind expected)
    {
        var router = new ChatBackendRouter(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Complex = ChatBackendKind.CodexCli },
            AllBackends());

        Assert.Equal(expected, router.ChooseBackendForQuestion(question));
    }

    [Fact]
    public void ChooseBackendForQuestion_CountsWordsAgainstTheConfiguredLength()
    {
        var router = new ChatBackendRouter(() => new JobBackendRouting
        {
            Answer = ChatBackendKind.ClaudeCodeCli, Complex = ChatBackendKind.CodexCli, ComplexWordCount = 3
        }, AllBackends());

        Assert.Equal(ChatBackendKind.CodexCli, router.ChooseBackendForQuestion("where is the save button"));
        Assert.Equal(ChatBackendKind.ClaudeCodeCli, router.ChooseBackendForQuestion("open settings"));
    }

    [Theory]
    [InlineData(null, "why is this broken")] // Routing off.
    [InlineData(ChatBackendKind.ClaudeCodeCli, "why is this broken")] // Complex is the Answer backend: nothing to choose.
    [InlineData(ChatBackendKind.CodexCli, "")] // A follow-up has no question.
    public void ChooseBackendForQuestion_IsNullWhenThereIsNothingToRoute(ChatBackendKind? complex, string question)
    {
        var router = new ChatBackendRouter(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Complex = complex }, AllBackends());

        Assert.Null(router.ChooseBackendForQuestion(question));
    }

    [Fact]
    public async Task ARoutedBackendThatFails_FallsBackToTheAnswerBackend_WhenTheFallbackIsTheSameOne()
    {
        var backends = AllBackends(ChatBackendKind.CodexCli);
        var router = new ChatBackendRouter(() => new JobBackendRouting
        {
            Answer = ChatBackendKind.ClaudeCodeCli, Fallback = ChatBackendKind.CodexCli, Complex = ChatBackendKind.CodexCli
        }, backends);

        RoutedChatResponse response = await router.GetResponseAsync(CompanionJobKind.Answer, SampleRequest, CancellationToken.None,
            backendOverride: ChatBackendKind.CodexCli);

        Assert.Equal(ChatBackendKind.ClaudeCodeCli, response.AnsweringBackendKind);
    }

    [Fact]
    public void WhileRoutingIsOn_BothBackendsArePrestarted_AndTheUnchosenOneIsDiscarded()
    {
        var backends = AllBackends();
        var router = new ChatBackendRouter(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Complex = ChatBackendKind.CodexCli },
            backends);

        router.Prestart(CompanionJobKind.Answer, "system", []);
        router.DiscardPrestarted(keep: ChatBackendKind.CodexCli);

        Assert.Equal([ChatBackendKind.ClaudeCodeCli, ChatBackendKind.CodexCli],
            backends.Where(backend => backend.PrestartCount > 0).Select(backend => backend.BackendKind));
        Assert.Equal(0, backends.Single(backend => backend.BackendKind == ChatBackendKind.CodexCli).DiscardCount);
        Assert.Equal(1, backends.Single(backend => backend.BackendKind == ChatBackendKind.ClaudeCodeCli).DiscardCount);
    }

    [Fact]
    public void WhileRoutingIsOn_ThePressStartsLoadingTheClassifier_AndItDecidesQuestionsWithoutAKeyword()
    {
        int classifierRequests = 0;
        QuestionEmbeddingClassifier classifier = new(question => question.Contains("rewrite") ? [1f, 0f] : [0f, 1f],
            [("rewrite this", true), ("open that", false)]);
        var router = new ChatBackendRouter(() => new JobBackendRouting { Answer = ChatBackendKind.ClaudeCodeCli, Complex = ChatBackendKind.CodexCli },
            AllBackends(), () => { classifierRequests++; return classifier; });

        router.Prestart(CompanionJobKind.Answer, "system", []);

        Assert.Equal(1, classifierRequests);
        Assert.Equal(ChatBackendKind.CodexCli, router.ChooseBackendForQuestion("rewrite my bio")); // 3 words: the word count says simple.
    }

    private static FakeChatBackend[] AllBackends(params ChatBackendKind[] failing) =>
        Enum.GetValues<ChatBackendKind>().Select(kind => new FakeChatBackend(kind)
        {
            OnCall = failing.Contains(kind) ? () => throw new TimeoutException($"{kind} broke.") : null
        }).ToArray();

    private sealed class FakeChatBackend(ChatBackendKind backendKind) : ICompanionChatBackend
    {
        public int CallCount { get; private set; }
        public CompanionChatRequest? LastRequest { get; private set; }
        public Action? OnCall { get; set; }
        public Action<Action<string>?>? OnCallWithDelta { get; set; }
        public int PrestartCount { get; private set; }
        public int DiscardCount { get; private set; }
        public void Prestart(string systemPrompt, IReadOnlyList<LabeledScreenshotImage> screenshots) => PrestartCount++;
        public void DiscardPrestarted() => DiscardCount++;
        public ChatBackendKind BackendKind => backendKind;
        public string DisplayName => $"{backendKind} display";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            CallCount++;
            LastRequest = companionChatRequest;
            OnCall?.Invoke();
            OnCallWithDelta?.Invoke(onTextDelta);
            return Task.FromResult($"reply from {backendKind}");
        }
    }
}
