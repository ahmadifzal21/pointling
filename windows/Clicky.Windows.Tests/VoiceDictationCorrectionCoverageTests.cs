using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Clicky.Windows.Logging;
using Clicky.Windows.Voice;
using LLama.Native;
using Microsoft.AI.Foundry.Local;

namespace Clicky.Windows.Tests;

/// <summary>
/// The dictation correctors (GGUF through LLamaSharp, Foundry Local) with the download served by a fake server into a temp
/// folder and the models faked, plus the guard and the polish step that use them.
/// </summary>
public sealed class VoiceDictationCorrectionCoverageTests : IDisposable
{
    private readonly string temporaryModelsFolderPath = Path.Combine(Path.GetTempPath(), "ClickyTests", Guid.NewGuid().ToString("N"), "models");

    public void Dispose()
    {
        string temporaryRootPath = Path.GetDirectoryName(temporaryModelsFolderPath)!;
        if (Directory.Exists(temporaryRootPath)) Directory.Delete(temporaryRootPath, recursive: true);
    }

    // ---- DictationCorrectors / DictationPrompt ----

    [Fact]
    public void Create_RunsAKnownGgufModelThroughLLamaSharp_AndAnyOtherAliasThroughFoundry()
    {
        using IDictationCorrector fastPcModel = DictationCorrectors.Create("Qwen2.5-1.5B-GGUF");
        using IDictationCorrector foundry = DictationCorrectors.Create("phi-4-mini");
        using IDictationCorrector removedGguf = DictationCorrectors.Create("gemma-3-4b"); // Not a GGUF any more: only a Foundry alias.

        GgufDictationCorrector gguf = Assert.IsType<GgufDictationCorrector>(fastPcModel);
        Assert.Equal("Qwen2.5-1.5B-GGUF", gguf.Name);
        Assert.Equal(Path.Combine(ModelFileDownload.ModelsFolderPath, "qwen2.5-1.5b-instruct-q4_k_m.gguf"), gguf.ModelFilePath);
        Assert.IsType<FoundryDictationCorrector>(removedGguf);
        Assert.False(gguf.IsReady);
        Assert.Equal("phi-4-mini", Assert.IsType<FoundryDictationCorrector>(foundry).Name);
        Assert.False(foundry.IsReady);
    }

    [Theory]
    [InlineData("qwen3-0.6b", true)]
    [InlineData("SmolLM3-3B", true)]
    [InlineData("phi-4-mini", false)]
    public void FoundryInstructions_TellThinkingModelsNotToThink(string alias, bool expectsNoThink)
    {
        string instructions = FoundryDictationCorrector.InstructionsFor(alias);

        Assert.StartsWith(DictationPrompt.Instructions, instructions);
        Assert.Equal(expectsNoThink, instructions.EndsWith(" /no_think"));
    }

    // ---- DictationCorrectionGuard ----

    [Theory]
    [InlineData("there", "the there")] // A small word added before every heard word: a tail-or-head insertion.
    [InlineData("you can go", "you can't go")] // A negative contraction is not a heard word.
    [InlineData("meet friday", "<think>hmm</think>")] // Only a thought: nothing left.
    public void Guard_RefusesAnOutputThatAddsWhatWasntSaid(string phrase, string modelOutput)
    {
        Assert.Null(DictationCorrectionGuard.Accept(phrase, modelOutput));
    }

    // A correction that drops a negative or writes a number that wasn't said flips the meaning, and is refused.
    [Theory]
    [InlineData("i do not agree", "I do agree.")]
    [InlineData("i never said that", "I said that.")]
    [InlineData("it cannot wait", "It can wait.")]
    [InlineData("we don't go", "We go.")]
    [InlineData("transfer ten dollars", "Transfer 1000 dollars.")]
    [InlineData("pay twenty dollars", "Pay 25 dollars.")]
    [InlineData("the total was twenty eleven", "The total was 31.")] // "eleven" after a ten isn't added to it.
    [InlineData("call nine one one", "Call 912.")] // Digits said one by one, but not these.
    public void Guard_RefusesACorrectionThatDropsANegativeOrChangesANumber(string phrase, string modelOutput)
    {
        Assert.Null(DictationCorrectionGuard.Accept(phrase, modelOutput));
    }

    [Theory]
    [InlineData("pay twenty five dollars", "Pay 25 dollars.")] // A ten and a unit.
    [InlineData("pay twenty dollars", "Pay 20 dollars.")] // A ten before a word that isn't a number.
    [InlineData("the score was twenty zero", "The score was 20 0.")] // "zero" after a ten stays its own number.
    [InlineData("we were forty", "We were 40.")] // A ten at the end.
    [InlineData("i will not go at 5", "I will not go at 5.")] // A negative kept, digits as heard.
    [InlineData("the api returns a four oh four", "The API returns a 404.")] // Digits said one by one (bench, 5 Dec).
    [InlineData("call nine one one", "Call 911.")]
    public void Guard_AcceptsNumbersAsSaid_AndKeptNegatives(string phrase, string modelOutput)
    {
        Assert.Equal(modelOutput, DictationCorrectionGuard.Accept(phrase, modelOutput));
    }

    [Fact]
    public void Guard_AcceptsAContractionOfAHeardWord_AndNumbers()
    {
        Assert.Equal("You're up at 7.", DictationCorrectionGuard.Accept("uh you are up at 7", "\"You're up at 7.\""));
    }

    // ---- DictationPolish ----

    [Fact]
    public async Task Polish_KeepsThePhrase_WithNoReadyCorrectorOrNoTime()
    {
        FakeCorrector notReady = new(_ => Task.FromResult("Hello.")) { IsReady = false };
        FakeCorrector ready = new(_ => Task.FromResult("Hello."));

        Assert.Equal("hello", await DictationPolish.PolishAsync(null, "hello", TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Equal("hello", await DictationPolish.PolishAsync(notReady, "hello", TimeSpan.FromSeconds(1), CancellationToken.None));
        Assert.Equal("hello", await DictationPolish.PolishAsync(ready, "hello", TimeSpan.Zero, CancellationToken.None));
        Assert.Empty(ready.Phrases);
    }

    [Fact]
    public async Task Polish_UsesAnAcceptedCorrection_AndKeepsThePhraseForARejectedOne_WithTheTextLoggedWhenAsked()
    {
        bool logTextBefore = ClickyLogFile.LogText;
        ClickyLogFile.LogText = true;
        try
        {
            FakeCorrector corrector = new(phrase => Task.FromResult(phrase == "um hello there" ? "Hello there." : "Paris."));

            Assert.Equal("Hello there.", await DictationPolish.PolishAsync(corrector, "um hello there", TimeSpan.FromSeconds(5), CancellationToken.None));
            Assert.Equal("what is the capital", await DictationPolish.PolishAsync(corrector, "what is the capital", TimeSpan.FromSeconds(5), CancellationToken.None));
        }
        finally
        {
            ClickyLogFile.LogText = logTextBefore;
        }
    }

    [Fact]
    public async Task Polish_KeepsThePhrase_WhenTheCorrectorFailsOrRunsOutOfTime()
    {
        FakeCorrector failing = new(_ => throw new InvalidOperationException("model crashed"));
        FakeCorrector slow = new(async _ => { await Task.Delay(Timeout.Infinite, FakeCorrector.CurrentCancellationToken.Value); return "never"; });

        Assert.Equal("hello", await DictationPolish.PolishAsync(failing, "hello", TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal("hello", await DictationPolish.PolishAsync(slow, "hello", TimeSpan.FromMilliseconds(30), CancellationToken.None));
    }

    [Fact]
    public async Task Polish_PassesTheCallersCancellationOn()
    {
        FakeCorrector slow = new(async _ => { await Task.Delay(Timeout.Infinite, FakeCorrector.CurrentCancellationToken.Value); return "never"; });
        using CancellationTokenSource callerCancellation = new();

        Task<string> polishing = DictationPolish.PolishAsync(slow, "hello", TimeSpan.FromSeconds(30), callerCancellation.Token);
        callerCancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => polishing);
    }

    // ---- GgufDictationCorrector ----

    private static readonly byte[] FakeGgufBytes = [0x47, 0x47, 0x55, 0x46, 1, 2, 3, 4];
    private static readonly string FakeGgufSha256 = Convert.ToHexString(SHA256.HashData(FakeGgufBytes)).ToLowerInvariant();

    private static GgufDictationCorrector.GgufModel FakeGgufModel() => new("someone/tiny-GGUF", "0123abc", "tiny-Q4_K_M.gguf", FakeGgufSha256);

    /// <summary>A loaded model that records what it was asked and answers with <paramref name="reply"/>'s pieces.</summary>
    private sealed class FakeGgufModelRun(Func<string, CancellationToken, IAsyncEnumerable<string>> reply)
    {
        public List<string> LoadedFilePaths { get; } = [];
        public List<string> Prompts { get; } = [];
        public List<IReadOnlyList<(string Role, string Text)>> TemplatedMessages { get; } = [];
        public int ReleaseCount { get; private set; }

        public Task<GgufInference> LoadAsync(string modelFilePath, CancellationToken cancellationToken)
        {
            lock (LoadedFilePaths) LoadedFilePaths.Add(modelFilePath);
            return Task.FromResult(new GgufInference((prompt, inferenceCancellationToken) =>
            {
                lock (Prompts) Prompts.Add(prompt);
                return reply(prompt, inferenceCancellationToken);
            }, messages =>
            {
                lock (TemplatedMessages) TemplatedMessages.Add(messages);
                return "TEMPLATE:" + messages[^1].Text;
            }, () => ReleaseCount++));
        }
    }

    private static async IAsyncEnumerable<string> Pieces(params string[] pieces)
    {
        foreach (string piece in pieces)
        {
            await Task.Yield();
            yield return piece;
        }
    }

    private GgufDictationCorrector CreateGgufCorrector(FakeGgufModelRun modelRun, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> serve) =>
        new("tiny", FakeGgufModel(), temporaryModelsFolderPath, new HttpClient(new FakeModelServer(serve)), modelRun.LoadAsync);

    private static Task<HttpResponseMessage> ServeFakeGguf(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeGgufBytes) });

    /// <summary>Statuses as they come; <see cref="Settled"/> completes on "ready" or "failed".</summary>
    private sealed class StatusRecorder
    {
        public List<string> Statuses { get; } = [];
        public TaskCompletionSource<string> Settled { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StatusRecorder(IDictationCorrector corrector) => corrector.StatusChanged += status =>
        {
            lock (Statuses) Statuses.Add(status);
            if (status.Contains("ready") || status.Contains("failed")) Settled.TrySetResult(status);
        };

        public async Task<string> WaitAsync()
        {
            string status = await Settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Settled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            return status;
        }
    }

    [Fact]
    public async Task Gguf_DownloadsThePinnedFile_LoadsIt_WarmsUp_AndCorrectsThroughItsChatTemplate()
    {
        FakeGgufModelRun modelRun = new((_, _) => Pieces("Hello", " there.", "<|im_end|>", "<end_of_turn>"));
        List<Uri> requestedUris = [];
        using GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, (request, cancellationToken) =>
        {
            requestedUris.Add(request.RequestUri!);
            return ServeFakeGguf(request, cancellationToken);
        });
        StatusRecorder statuses = new(corrector);

        Assert.False(corrector.IsReady);
        await Assert.ThrowsAsync<InvalidOperationException>(() => corrector.CorrectAsync("too soon", CancellationToken.None));
        corrector.Prepare();
        corrector.Prepare(); // Already loading: no second load.
        Assert.Equal("Correction model ready.", await statuses.WaitAsync());

        Assert.True(corrector.IsReady);
        Assert.Equal("https://huggingface.co/someone/tiny-GGUF/resolve/0123abc/tiny-Q4_K_M.gguf", Assert.Single(requestedUris).ToString());
        Assert.Equal([Path.Combine(temporaryModelsFolderPath, "tiny-Q4_K_M.gguf")], modelRun.LoadedFilePaths);
        Assert.Equal(["Downloading correction model: 100%", "Loading correction model...", "Correction model ready."], statuses.Statuses);
        Assert.Equal("Hello there.", await corrector.CorrectAsync("um hello there", CancellationToken.None));

        // The warm-up and the phrase each went through the model's template: instructions, the examples, then the phrase.
        Assert.Equal(["TEMPLATE:uh hello there", "TEMPLATE:um hello there"], modelRun.Prompts);
        IReadOnlyList<(string Role, string Text)> messages = modelRun.TemplatedMessages[^1];
        Assert.Equal(("system", DictationPrompt.Instructions), messages[0]);
        Assert.Equal(1 + 2 * DictationPrompt.Examples.Length + 1, messages.Count);
        Assert.Equal(("user", DictationPrompt.Examples[0].Heard), messages[1]);
        Assert.Equal(("assistant", DictationPrompt.Examples[0].Cleaned), messages[2]);
        Assert.Equal(("user", "um hello there"), messages[^1]);
    }

    [Fact]
    public async Task Gguf_AlreadyDownloaded_LoadsWithoutARequest()
    {
        FakeGgufModelRun modelRun = new((_, _) => Pieces("Hi."));
        File.WriteAllBytes(CreateModelsFolderFile("tiny-Q4_K_M.gguf"), FakeGgufBytes); // Already downloaded: no request.
        using GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, (_, _) => throw new InvalidOperationException("no download expected"));
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();
        Assert.Equal("Correction model ready.", await statuses.WaitAsync());

        Assert.Equal("Hi.", await corrector.CorrectAsync("hi", CancellationToken.None));
        Assert.DoesNotContain(statuses.Statuses, status => status.StartsWith("Downloading"));
    }

    [Fact]
    public async Task Gguf_AFileThatDoesntMatchItsHash_IsDeletedAndReported_AndTheNextPrepareDownloadsItAgain()
    {
        string modelFilePath = CreateModelsFolderFile("tiny-Q4_K_M.gguf");
        File.WriteAllBytes(modelFilePath, [9, 9, 9]); // A corrupt file from an earlier run.
        FakeGgufModelRun modelRun = new((_, _) => Pieces("Hi."));
        using GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, ServeFakeGguf);
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();
        Assert.Equal("Correction model failed to load (tiny-Q4_K_M.gguf doesn't match its expected hash.); dictation uses rules only.",
            await statuses.WaitAsync());
        Assert.False(File.Exists(modelFilePath));
        Assert.False(corrector.IsReady);
        Assert.Empty(modelRun.LoadedFilePaths);

        corrector.Prepare();
        Assert.Equal("Correction model ready.", await statuses.WaitAsync());
        Assert.Equal(FakeGgufBytes, File.ReadAllBytes(modelFilePath));
    }

    [Fact]
    public async Task Gguf_AWarmUpThatFails_LeavesTheCorrectorNotReady()
    {
        FakeGgufModelRun modelRun = new((_, _) => throw new InvalidOperationException("GPU lost"));
        using GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, ServeFakeGguf);
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();

        Assert.Equal("Correction model failed to load (GPU lost); dictation uses rules only.", await statuses.WaitAsync());
        Assert.False(corrector.IsReady);
        await Assert.ThrowsAsync<InvalidOperationException>(() => corrector.CorrectAsync("hello", CancellationToken.None));
    }

    [Fact]
    public async Task Gguf_DisposedWhileDownloading_StopsQuietly()
    {
        TaskCompletionSource requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource requestEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeGgufModelRun modelRun = new((_, _) => Pieces("Hi."));
        GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, async (_, cancellationToken) =>
        {
            requestStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                requestEnded.TrySetResult();
            }
        });
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        corrector.Dispose();
        await requestEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50); // Lets the load's catch run.

        lock (statuses.Statuses) Assert.Empty(statuses.Statuses);
        Assert.Empty(modelRun.LoadedFilePaths);
    }

    [Fact]
    public async Task Gguf_Dispose_ReleasesTheModel_ButNotInTheMiddleOfACorrection()
    {
        TaskCompletionSource holdReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int inferenceCount = 0;
        FakeGgufModelRun modelRun = new((_, _) => Interlocked.Increment(ref inferenceCount) == 1 ? Pieces("Hi.") : HeldPieces(holdReply.Task));
        GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, ServeFakeGguf);
        StatusRecorder statuses = new(corrector);
        corrector.Prepare();
        await statuses.WaitAsync();

        Task<string> correcting = corrector.CorrectAsync("hello", CancellationToken.None);
        corrector.Dispose();
        Assert.Equal(0, modelRun.ReleaseCount); // Mid-correction: left to Clicky's exit.
        Assert.False(corrector.IsReady);
        holdReply.SetResult();
        Assert.Equal("Held.", await correcting.WaitAsync(TimeSpan.FromSeconds(10)));

        GgufDictationCorrector idleCorrector = CreateGgufCorrector(modelRun, ServeFakeGguf);
        StatusRecorder idleStatuses = new(idleCorrector);
        idleCorrector.Prepare();
        await idleStatuses.WaitAsync();
        idleCorrector.Dispose();
        Assert.Equal(1, modelRun.ReleaseCount);
    }

    private static async IAsyncEnumerable<string> HeldPieces(Task hold)
    {
        await hold;
        yield return "Held.";
    }

    /// <summary>Polls <paramref name="condition"/> (a background load has no other signal when nobody listens to its statuses).</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10);
        }
        await Task.Delay(100); // The status line right after the condition.
    }

    [Fact]
    public async Task Gguf_LoadsAndRetries_WithNobodyListeningForStatuses()
    {
        string modelFilePath = CreateModelsFolderFile("tiny-Q4_K_M.gguf");
        File.WriteAllBytes(modelFilePath, [9, 9, 9]);
        FakeGgufModelRun modelRun = new((_, _) => Pieces("Hi."));
        using GgufDictationCorrector corrector = CreateGgufCorrector(modelRun, ServeFakeGguf);

        corrector.Prepare();
        await WaitUntilAsync(() => !File.Exists(modelFilePath)); // Refused for its hash.
        await WaitUntilAsync(() =>
        {
            corrector.Prepare(); // Starts a load only once the last one has failed.
            return corrector.IsReady && modelRun.Prompts.Count == 1;
        });

        Assert.Equal(FakeGgufBytes, File.ReadAllBytes(modelFilePath));
    }

    [Fact]
    public async Task Foundry_LoadsAndRetries_WithNobodyListeningForStatuses()
    {
        FakeFoundryModel model = new("phi-4-mini", DeviceType.CPU);
        int primingCount = 0;
        FakeChats chats = new(messages => messages[0].Role == "system" && Interlocked.Increment(ref primingCount) == 1
            ? throw new InvalidOperationException("context too small") : "ok");
        using FoundryDictationCorrector corrector = new("phi-4-mini", (_, _) => Task.FromResult<IModel?>(model), chats.Open);

        corrector.Prepare();
        await WaitUntilAsync(() => chats.Opened is [{ IsReleased: true }]);
        await WaitUntilAsync(() =>
        {
            corrector.Prepare();
            return chats.Opened.Count == 2 && chats.Opened[1].UndoneTurns.Count == 1;
        });

        Assert.False(chats.Opened[1].IsReleased);
    }

    [Theory]
    [InlineData(LLamaLogLevel.Warning, "tensor type mismatch", true)]
    [InlineData(LLamaLogLevel.Error, "out of memory", true)]
    [InlineData(LLamaLogLevel.Warning, "n_ctx_seq (1024) < n_ctx_train (32768)", false)]
    [InlineData(LLamaLogLevel.Info, "loading tensor 12", false)]
    public void Gguf_OnlyLlamaCppWarningsAndErrorsReachTheLog(LLamaLogLevel level, string message, bool expected)
    {
        Assert.Equal(expected, GgufInference.IsWorthLogging(level, message));
    }

    private string CreateModelsFolderFile(string fileName)
    {
        Directory.CreateDirectory(temporaryModelsFolderPath);
        return Path.Combine(temporaryModelsFolderPath, fileName);
    }

    // ---- FoundryDictationCorrector ----

    [Fact]
    public async Task Foundry_LoadsTheCpuBuild_PrimesOneSession_AndUndoesEachPhrasesTurn()
    {
        FakeFoundryModel gpuBuild = new("phi-4-mini-gpu", DeviceType.GPU);
        FakeFoundryModel cpuBuild = new("phi-4-mini-cpu", DeviceType.CPU);
        FakeFoundryModel model = new("phi-4-mini-gpu", DeviceType.GPU, [new FakeFoundryModel("no-runtime", null), gpuBuild, cpuBuild]);
        FakeChats chats = new(messages => messages[^1].Text == "um hello there" ? "Hello there." : "ok");
        using FoundryDictationCorrector corrector = new("phi-4-mini", (alias, _) => Task.FromResult<IModel?>(alias == "phi-4-mini" ? model : null), chats.Open);
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();
        Assert.Equal("Correction model ready.", await statuses.WaitAsync());
        Assert.Equal("Hello there.", await corrector.CorrectAsync("um hello there", CancellationToken.None));

        Assert.Same(cpuBuild, model.SelectedVariant);
        Assert.Equal(["Loading correction model...", "Downloading correction model: 50%", "Correction model ready."], statuses.Statuses);
        Assert.True(corrector.IsReady);
        Assert.Equal("phi-4-mini-gpu", corrector.LoadedModelId);
        FakeChats.Chat chat = Assert.Single(chats.Opened); // Primed once, at the warm-up.
        Assert.Same(model, chat.Model);
        Assert.Equal(3, chat.Turns.Count); // The priming, the warm-up, the phrase.
        IReadOnlyList<(string Role, string Text)> priming = chat.Turns[0];
        Assert.Equal(("system", FoundryDictationCorrector.InstructionsFor("phi-4-mini")), priming[0]);
        Assert.Equal(("user", DictationPrompt.Examples[0].Heard), priming[1]);
        Assert.Equal(("assistant", DictationPrompt.Examples[0].Cleaned), priming[2]);
        Assert.Equal(("user", DictationPrompt.Examples[^1].Heard), priming[^1]);
        Assert.Equal(2 * DictationPrompt.Examples.Length, priming.Count);
        Assert.Equal([("user", "uh hello there")], chat.Turns[1]);
        Assert.Equal([1UL, 1UL], chat.UndoneTurns);
    }

    [Fact]
    public async Task Foundry_ATurnCutOffHalfWay_ReleasesTheSession_AndTheNextPhrasePrimesAFreshOne()
    {
        FakeFoundryModel model = new("phi-4-mini", DeviceType.CPU);
        FakeChats chats = new(messages => messages[^1].Text == "fail" ? throw new TimeoutException("cut off") : "Fine.");
        using FoundryDictationCorrector corrector = new("phi-4-mini", (_, _) => Task.FromResult<IModel?>(model), chats.Open);
        StatusRecorder statuses = new(corrector);
        corrector.Prepare();
        await statuses.WaitAsync();

        await Assert.ThrowsAsync<TimeoutException>(() => corrector.CorrectAsync("fail", CancellationToken.None));
        Assert.Equal("Fine.", await corrector.CorrectAsync("fine", CancellationToken.None));

        Assert.Equal(2, chats.Opened.Count);
        Assert.True(chats.Opened[0].IsReleased);
        Assert.False(chats.Opened[1].IsReleased);
        Assert.Null(model.SelectedVariant); // No CPU variant listed: the catalog's pick stays.
    }

    [Fact]
    public async Task Foundry_APrimingThatFails_ReleasesTheSession_AndTheLoadIsRetriedByTheNextPrepare()
    {
        FakeFoundryModel model = new("phi-4-mini", DeviceType.CPU);
        int primingCount = 0;
        FakeChats chats = new(messages => messages[0].Role == "system" && Interlocked.Increment(ref primingCount) == 1
            ? throw new InvalidOperationException("context too small") : "ok");
        using FoundryDictationCorrector corrector = new("phi-4-mini", (_, _) => Task.FromResult<IModel?>(model), chats.Open);
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();
        Assert.Equal("Correction model failed to load (context too small); dictation uses rules only.", await statuses.WaitAsync());
        Assert.True(chats.Opened[0].IsReleased);
        // The status says "rules only", and so does the corrector: not ready, and the half-loaded model is unloaded.
        Assert.False(corrector.IsReady);
        Assert.Equal(1, model.UnloadCount);

        corrector.Prepare();
        Assert.Equal("Correction model ready.", await statuses.WaitAsync());
        Assert.True(corrector.IsReady);
    }

    [Fact]
    public async Task Foundry_AnAliasNotInTheCatalog_IsReported()
    {
        using FoundryDictationCorrector corrector = new("no-such-model", (_, _) => Task.FromResult<IModel?>(null), new FakeChats(_ => "").Open);
        StatusRecorder statuses = new(corrector);

        corrector.Prepare();

        Assert.Equal("Correction model failed to load (\"no-such-model\" isn't in the Foundry Local catalog.); dictation uses rules only.",
            await statuses.WaitAsync());
        Assert.False(corrector.IsReady);
        Assert.Null(corrector.LoadedModelId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => corrector.CorrectAsync("hello", CancellationToken.None));
    }

    [Fact]
    public async Task Foundry_DisposedWhileLoading_StopsQuietly()
    {
        TaskCompletionSource lookupStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource lookupEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        FoundryDictationCorrector corrector = new("phi-4-mini", async (_, cancellationToken) =>
        {
            lookupStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null;
            }
            finally
            {
                lookupEnded.TrySetResult();
            }
        }, new FakeChats(_ => "").Open);
        List<string> statuses = [];
        corrector.StatusChanged += status => { lock (statuses) statuses.Add(status); };

        corrector.Prepare();
        await lookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        corrector.Dispose();
        await lookupEnded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50); // Lets the load's catch run.

        lock (statuses) Assert.Equal(["Loading correction model..."], statuses);
    }

    [Fact]
    public async Task Foundry_Unload_ReleasesTheSessionAndTheModel()
    {
        FakeFoundryModel model = new("phi-4-mini", DeviceType.CPU);
        FakeChats chats = new(_ => "ok");
        FoundryDictationCorrector corrector = new("phi-4-mini", (_, _) => Task.FromResult<IModel?>(model), chats.Open);
        StatusRecorder statuses = new(corrector);
        corrector.Prepare();
        await statuses.WaitAsync();

        await corrector.UnloadAsync();

        Assert.True(Assert.Single(chats.Opened).IsReleased);
        Assert.Equal(1, model.UnloadCount);
        Assert.False(corrector.IsReady);
        Assert.Null(corrector.LoadedModelId);
        await corrector.UnloadAsync(); // Nothing loaded any more: nothing to release.
        Assert.Equal(1, model.UnloadCount);
    }

    /// <summary>Opens fake chat sessions that answer each turn with <paramref name="reply"/>.</summary>
    private sealed class FakeChats(Func<IReadOnlyList<(string Role, string Text)>, string> reply)
    {
        public sealed class Chat(IModel model)
        {
            public IModel Model { get; } = model;
            public List<IReadOnlyList<(string Role, string Text)>> Turns { get; } = [];
            public List<ulong> UndoneTurns { get; } = [];
            public bool IsReleased { get; set; }
        }

        public List<Chat> Opened { get; } = [];

        public FoundryCorrectionChat Open(IModel model)
        {
            Chat chat = new(model);
            Opened.Add(chat);
            return new FoundryCorrectionChat(async (messages, _) =>
            {
                await Task.Yield();
                chat.Turns.Add(messages);
                return reply(messages);
            }, chat.UndoneTurns.Add, () => chat.IsReleased = true);
        }
    }

    /// <summary>A catalog model: downloads at once (reporting 50% and 100%), loads and unloads, records the variant chosen.</summary>
    private sealed class FakeFoundryModel(string id, DeviceType? deviceType, IReadOnlyList<IModel>? variants = null) : IModel
    {
        public IModel? SelectedVariant { get; private set; }
        public int UnloadCount { get; private set; }
        public string Id => id;
        public string Alias => id;
        public ModelInfo Info { get; } = new() { Id = id, Name = id, Alias = id, ProviderType = "fake", Uri = "fake://" + id, ModelType = "ONNX", Runtime = deviceType is { } device ? new Microsoft.AI.Foundry.Local.Runtime { DeviceType = device } : null };
        public IReadOnlyList<IModel> Variants => variants ?? [];
        public void SelectVariant(IModel variant) => SelectedVariant = variant;

        public Task DownloadAsync(Action<float>? downloadProgress = null, CancellationToken? cancellationToken = null)
        {
            downloadProgress?.Invoke(50f);
            downloadProgress?.Invoke(100f);
            return Task.CompletedTask;
        }

        public Task LoadAsync(CancellationToken? cancellationToken = null) => Task.CompletedTask;

        public Task UnloadAsync(CancellationToken? cancellationToken = null)
        {
            UnloadCount++;
            return Task.CompletedTask;
        }

        public string GetStringProperty(string name) => throw new NotSupportedException();
        public long GetIntProperty(string name, long defaultValue) => throw new NotSupportedException();
        public Task<bool> IsCachedAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
        public Task<bool> IsLoadedAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
        public Task<string> GetPathAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
        public Task RemoveFromCacheAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
#pragma warning disable CS0618 // IModel still declares the deprecated OpenAI clients; this fake only has to implement them.
        public Task<OpenAIChatClient> GetChatClientAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
        public Task<OpenAIAudioClient> GetAudioClientAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
        public Task<OpenAIEmbeddingClient> GetEmbeddingClientAsync(CancellationToken? cancellationToken = null) => throw new NotSupportedException();
#pragma warning restore CS0618
    }

    /// <summary>Records the phrases; answers with <paramref name="correct"/>, which can read the call's cancellation token.</summary>
    private sealed class FakeCorrector(Func<string, Task<string>> correct) : IDictationCorrector
    {
        public static readonly AsyncLocal<CancellationToken> CurrentCancellationToken = new();
        public List<string> Phrases { get; } = [];
        public event Action<string>? StatusChanged { add { } remove { } }
        public bool IsReady { get; init; } = true;
        public string Name => "fake";
        public void Prepare() { }

        public Task<string> CorrectAsync(string phrase, CancellationToken cancellationToken)
        {
            Phrases.Add(phrase);
            CurrentCancellationToken.Value = cancellationToken;
            return correct(phrase);
        }

        public void Dispose() { }
    }

    private sealed class FakeModelServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
