using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Clicky.Windows.Configuration;
using Clicky.Windows.Logging;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>Tests that change process-wide settings (the models folder, dictation text logging) run alone, after the rest.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class VoiceSpeechToTextSettingsCollection
{
    public const string Name = "Voice speech-to-text process-wide settings";
}

/// <summary>
/// Parakeet without the 670 MB model: three tiny ONNX graphs with the real graphs' input and output names stand in for it.
/// The "encoder" output is a fixed score table, one column per 80 ms frame, so each frame's token and frame skip are chosen by
/// the test; ONNX Runtime still runs every session and the decoder state round trip for real.
/// </summary>
[Collection(VoiceSpeechToTextSettingsCollection.Name)]
public sealed class VoiceParakeetCoverageTests : IDisposable
{
    private readonly string temporaryFolder = Path.Combine(Path.GetTempPath(), "ClickyTests", "Parakeet-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(temporaryFolder)) Directory.Delete(temporaryFolder, recursive: true);
    }

    /// <summary>"hello world." with the words at frames 0 and 30 (after the 6 padding frames), behind a control token.</summary>
    private static readonly TinyParakeetModel.Frame[] HelloWorldFrames = TinyParakeetModel.Frames(40,
        (5, TinyParakeetModel.Unknown, 1), (6, TinyParakeetModel.Hel, 1), (7, TinyParakeetModel.Lo, 1),
        (36, TinyParakeetModel.World, 1), (37, TinyParakeetModel.Period, 1));

    private string WriteModel(string folderName, TinyParakeetModel.Frame[] frames, bool hasBlank = true, bool isScoreTableShort = false)
    {
        string folder = Path.Combine(temporaryFolder, folderName);
        TinyParakeetModel.Write(folder, frames, hasBlank, isScoreTableShort);
        return folder;
    }

    // --- ParakeetTdtModel ------------------------------------------------------------------------------------------------

    [Fact]
    public void Model_DecodesTheTokensOfEachFrame_AndGroupsThemIntoWords()
    {
        using ParakeetTdtModel model = new(WriteModel("model", HelloWorldFrames));

        List<(int Token, int Frame)> tokens = model.Transcribe(new float[SpeechClip.SampleRateHertz]);

        // Frames are reported against the unpadded audio: the control token in the padding is clamped to frame 0.
        Assert.Equal([(TinyParakeetModel.Unknown, 0), (TinyParakeetModel.Hel, 0), (TinyParakeetModel.Lo, 1), (TinyParakeetModel.World, 30), (TinyParakeetModel.Period, 31)], tokens);
        Assert.Equal("hello world.", model.TextOf(tokens.Select(token => token.Token)));
        Assert.Equal([("hello", 0), ("world.", 30)], model.WordsOf(tokens));
    }

    [Fact]
    public void Model_DropsOnlyAngleBracketControlTokens()
    {
        using ParakeetTdtModel model = new(WriteModel("model", HelloWorldFrames));

        Assert.Equal("", model.TextOf([TinyParakeetModel.Unknown, TinyParakeetModel.Blank]));
        Assert.Equal("<ok", model.TextOf([TinyParakeetModel.OpenAngle])); // Starts with "<" but doesn't end with ">".
        Assert.Equal("<>", model.TextOf([TinyParakeetModel.EmptyAngle])); // Too short to be a control token.
    }

    [Fact]
    public void Model_StaysOnAFrameWhileTheJointSkipsNoFrames()
    {
        // A token with a skip of 0 is emitted again on the same frame, up to 10 times, then the frame moves on.
        using ParakeetTdtModel model = new(WriteModel("model", TinyParakeetModel.Frames(8, (6, TinyParakeetModel.Lo, 0))));

        List<(int Token, int Frame)> tokens = model.Transcribe(new float[1600]);

        Assert.Equal(Enumerable.Repeat((TinyParakeetModel.Lo, 0), 10), tokens);
    }

    [Fact]
    public void Model_WithoutABlankToken_IsRejected()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => new ParakeetTdtModel(WriteModel("model", HelloWorldFrames, hasBlank: false)));

        Assert.Contains("<blk>", exception.Message);
    }

    // --- ParakeetTranscriber: download, check, load ---------------------------------------------------------------------

    /// <summary>Serves the files of a folder by name and records the URLs asked for.</summary>
    private sealed class ModelFileServer(string servedFolder) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            lock (RequestedUrls) RequestedUrls.Add(url);
            if (Status != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(Status));
            byte[] fileBytes = File.ReadAllBytes(Path.Combine(servedFolder, url[(url.LastIndexOf('/') + 1)..]));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fileBytes) });
        }
    }

    private static (string FileName, string Sha256)[] PinnedFilesOf(string folder) =>
        [.. TinyParakeetModel.FileNames.Select(fileName => (fileName, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, fileName)))).ToLowerInvariant()))];

    private sealed record TranscriberHarness(ParakeetTranscriber Transcriber, ModelFileServer Server, List<string> Statuses, string ModelFolder);

    private TranscriberHarness CreateTranscriber(Func<string, ParakeetTdtModel>? createModel = null, (string FileName, string Sha256)[]? pinnedFiles = null)
    {
        string servedFolder = WriteModel("served", HelloWorldFrames);
        string modelFolder = Path.Combine(temporaryFolder, "models", ParakeetTranscriber.FolderName);
        ModelFileServer server = new(servedFolder);
        ParakeetTranscriber transcriber = new(modelFolder, pinnedFiles ?? PinnedFilesOf(servedFolder), new HttpClient(server), createModel ?? ParakeetTranscriber.CreateModel);
        List<string> statuses = [];
        transcriber.StatusChanged += status => { lock (statuses) statuses.Add(status); };
        return new TranscriberHarness(transcriber, server, statuses, modelFolder);
    }

    [Fact]
    public async Task Transcriber_DownloadsThePinnedFiles_ChecksThem_AndTranscribes()
    {
        TranscriberHarness harness = CreateTranscriber();
        using ParakeetTranscriber transcriber = harness.Transcriber;

        Assert.False(transcriber.IsReady);
        Assert.Null(transcriber.BeginLiveTranscription());
        transcriber.Prepare(new VoiceSettings());
        transcriber.Prepare(new VoiceSettings()); // Already loading: no second load.
        await transcriber.LoadTask;

        Assert.True(transcriber.IsReady);
        Assert.Equal(TinyParakeetModel.FileNames.Select(fileName => $"https://huggingface.co/istupakov/parakeet-tdt-0.6b-v3-onnx/resolve/8f23f0c03c8761650bdb5b40aaf3e40d2c15f1ce/{fileName}"),
            harness.Server.RequestedUrls);
        Assert.Contains("Downloading dictation speech model (Parakeet), file 1 of 4: 100%", harness.Statuses);
        Assert.Contains("Downloading dictation speech model (Parakeet), file 4 of 4: 100%", harness.Statuses);
        Assert.Equal(["Loading dictation speech model (Parakeet)...", "Dictation speech model (Parakeet) ready."], harness.Statuses.TakeLast(2));
        Assert.All(TinyParakeetModel.FileNames, fileName => Assert.True(File.Exists(Path.Combine(harness.ModelFolder, fileName))));
        Assert.Equal("hello world.", await transcriber.TranscribeAsync(new float[SpeechClip.SampleRateHertz], CancellationToken.None));
        using ILiveTranscription? live = transcriber.BeginLiveTranscription();
        Assert.IsType<ParakeetLiveTranscription>(live);
    }

    [Fact]
    public async Task Transcriber_DeletesAFileWithTheWrongHash_AndRetriesOnTheNextPrepare()
    {
        TranscriberHarness harness = CreateTranscriber();
        using ParakeetTranscriber transcriber = harness.Transcriber;
        Directory.CreateDirectory(harness.ModelFolder);
        string vocabularyPath = Path.Combine(harness.ModelFolder, "vocab.txt");
        File.WriteAllText(vocabularyPath, "tampered 0");

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.False(transcriber.IsReady);
        Assert.False(File.Exists(vocabularyPath)); // Downloaded again next time, instead of being loaded.
        Assert.Equal("Dictation speech model (Parakeet) failed to load (vocab.txt doesn't match its expected hash.); dictation uses the live speech model.",
            harness.Statuses[^1]);
        InvalidOperationException notReady = await Assert.ThrowsAsync<InvalidOperationException>(() => transcriber.TranscribeAsync([], CancellationToken.None));
        Assert.Equal(harness.Statuses[^1], notReady.Message);
        Assert.DoesNotContain(harness.Server.RequestedUrls, url => url.EndsWith("vocab.txt"));

        transcriber.Prepare(new VoiceSettings()); // A config save retries.
        await transcriber.LoadTask;

        Assert.True(transcriber.IsReady);
        Assert.Contains(harness.Server.RequestedUrls, url => url.EndsWith("vocab.txt"));
    }

    [Fact]
    public async Task Transcriber_ReportsAFailedDownload()
    {
        TranscriberHarness harness = CreateTranscriber();
        using ParakeetTranscriber transcriber = harness.Transcriber;
        harness.Server.Status = HttpStatusCode.NotFound;

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.False(transcriber.IsReady);
        Assert.Contains("Couldn't download the dictation speech model (Parakeet) (HTTP 404)", harness.Statuses[^1]);
    }

    [Fact]
    public async Task Transcriber_DisposedWhileLoading_DropsTheModelItLoaded()
    {
        ParakeetTdtModel? loadedModel = null;
        ParakeetTranscriber? transcriber = null;
        TranscriberHarness harness = CreateTranscriber(createModel: folder =>
        {
            loadedModel = new ParakeetTdtModel(folder);
            transcriber!.Dispose(); // Clicky closes (or the note's model is dropped) while the model loads.
            return loadedModel;
        });
        transcriber = harness.Transcriber;

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.False(transcriber.IsReady);
        Assert.NotNull(loadedModel);
        Assert.Null(transcriber.BeginLiveTranscription());
        Assert.DoesNotContain("Dictation speech model (Parakeet) ready.", harness.Statuses);
    }

    [Fact]
    public async Task Transcriber_DisposedBeforeTheHashCheck_StopsQuietly()
    {
        TranscriberHarness harness = CreateTranscriber();
        ParakeetTranscriber transcriber = harness.Transcriber;
        // The first status ("Loading...") comes once the files are there, just before they are hashed.
        transcriber.StatusChanged += status =>
        {
            if (status.StartsWith("Loading")) transcriber.Dispose();
        };

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.False(transcriber.IsReady);
        Assert.Equal("Loading dictation speech model (Parakeet)...", harness.Statuses[^1]); // No failure is reported.
    }

    [Fact]
    public async Task Transcriber_LoadsWithNobodyWatchingItsStatus()
    {
        string servedFolder = WriteModel("served", HelloWorldFrames);
        using ParakeetTranscriber transcriber = new(Path.Combine(temporaryFolder, "models"), PinnedFilesOf(servedFolder),
            new HttpClient(new ModelFileServer(servedFolder)), ParakeetTranscriber.CreateModel);

        transcriber.Prepare(new VoiceSettings());
        await transcriber.LoadTask;

        Assert.True(transcriber.IsReady);
    }

    [Fact]
    public void DefaultTranscriber_LooksInTheModelsFolder_AndIsNotReadyUntilPrepared()
    {
        using ParakeetTranscriber transcriber = new();

        Assert.Equal(Path.Combine(ModelFileDownload.ModelsFolderPath, "parakeet-tdt-0.6b-v3"), ParakeetTranscriber.ModelFolderPath);
        Assert.False(transcriber.IsReady);
        Assert.Null(transcriber.BeginLiveTranscription());
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => { _ = transcriber.TranscribeAsync([], CancellationToken.None); });
        Assert.Equal("Dictation speech model (Parakeet) not loaded yet.", exception.Message);
    }

    // --- ParakeetLiveTranscription ----------------------------------------------------------------------------------------

    /// <summary>One second of speech then 0.6 s of quiet: a piece of 34 loud frames ending in a pause.</summary>
    private static float[] SpokenPhrase() =>
        [.. VoiceTestAudio.Tone(34 * ParakeetLiveTranscription.FrameSamples / (double)SpeechClip.SampleRateHertz, 0.3f),
         .. new float[ParakeetLiveTranscription.PauseFrames * ParakeetLiveTranscription.FrameSamples]];

    private sealed class TextLog
    {
        private readonly List<string> texts = [];
        private readonly SemaphoreSlim changed = new(0);
        public void Add(string text) { lock (texts) texts.Add(text); changed.Release(); }
        public string[] Texts { get { lock (texts) return [.. texts]; } }
        public Task WaitForChangeAsync() => changed.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(wait => Assert.True(wait.Result, "No text change came."));
    }

    [Fact]
    public async Task Live_DecodesEachPieceAtItsPause_WithTheAudioBeforeItAsContext()
    {
        using ParakeetTdtModel model = new(WriteModel("model", HelloWorldFrames));
        using ParakeetLiveTranscription live = new(model);
        TextLog textLog = new();
        live.TextChanged += textLog.Add;
        bool previousLogText = ClickyLogFile.LogText;
        ClickyLogFile.LogText = true; // The pieces' words go to the log too.
        try
        {
            live.Append(SpokenPhrase());
            await textLog.WaitForChangeAsync();
            // The second piece is decoded with the first before it: "hello" is context, "world." is new.
            live.Append(SpokenPhrase());
            await textLog.WaitForChangeAsync();
        }
        finally
        {
            ClickyLogFile.LogText = previousLogText;
        }

        Assert.Equal(["hello world.", "hello world. world."], textLog.Texts);
        // The quiet tail is silent, so not decoded; finishing twice gives the same text, and later audio is ignored.
        Assert.Equal("hello world. world.", await live.FinishAsync(CancellationToken.None));
        live.Append(SpokenPhrase());
        Assert.Equal("hello world. world.", await live.FinishAsync(CancellationToken.None));
        Assert.Equal(2, textLog.Texts.Length);
    }

    [Fact]
    public async Task Live_PieceThatAddsNothing_RaisesNoChange()
    {
        // Every word comes out in the context of the second piece, so it adds nothing; nobody listening to the first is fine.
        using ParakeetTdtModel model = new(WriteModel("model", TinyParakeetModel.Frames(12, (6, TinyParakeetModel.Hel, 1), (7, TinyParakeetModel.Lo, 1))));
        using ParakeetLiveTranscription live = new(model);
        live.Append(SpokenPhrase());
        live.Append(SpokenPhrase());
        live.Append(new float[100]); // Less than one more frame: no new piece.

        Assert.Equal("hello", await live.FinishAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Live_DroppedWhileDecoding_DecodesNothingMore()
    {
        using ParakeetTdtModel model = new(WriteModel("model", HelloWorldFrames));
        ParakeetLiveTranscription live = new(model);
        TextLog textLog = new();
        live.TextChanged += text =>
        {
            live.Dispose(); // A new press drops the recording while its first piece is being decoded.
            textLog.Add(text);
        };

        live.Append(SpokenPhrase());
        await textLog.WaitForChangeAsync();
        live.Append(SpokenPhrase()); // Dropped: never decoded.

        Assert.Equal("hello world.", await live.FinishAsync(CancellationToken.None));
        Assert.Equal(["hello world."], textLog.Texts);
    }

    [Fact]
    public async Task Live_PieceThatFailsToDecode_LosesOnlyItsWords()
    {
        // A joint output one score short of the vocabulary plus the 5 skips: every decode throws.
        using ParakeetTdtModel model = new(WriteModel("model", HelloWorldFrames, isScoreTableShort: true));
        using ParakeetLiveTranscription live = new(model);

        live.Append(SpokenPhrase());

        Assert.Equal("", await live.FinishAsync(CancellationToken.None));
    }

    /// <summary>Writes Parakeet's three ONNX graphs (as protobuf bytes, no ONNX package needed) and vocab.txt into a folder.</summary>
    private static class TinyParakeetModel
    {
        public const int Hel = 0, Lo = 1, World = 2, Period = 3, Unknown = 4, OpenAngle = 5, EmptyAngle = 6, Blank = 7;
        private static readonly string[] Vocabulary = ["▁hel", "lo", "▁world", ".", "<unk>", "<ok", "<>", "<blk>"];
        private const int DurationCount = 5;
        private const int ScoreCount = 8 + DurationCount;
        private const int StateLength = 3;
        private const int FloatType = 1, Int32Type = 6, Int64Type = 7;

        public static readonly string[] FileNames = ["nemo128.onnx", "decoder_joint-model.int8.onnx", "vocab.txt", "encoder-model.int8.onnx"];

        public readonly record struct Frame(int Token, int Duration);

        /// <summary><paramref name="frameCount"/> padded frames, blank (skip 1) except the given (frame, token, skip) ones.</summary>
        public static Frame[] Frames(int frameCount, params (int FrameIndex, int Token, int Duration)[] tokenFrames)
        {
            Frame[] frames = Enumerable.Repeat(new Frame(Blank, 1), frameCount).ToArray();
            foreach ((int frameIndex, int token, int duration) in tokenFrames) frames[frameIndex] = new Frame(token, duration);
            return frames;
        }

        public static void Write(string folder, Frame[] frames, bool hasBlank, bool isScoreTableShort)
        {
            Directory.CreateDirectory(folder);
            int scoreCount = isScoreTableShort ? ScoreCount - 1 : ScoreCount;
            // The "features" are the score table [1, scores, frames]: each frame's column scores its token and its skip.
            float[] scores = new float[ScoreCount * frames.Length];
            for (int frameIndex = 0; frameIndex < frames.Length; frameIndex++)
            {
                scores[frames[frameIndex].Token * frames.Length + frameIndex] = 1;
                scores[(Vocabulary.Length + frames[frameIndex].Duration) * frames.Length + frameIndex] = 1;
            }

            File.WriteAllBytes(Path.Combine(folder, "nemo128.onnx"), Model(
                Node("Identity", ["score_table"], ["features"]),
                Node("Identity", ["frame_count"], ["features_lens"]),
                Node("Identity", ["waveforms"], ["unused_waveforms"]),
                Node("Identity", ["waveforms_lens"], ["unused_waveforms_lens"]),
                Initializer("score_table", FloatType, [1, scoreCount, frames.Length], scores.Take(scoreCount * frames.Length).SelectMany(BitConverter.GetBytes).ToArray()),
                Initializer("frame_count", Int64Type, [1], BitConverter.GetBytes((long)frames.Length)),
                Input("waveforms", FloatType), Input("waveforms_lens", Int64Type),
                Output("features", FloatType), Output("features_lens", Int64Type), Output("unused_waveforms", FloatType), Output("unused_waveforms_lens", Int64Type)));
            File.WriteAllBytes(Path.Combine(folder, "encoder-model.int8.onnx"), Model(
                Node("Identity", ["audio_signal"], ["outputs"]),
                Node("Identity", ["length"], ["encoded_lengths"]),
                Input("audio_signal", FloatType), Input("length", Int64Type),
                Output("outputs", FloatType), Output("encoded_lengths", Int64Type)));
            File.WriteAllBytes(Path.Combine(folder, "decoder_joint-model.int8.onnx"), Model(
                Node("Reshape", ["encoder_outputs", "flat"], ["outputs"]),
                Node("Identity", ["input_states_1"], ["output_states_1"]),
                Node("Identity", ["input_states_2"], ["output_states_2"]),
                Node("Identity", ["targets"], ["unused_targets"]),
                Node("Identity", ["target_length"], ["unused_target_length"]),
                Initializer("flat", Int64Type, [1], BitConverter.GetBytes(-1L)),
                Input("encoder_outputs", FloatType), Input("targets", Int32Type), Input("target_length", Int32Type),
                Input("input_states_1", FloatType, [2, 1, StateLength]), Input("input_states_2", FloatType, [2, 1, StateLength]),
                Output("outputs", FloatType), Output("output_states_1", FloatType), Output("output_states_2", FloatType),
                Output("unused_targets", Int32Type), Output("unused_target_length", Int32Type)));
            File.WriteAllLines(Path.Combine(folder, "vocab.txt"),
                Vocabulary.Select((piece, id) => $"{(piece == "<blk>" && !hasBlank ? "<nothing>" : piece)} {id}"), Encoding.UTF8);
        }

        // --- The ONNX protobuf messages, field numbers from onnx.proto -------------------------------------------------------

        private static byte[] Model(params byte[][] graphParts) =>
            [.. Varint(1, 8), .. Message(8, Varint(2, 13)), .. Message(7, [.. Text(2, "tiny"), .. graphParts.SelectMany(part => part)])];

        private static byte[] Node(string operatorType, string[] inputs, string[] outputs) =>
            Message(1, [.. inputs.SelectMany(input => Text(1, input)), .. outputs.SelectMany(output => Text(2, output)), .. Text(4, operatorType)]);

        private static byte[] Initializer(string name, int dataType, long[] dimensions, byte[] rawData) =>
            Message(5, [.. dimensions.SelectMany(dimension => Varint(1, dimension)), .. Varint(2, dataType), .. Text(8, name), .. Bytes(9, rawData)]);

        private static byte[] Input(string name, int elementType, long[]? dimensions = null) => Message(11, ValueInfo(name, elementType, dimensions));

        private static byte[] Output(string name, int elementType) => Message(12, ValueInfo(name, elementType, null));

        private static byte[] ValueInfo(string name, int elementType, long[]? dimensions)
        {
            byte[] shape = dimensions is null ? [] : Message(2, dimensions.SelectMany(dimension => Message(1, Varint(1, dimension))).ToArray());
            return [.. Text(1, name), .. Message(2, Message(1, [.. Varint(1, elementType), .. shape]))];
        }

        private static byte[] Message(int field, byte[] content) => Bytes(field, content);

        private static byte[] Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

        private static byte[] Bytes(int field, byte[] value) => [.. VarintBytes((ulong)(field << 3 | 2)), .. VarintBytes((ulong)value.Length), .. value];

        private static byte[] Varint(int field, long value) => [.. VarintBytes((ulong)(field << 3)), .. VarintBytes((ulong)value)];

        private static byte[] VarintBytes(ulong value)
        {
            List<byte> bytes = [];
            while (value >= 0x80)
            {
                bytes.Add((byte)(value | 0x80));
                value >>= 7;
            }
            bytes.Add((byte)value);
            return [.. bytes];
        }
    }
}
