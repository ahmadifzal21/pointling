using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Clicky.Windows.Configuration;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public sealed class WoofSetupTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "clicky-woof-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, byte[]> served = new();
    private readonly List<string> requested = [];
    private readonly List<string> runs = [];
    private readonly List<string> reports = [];
    private readonly List<PythonInstall> pythons = [];
    private readonly Dictionary<string, (int ExitCode, string Output)> results = new();
    private Action? afterInstall;

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private WoofSetup Setup(params (string Path, byte[] Bytes, bool WrongHash)[] files)
    {
        foreach ((string path, byte[] bytes, _) in files) served["https://files.test/" + path] = bytes;
        HttpClient http = new(new Handler(request =>
        {
            requested.Add(request.RequestUri!.ToString());
            return served.TryGetValue(request.RequestUri.ToString(), out byte[]? body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        return new WoofSetup(folder, http, () => [.. pythons], (exe, args, _) =>
        {
            string run = Path.GetFileName(exe) + " " + string.Join(" ", args);
            runs.Add(run);
            if (exe.EndsWith("python-installer.exe")) afterInstall?.Invoke();
            if (args is ["-m", "venv", var venv]) { Directory.CreateDirectory(Path.Combine(venv, "Scripts")); File.WriteAllText(Path.Combine(venv, "Scripts", "python.exe"), ""); }
            string key = results.Keys.FirstOrDefault(run.Contains) ?? "";
            return Task.FromResult(results.TryGetValue(key, out var result) ? result : (0, ""));
        }, [.. files.Select(f => (f.Path, (long)f.Bytes.Length, f.WrongHash ? new string('0', 64) : Sha(f.Bytes)))], "https://files.test/",
            ("https://files.test/python.exe", Sha(Encoding.UTF8.GetBytes("installer"))));
    }

    private string MakePython(string name, Version version)
    {
        string exe = Path.Combine(folder, name, "python.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "");
        pythons.Add(new PythonInstall(version, exe));
        return exe;
    }

    [Fact]
    public async Task AFirstSetup_DownloadsWoof_MakesAnEnvironmentFromThePCsNewestPython_AndInstallsNumpy()
    {
        WoofSetup setup = Setup(("underdog_woof/a.py", [1, 2, 3], false), ("woof.npz", [4, 5], false));
        MakePython("old", new Version(3, 9));
        string newest = MakePython("p314", new Version(3, 14));
        MakePython("p311", new Version(3, 11));
        pythons.Add(new PythonInstall(new Version(3, 15), Path.Combine(folder, "gone", "python.exe"))); // Registered, but deleted.
        results["import numpy"] = (1, "ModuleNotFoundError");

        string python = await setup.EnsureReadyAsync(reports.Add, CancellationToken.None);

        Assert.Equal(setup.EnvironmentPython, python);
        Assert.Equal(Path.Combine(folder, "venv", "Scripts", "python.exe"), python);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(folder, "underdog_woof", "a.py")));
        Assert.Equal(folder, setup.FolderPath);
        Assert.Equal(["python.exe -m venv " + Path.Combine(folder, "venv"), "python.exe -I -c import numpy",
            "python.exe -I -m pip install --disable-pip-version-check --no-input numpy>=1.24"], runs);
        Assert.Contains(reports, report => report.Contains("Python 3.14 environment"));
        Assert.Contains(reports, report => report.Contains("installing numpy"));
        Assert.DoesNotContain(reports, report => report.Contains("no Python"));
        Assert.Equal(newest, WoofSetup.PickPython(pythons)!.ExecutablePath);

        // Next start: everything is there, so only numpy is checked.
        runs.Clear();
        requested.Clear();
        results.Clear();
        await setup.EnsureReadyAsync(reports.Add, CancellationToken.None);
        Assert.Equal(["python.exe -I -c import numpy"], runs);
        Assert.Empty(requested);
    }

    [Fact]
    public async Task APCWithoutPython_GetsPythonInstalledForTheUser_ThenTheEnvironment()
    {
        WoofSetup setup = Setup();
        served["https://files.test/python.exe"] = Encoding.UTF8.GetBytes("installer");
        afterInstall = () => MakePython("installed", new Version(3, 14, 10));

        await setup.EnsureReadyAsync(reports.Add, CancellationToken.None);

        Assert.StartsWith("python-installer.exe /quiet InstallAllUsers=0 PrependPath=0", runs[0]);
        Assert.Equal("python.exe -m venv " + Path.Combine(folder, "venv"), runs[1]);
        Assert.False(File.Exists(Path.Combine(folder, "python-installer.exe"))); // The installer is deleted afterwards.
        Assert.Contains(reports, report => report.Contains("no Python, installing Python 3.14"));
    }

    [Fact]
    public async Task APythonInstallThatCantBeFound_OrThatFails_StopsTheSetupWithTheReason()
    {
        WoofSetup setup = Setup();
        served["https://files.test/python.exe"] = Encoding.UTF8.GetBytes("installer");
        InvalidOperationException notFound = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.EnsureReadyAsync(reports.Add, CancellationToken.None));
        Assert.Contains("can't find it", notFound.Message);

        results["python-installer.exe"] = (1603, "starting\nFatal error during installation\n");
        InvalidOperationException failed = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.EnsureReadyAsync(reports.Add, CancellationToken.None));
        Assert.Equal("Couldn't install Python (exit code 1603): Fatal error during installation", failed.Message);
        Assert.False(File.Exists(Path.Combine(folder, "python-installer.exe")));
    }

    [Fact]
    public async Task AFileThatDoesntMatchItsChecksum_IsDeleted_AndStopsTheSetup()
    {
        WoofSetup setup = Setup(("woof.npz", [9, 9], true));
        InvalidOperationException mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => setup.EnsureReadyAsync(reports.Add, CancellationToken.None));
        Assert.Contains("didn't match its checksum", mismatch.Message);
        Assert.False(File.Exists(Path.Combine(folder, "woof.npz")));
        Assert.Contains(reports, report => report.StartsWith("Setting up Woof Juno: downloading woof.npz"));
    }

    [Fact]
    public void ThePinnedFiles_AreWoofsBenchmarkedRevision_AndPython314()
    {
        Assert.Equal(9, WoofSetup.WoofFiles.Length);
        Assert.Contains(WoofSetup.WoofFiles, file => file.Path == "woof_int8.npz" && file.Size == 40595426);
        Assert.StartsWith("https://huggingface.co/LoyalAI/Underdog-Woof/resolve/be70296", WoofSetup.WoofBaseUrl);
        Assert.EndsWith("python-3.14.10-amd64.exe", WoofSetup.PythonInstallerUrl);
        Assert.Null(WoofSetup.PickPython([]));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}

public sealed class WoofVoiceTests : IDisposable
{
    private readonly AnonymousPipeServerStream helperOut = new(PipeDirection.Out);
    private readonly AnonymousPipeClientStream clicky;
    private readonly MemoryStream requests = new();
    private int disposeCount;

    public WoofVoiceTests() => clicky = new AnonymousPipeClientStream(PipeDirection.In, helperOut.ClientSafePipeHandle);

    public void Dispose()
    {
        helperOut.Dispose();
        clicky.Dispose();
    }

    private WoofVoice Voice() => new(clicky, requests, () => disposeCount++);

    private void Frame(int lineId, int count, params float[] samples)
    {
        byte[] header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, lineId);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), count);
        helperOut.Write(header);
        byte[] data = new byte[samples.Length * 4];
        Buffer.BlockCopy(samples, 0, data, 0, data.Length);
        helperOut.Write(data);
        helperOut.Flush();
    }

    private string LastRequest() => Encoding.UTF8.GetString(requests.ToArray()).TrimEnd('\n').Split('\n')[^1];

    [Fact]
    public async Task ALine_IsSentAsJson_AndItsPiecesComeBack_UntilTheLineEnds()
    {
        using WoofVoice voice = Voice();
        Frame(-1, 0);
        await voice.Ready.WaitAsync(TimeSpan.FromSeconds(5));

        List<float[]> pieces = [];
        Task speaking = Task.Run(async () => { await foreach (float[] piece in voice.SpeakAsync("Hi \"there\"", CancellationToken.None)) pieces.Add(piece); });
        while (requests.Length == 0) await Task.Delay(5);
        Assert.Equal("{\"id\":1,\"text\":\"Hi \\u0022there\\u0022\"}", LastRequest());
        Frame(99, 1, 9f); // Another (stopped) line's leftovers are dropped.
        Frame(1, 2, 0.5f, -0.25f);
        Frame(1, 1, 1f);
        Frame(1, 0);
        await speaking.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([[0.5f, -0.25f], [1f]], pieces);
    }

    [Fact]
    public async Task ALineWoofCouldntSay_Fails()
    {
        using WoofVoice voice = Voice();
        Task speaking = Task.Run(async () => { await foreach (float[] _ in voice.SpeakAsync("x", CancellationToken.None)) { } });
        while (requests.Length == 0) await Task.Delay(5);
        Frame(1, -1);
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() => speaking.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Woof couldn't say this line.", failure.Message);
    }

    [Fact]
    public async Task WhenTheHelperEnds_ReadyAndOpenLinesFail_AndLaterLinesFailAtOnce()
    {
        using WoofVoice voice = Voice();
        Task speaking = Task.Run(async () => { await foreach (float[] _ in voice.SpeakAsync("x", CancellationToken.None)) { } });
        while (requests.Length == 0) await Task.Delay(5);
        Frame(1, 4, 1f); // Says four samples, sends one, then ends.
        helperOut.Dispose();
        await Assert.ThrowsAsync<IOException>(() => voice.Ready.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<IOException>(() => speaking.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<IOException>(async () => { await foreach (float[] _ in voice.SpeakAsync("y", CancellationToken.None)) { } });
    }

    [Fact]
    public async Task AReadError_EndsTheHelper_AndDisposeEndsItsProcess()
    {
        WoofVoice voice = new(new FailingStream(), requests, () => disposeCount++);
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(() => voice.Ready.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("broken", failure.Message);
        voice.Dispose();
        Assert.Equal(1, disposeCount);
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidDataException("broken"));
    }
}

public sealed class WoofSpeakerTests
{
    private sealed class FakeWoof : IWoofVoice
    {
        public readonly List<string> Lines = [];
        public Func<string, IAsyncEnumerable<float[]>>? Speak;
        public bool IsDisposed;

        public IAsyncEnumerable<float[]> SpeakAsync(string text, CancellationToken cancellationToken)
        {
            Lines.Add(text);
            return Speak?.Invoke(text) ?? Pieces([0.1f, 0.2f]);
        }

        public void Dispose() => IsDisposed = true;
    }

    private static async IAsyncEnumerable<float[]> Pieces(params float[][] pieces)
    {
        foreach (float[] piece in pieces)
        {
            await Task.Yield();
            yield return piece;
        }
    }

    private static async IAsyncEnumerable<float[]> Failing(int piecesFirst)
    {
        for (int index = 0; index < piecesFirst; index++) yield return new float[2400];
        await Task.Yield();
        throw new InvalidOperationException("Woof couldn't say this line.");
    }

    private sealed class Rig
    {
        public readonly KokoroLocalSpeakerTests.RecordingFallbackSpeaker Kokoro = new();
        public readonly FakeWoof Woof = new();
        public readonly List<string> Statuses = [];
        public readonly WoofSpeaker Speaker;
        public int StartCount;
        public int LicenseAsks;
        public int SoundStarts;
        public TaskCompletionSource<IWoofVoice>? StartGate;
        public Exception? StartFailure;

        public Rig(bool isListening = true)
        {
            Speaker = new WoofSpeaker(Kokoro, async (report, _) =>
            {
                StartCount++;
                report("Setting up Woof Juno: loading the voice…");
                if (StartFailure is { } failure) throw failure;
                return StartGate is null ? Woof : await StartGate.Task;
            }, () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers", ["One moment."]);
            if (!isListening) return;
            Speaker.StatusChanged += Statuses.Add;
            Speaker.LicenseNeeded += () => LicenseAsks++;
            Speaker.SoundStarted += () => SoundStarts++;
        }

        public async Task PrepareWoofAsync()
        {
            Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true });
            for (int wait = 0; !Speaker.IsWoofReady && wait < 500; wait++) await Task.Delay(10);
        }
    }

    private static ChannelReader<SpokenLine> Lines(params SpokenLine[] lines)
    {
        Channel<SpokenLine> channel = Channel.CreateUnbounded<SpokenLine>();
        foreach (SpokenLine line in lines) channel.Writer.TryWrite(line);
        channel.Writer.TryComplete();
        return channel.Reader;
    }

    [Fact]
    public async Task ByDefault_KokoroSpeaks_AndWoofIsNeverSetUp()
    {
        Rig rig = new();
        rig.Speaker.Prepare(new VoiceSettings());
        await rig.Speaker.SpeakAsync("Hello there.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        rig.Kokoro.StopSpeaking();
        Assert.Equal(["Hello there."], rig.Kokoro.SpokenTexts);
        Assert.Equal(0, rig.StartCount);
        Assert.False(rig.Speaker.IsWoofReady);
        Assert.Equal(["load"], rig.Kokoro.Calls); // Loaded as the voice; never asked to load again for a reply.
    }

    [Fact]
    public async Task PickingWoofWithoutItsLicence_AsksForIt_AndSetsNothingUp()
    {
        Rig rig = new();
        rig.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno });
        Assert.Equal(1, rig.LicenseAsks);
        Assert.Equal(0, rig.StartCount);
        Task speaking = rig.Speaker.SpeakLinesAsync(Lines(new SpokenLine("Still Kokoro.")), CancellationToken.None);
        for (int wait = 0; rig.Kokoro.SpokenTexts.Count == 0 && wait < 500; wait++) await Task.Delay(10);
        rig.Kokoro.StopSpeaking();
        await speaking.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["Still Kokoro."], rig.Kokoro.SpokenTexts);
    }

    [Fact]
    public async Task WithTheLicenceAccepted_WoofIsSetUpOnce_PrerendersTheFillers_AndSpeaksTheLines()
    {
        Rig rig = new();
        rig.StartGate = new TaskCompletionSource<IWoofVoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        VoiceSettings woofSettings = new() { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true };
        rig.Speaker.Prepare(woofSettings);
        rig.Speaker.Prepare(woofSettings); // Still starting: not started twice.
        Assert.Equal(1, rig.StartCount);
        rig.StartGate.SetResult(rig.Woof);
        await rig.PrepareWoofAsync(); // Ready now: preparing again starts nothing.
        Assert.Equal(1, rig.StartCount);
        Assert.Contains("Woof Juno is ready. Voice by Underdog Woof.", rig.Statuses);
        Assert.Contains("Setting up Woof Juno: loading the voice…", rig.Statuses);
        Assert.Equal(["One moment."], rig.Woof.Lines);

        List<string> started = [];
        await rig.Speaker.SpeakLinesAsync(Lines(new SpokenLine("One moment.", () => started.Add("filler")),
            new SpokenLine("", () => started.Add("point")), new SpokenLine(" The Save button. ", () => started.Add("answer"))),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["One moment.", "The Save button."], rig.Woof.Lines);
        Assert.Equal(["filler", "point", "answer"], started);
        Assert.Equal(1, rig.SoundStarts);
        Assert.Empty(rig.Kokoro.SpokenTexts);
        Assert.False(rig.Speaker.IsSpeaking);
        // Kokoro is kept on disk only: downloaded as the backup at each prepare, freed once Woof was ready and again as Woof spoke.
        Assert.Equal((3, 2, 0), (rig.Kokoro.Calls.Count(call => call == "backup"), rig.Kokoro.Calls.Count(call => call == "release"),
            rig.Kokoro.Calls.Count(call => call == "load")));

        rig.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno }); // Licence withdrawn: Kokoro, and ask again.
        Assert.False(rig.Speaker.IsWoofReady);
        Assert.Equal(1, rig.LicenseAsks);
        Assert.True(rig.Woof.IsDisposed); // Woof's helper ends as soon as Kokoro is the voice.
        Assert.Equal("load", rig.Kokoro.Calls[^1]);
        rig.Speaker.Prepare(new VoiceSettings()); // Kokoro again: there is no Woof left to end.
        Assert.False(rig.Speaker.IsWoofReady);
        rig.Speaker.Dispose();
        Assert.True(rig.Kokoro.IsDisposed);
    }

    [Fact]
    public async Task WhileWoofSetsUp_AReplyLoadsKokoroToStandIn_AndKokoroIsFreedAtWoofsFirstReply()
    {
        Rig rig = new() { StartGate = new TaskCompletionSource<IWoofVoice>(TaskCreationOptions.RunContinuationsAsynchronously) };
        rig.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true });
        Assert.Equal(["backup"], rig.Kokoro.Calls); // Woof picked: Kokoro downloaded, not loaded.

        Task kokoroReply = rig.Speaker.SpeakAsync("Not ready yet.", CancellationToken.None); // Kokoro "speaks" until stopped.
        Assert.Equal(["backup", "load"], rig.Kokoro.Calls);
        for (int wait = 0; rig.Kokoro.SpokenTexts.Count == 0 && wait < 500; wait++) await Task.Delay(10);
        Assert.Equal(["Not ready yet."], rig.Kokoro.SpokenTexts);
        rig.StartGate.SetResult(rig.Woof);
        for (int wait = 0; !rig.Speaker.IsWoofReady && wait < 500; wait++) await Task.Delay(10);
        Assert.DoesNotContain("release", rig.Kokoro.Calls); // Ready mid-reply: Kokoro isn't cut off.

        await rig.Speaker.SpeakAsync("Woof now.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await kokoroReply.WaitAsync(TimeSpan.FromSeconds(5)); // Stopped by Woof's reply.
        Assert.Equal(["backup", "load", "release"], rig.Kokoro.Calls);
        Assert.Equal(["One moment.", "Woof now."], rig.Woof.Lines);
    }

    [Fact]
    public async Task PickingKokoroWhileWoofSetsUp_StopsTheSetup_AndEndsTheHelperItStarted()
    {
        Rig rig = new() { StartGate = new TaskCompletionSource<IWoofVoice>(TaskCreationOptions.RunContinuationsAsynchronously) };
        rig.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true });
        rig.Speaker.Prepare(new VoiceSettings());
        rig.StartGate.SetResult(rig.Woof); // The setup finishes after all, without listening for the stop.
        for (int wait = 0; !rig.Woof.IsDisposed && wait < 500; wait++) await Task.Delay(10);

        Assert.True(rig.Woof.IsDisposed);
        Assert.False(rig.Speaker.IsWoofReady);
        Assert.DoesNotContain(rig.Statuses, status => status.StartsWith("Couldn't") || status.StartsWith("Woof Juno is ready"));
        Assert.Equal(["backup", "load"], rig.Kokoro.Calls);
    }

    [Fact]
    public async Task AFillerWoofCantSay_FailsTheSetup_EndsTheHelper_AndLoadsKokoro()
    {
        Rig rig = new();
        rig.Woof.Speak = _ => Failing(0);
        rig.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true });
        for (int wait = 0; rig.Kokoro.Calls.Count < 2 && wait < 500; wait++) await Task.Delay(10);
        Assert.True(rig.Woof.IsDisposed);
        Assert.Contains("Couldn't set up Woof Juno (Woof couldn't say this line.); Kokoro speaks for now. Saving settings tries again.", rig.Statuses);
        Assert.Equal(["backup", "load"], rig.Kokoro.Calls);
    }

    [Fact]
    public async Task ALineThatOnlyPoints_BeforeAnySound_StartsAtOnce()
    {
        Rig rig = new();
        await rig.PrepareWoofAsync();
        bool pointed = false;
        await rig.Speaker.SpeakLinesAsync(Lines(new SpokenLine(" ", () => pointed = true)), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(pointed);
        Assert.Equal(0, rig.SoundStarts);
    }

    [Fact]
    public async Task IfWoofFailsBeforeAnythingIsHeard_KokoroSaysTheWholeReply_ButMidReplyItJustStops()
    {
        Rig rig = new();
        await rig.PrepareWoofAsync();
        rig.Woof.Speak = _ => Failing(0);
        await rig.Speaker.SpeakLinesAsync(Lines(new SpokenLine("First."), new SpokenLine("Second.")), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        rig.Kokoro.StopSpeaking();
        Assert.Equal(["First.", "Second."], rig.Kokoro.SpokenTexts);
        Assert.Equal("load", rig.Kokoro.Calls[^1]); // Loaded to say it instead, and kept while Woof isn't heard.
        Task again = rig.Speaker.SpeakLinesAsync(Lines(new SpokenLine("Again.")), CancellationToken.None);
        for (int wait = 0; rig.Kokoro.SpokenTexts.Count < 3 && wait < 500; wait++) await Task.Delay(10);
        rig.Kokoro.StopSpeaking();
        await again.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["load", "load"], rig.Kokoro.Calls.TakeLast(2)); // Still failing: Kokoro wasn't freed in between.

        rig.Kokoro.SpokenTexts.Clear();
        rig.Woof.Speak = _ => Failing(1);
        await rig.Speaker.SpeakLinesAsync(Lines(new SpokenLine("Third.")), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(rig.Kokoro.SpokenTexts);
        Assert.Equal("release", rig.Kokoro.Calls[^1]); // Woof was heard: Kokoro leaves memory.
    }

    [Fact]
    public async Task StoppingWoofMidReply_EndsTheSpeechQuietly()
    {
        Rig rig = new();
        await rig.PrepareWoofAsync();
        rig.Woof.Speak = _ => Pieces(new float[24000 * 60]); // A minute: still playing when stopped.
        Task speaking = rig.Speaker.SpeakAsync("A long line.", CancellationToken.None);
        for (int wait = 0; rig.SoundStarts == 0 && wait < 500; wait++) await Task.Delay(10);
        Assert.True(rig.Speaker.IsSpeaking);
        rig.Speaker.StopSpeaking();
        await speaking.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(rig.Speaker.IsSpeaking);

        await rig.Speaker.SpeakAsync("   ", CancellationToken.None); // Nothing to say: just stops.
        rig.Speaker.Dispose(); // Closing ends Woof's helper too.
        Assert.True(rig.Woof.IsDisposed);
    }

    [Fact]
    public async Task AFailedSetup_SaysSo_KeepsKokoro_AndTheNextSaveTriesAgain()
    {
        Rig rig = new() { StartFailure = new InvalidOperationException("no network") };
        await rig.PrepareWoofAsync();
        Assert.Contains("Couldn't set up Woof Juno (no network); Kokoro speaks for now. Saving settings tries again.", rig.Statuses);
        Assert.Equal(["backup", "load"], rig.Kokoro.Calls); // Kokoro is the voice until the retry: loaded at once.
        rig.StartFailure = null;
        await rig.PrepareWoofAsync();
        Assert.Equal(2, rig.StartCount);
        Assert.True(rig.Speaker.IsWoofReady);
    }

    private sealed class SignallingKokoro : IKokoroBackup
    {
        public void PrepareAsBackup(VoiceSettings voiceSettings) { }
        public void Release() { }
        public event Action<string>? StatusChanged;
        public event Action? SoundStarted;
        public void Signal()
        {
            StatusChanged?.Invoke("Voice model ready.");
            SoundStarted?.Invoke();
        }
        public bool IsSpeaking => false;
        public void Prepare(VoiceSettings voiceSettings) { }
        public Task SpeakAsync(string text, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SpeakLinesAsync(ChannelReader<SpokenLine> spokenLines, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopSpeaking() { }
        public void Dispose() { }
    }

    [Fact]
    public void KokorosStatusAndSoundStart_PassThrough_EvenWithNobodyListening()
    {
        SignallingKokoro kokoro = new();
        WoofSpeaker speaker = new(kokoro, (_, _) => Task.FromResult<IWoofVoice>(new FakeWoof()),
            () => new KokoroLocalSpeakerTests.FakeWavePlayer(), () => "speakers", []);
        kokoro.Signal(); // Nobody listening yet: nothing to pass on.
        List<string> statuses = [];
        int soundStarts = 0;
        speaker.StatusChanged += statuses.Add;
        speaker.SoundStarted += () => soundStarts++;
        kokoro.Signal();
        Assert.Equal(["Voice model ready."], statuses);
        Assert.Equal(1, soundStarts);
    }

    [Fact]
    public async Task WithNobodyListening_WoofStillSetsUp_Speaks_AndAFailedSetupIsQuiet()
    {
        Rig rig = new(isListening: false);
        await rig.PrepareWoofAsync();
        Assert.True(rig.Speaker.IsWoofReady);
        await rig.Speaker.SpeakAsync("Hello.", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["One moment.", "Hello."], rig.Woof.Lines);
        rig.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno }); // Licence withdrawn, nobody to ask.
        Assert.False(rig.Speaker.IsWoofReady);

        Rig failing = new(isListening: false) { StartFailure = new InvalidOperationException("offline") };
        failing.Speaker.Prepare(new VoiceSettings { VoiceEngine = TextToSpeechEngineKind.WoofJuno, WoofLicenseAccepted = true });
        for (int wait = 0; failing.StartCount == 0 && wait < 500; wait++) await Task.Delay(10);
        Assert.False(failing.Speaker.IsWoofReady);
    }

    [Fact]
    public async Task DisposingWhileSettingUp_EndsTheSetupQuietly()
    {
        Rig rig = new() { StartFailure = new OperationCanceledException() };
        rig.Speaker.Dispose();
        await rig.PrepareWoofAsync();
        Assert.DoesNotContain(rig.Statuses, status => status.StartsWith("Couldn't"));
    }
}
