using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public sealed class WhisperModelFileTests : IDisposable
{
    private readonly string scratchModelsFolderPath = Path.Combine(Path.GetTempPath(), "ClickyTests", Guid.NewGuid().ToString("N"), "models");

    private sealed class FakeModelServer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class NonSeekableStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }

    /// <summary>Sends its first bytes, then nothing until cancelled: a server that stalls mid-download.</summary>
    private sealed class StallingStream() : MemoryStream(new byte[10])
    {
        public override bool CanSeek => false;
        private bool hasSent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!hasSent) { hasSent = true; return await base.ReadAsync(buffer, cancellationToken); }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>A model table holding only <paramref name="name"/>, with the hash and size of <paramref name="bytes"/>.</summary>
    private static Dictionary<string, (string Sha256, long Size)> Table(string name, byte[] bytes) =>
        new() { [name] = (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length) };

    [Fact]
    public async Task MissingModel_IsDownloadedFromWhisperCppRepository_WithProgressToHundred()
    {
        byte[] modelBytes = Enumerable.Range(0, 200_000).Select(byteIndex => (byte)byteIndex).ToArray();
        FakeModelServer fakeModelServer = new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(modelBytes) });
        List<int> reportedPercents = [];

        string modelFilePath = await WhisperModelFile.EnsureDownloadedAsync("base.en", reportedPercents.Add,
            new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None, Table("base.en", modelBytes));

        Assert.Equal(Path.Combine(scratchModelsFolderPath, "ggml-base.en.bin"), modelFilePath);
        Assert.Equal(modelBytes, File.ReadAllBytes(modelFilePath));
        Assert.False(File.Exists(modelFilePath + ".part"));
        Assert.Equal("https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.en.bin",
            fakeModelServer.RequestedUris.Single().ToString());
        Assert.Equal(100, reportedPercents[^1]);
        Assert.Equal(reportedPercents.Distinct(), reportedPercents); // Each percent reported once.
    }

    [Fact]
    public async Task UnknownLength_StillDownloads_ReportingZero()
    {
        // A non-seekable stream gives the response no Content-Length.
        FakeModelServer fakeModelServer = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[100_000]))
        });
        List<int> reportedPercents = [];

        string modelFilePath = await WhisperModelFile.EnsureDownloadedAsync("tiny.en", reportedPercents.Add,
            new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None, Table("tiny.en", new byte[100_000]));

        Assert.Equal(100_000, new FileInfo(modelFilePath).Length);
        Assert.Equal([0], reportedPercents);
    }

    [Fact]
    public async Task CachedModel_IsReturnedWithoutDownloading()
    {
        Directory.CreateDirectory(scratchModelsFolderPath);
        string cachedModelFilePath = Path.Combine(scratchModelsFolderPath, "ggml-small.en.bin");
        File.WriteAllBytes(cachedModelFilePath, [1, 2, 3]);
        FakeModelServer fakeModelServer = new(_ => throw new InvalidOperationException("must not download"));

        string modelFilePath = await WhisperModelFile.EnsureDownloadedAsync("small.en", _ => { },
            new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None, Table("small.en", [1, 2, 3]));

        Assert.Equal(cachedModelFilePath, modelFilePath);
        Assert.Empty(fakeModelServer.RequestedUris);
    }

    [Fact]
    public async Task ACachedModelThatFailsItsHash_IsDeleted_AndNotLoaded()
    {
        Directory.CreateDirectory(scratchModelsFolderPath);
        string cachedModelFilePath = Path.Combine(scratchModelsFolderPath, "ggml-small.en.bin");
        File.WriteAllBytes(cachedModelFilePath, [6, 6, 6]);
        FakeModelServer fakeModelServer = new(_ => throw new InvalidOperationException("must not download"));

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() => WhisperModelFile.EnsureDownloadedAsync("small.en",
            _ => { }, new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None, Table("small.en", [1, 2, 3])));

        Assert.Equal("ggml-small.en.bin doesn't match its expected hash.", exception.Message);
        Assert.False(File.Exists(cachedModelFilePath)); // Downloaded again next time.
    }

    [Fact]
    public async Task AServerThatSendsMoreThanTheModelsSize_IsRefused_AndLeavesNoModelFile()
    {
        FakeModelServer fakeModelServer = new(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableStream(new byte[300_000]))
        });

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() => WhisperModelFile.EnsureDownloadedAsync("tiny.en",
            _ => { }, new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None, Table("tiny.en", new byte[100_000])));

        Assert.Contains("more than its 100000 bytes", exception.Message);
        Assert.False(File.Exists(Path.Combine(scratchModelsFolderPath, "ggml-tiny.en.bin")));
    }

    [Fact]
    public async Task AServerThatStallsMidDownload_TimesOut_AndACancelStaysACancel()
    {
        HttpClient Stalling() => new(new FakeModelServer(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) }));
        string filePath = Path.Combine(scratchModelsFolderPath, "stalled.bin");

        TimeoutException timeout = await Assert.ThrowsAsync<TimeoutException>(() => ModelFileDownload.DownloadAsync("https://example.test/m.bin", filePath,
            "the test model", _ => { }, Stalling(), CancellationToken.None, stallTimeout: TimeSpan.FromMilliseconds(50)));
        Assert.Equal("Couldn't download the test model: the server sent nothing for 0 s.", timeout.Message);

        using CancellationTokenSource cancel = new(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ModelFileDownload.DownloadAsync("https://example.test/m.bin", filePath,
            "the test model", _ => { }, Stalling(), cancel.Token, stallTimeout: TimeSpan.FromSeconds(30)));
        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public async Task HttpError_IsReported_AndLeavesNoModelFile()
    {
        FakeModelServer fakeModelServer = new(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WhisperModelFile.EnsureDownloadedAsync("nope.en", _ => { }, new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None,
                Table("nope.en", [1])));

        Assert.Contains("HTTP 404", exception.Message);
        Assert.False(File.Exists(Path.Combine(scratchModelsFolderPath, "ggml-nope.en.bin")));
    }

    [Fact]
    public async Task InvalidModelName_IsRejectedBeforeAnyRequest()
    {
        FakeModelServer fakeModelServer = new(_ => throw new InvalidOperationException("must not download"));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            WhisperModelFile.EnsureDownloadedAsync(@"..\..\evil", _ => { }, new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None));
        // A well-formed name not at the pinned commit: its file couldn't be checked.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            WhisperModelFile.EnsureDownloadedAsync("large-v9", _ => { }, new HttpClient(fakeModelServer), scratchModelsFolderPath, CancellationToken.None));
        Assert.Empty(fakeModelServer.RequestedUris);
    }

    [Fact]
    public async Task ProductionOverload_FindsTheModelAlreadyCachedInTheModelsFolder()
    {
        string cachedBaseEnModelPath = VoiceTestAudio.CachedBaseEnModelPath;

        Assert.Equal(cachedBaseEnModelPath, await WhisperModelFile.EnsureDownloadedAsync("base.en", _ => { }, CancellationToken.None));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(@"models")]
    [InlineData(@"..\models")]
    [InlineData(@"\models")]
    [InlineData(@"\\fileserver\share\models")] // A network share: someone else's disk.
    [InlineData(@"\\?\UNC\fileserver\share\models")]
    public void ModelsFolder_EmptyOrNotAFullPath_UsesTheDefault(string? configuredModelsFolder)
    {
        Assert.Equal(ModelFileDownload.DefaultModelsFolderPath, ModelFileDownload.ResolveModelsFolderPath(configuredModelsFolder));
    }

    [Fact]
    public void ModelsFolder_FullPath_IsUsed_WithEnvironmentVariablesExpanded()
    {
        Assert.Equal(@"D:\ClickyData\models", ModelFileDownload.ResolveModelsFolderPath(@" D:\ClickyData\models "));
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE")!, "clicky-models"),
            ModelFileDownload.ResolveModelsFolderPath(@"%USERPROFILE%\clicky-models"));
    }

    public void Dispose()
    {
        string scratchRootPath = Path.GetDirectoryName(scratchModelsFolderPath)!;
        if (Directory.Exists(scratchRootPath)) Directory.Delete(scratchRootPath, recursive: true);
    }
}
