using System.Diagnostics;
using Clicky.Windows.Voice;
using Xunit.Abstractions;

namespace Clicky.Windows.Tests;

/// <summary>
/// Opt-in and silent: sets Woof Juno up for real in the folder named by CLICKY_LIVE_WOOF (downloads whatever is missing,
/// uses the PC's Python or installs one, makes the venv with numpy), starts woof_helper.py and has it say a line. Run with
/// <c>$env:CLICKY_LIVE_WOOF="D:\somewhere\woof"; dotnet test --filter Category=LiveWoof --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Category", "LiveWoof")]
public sealed class LiveWoofTests(ITestOutputHelper output)
{
    [Fact]
    public async Task WoofJuno_IsSetUp_AndSaysALine()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_WOOF") is not { Length: > 0 } woofFolder) return;
        WoofSetup setup = new(woofFolder, new HttpClient(), WoofSetup.FindInstalledPythons, WoofSetup.RunProcessAsync);
        Stopwatch stopwatch = Stopwatch.StartNew();
        string python = await setup.EnsureReadyAsync(output.WriteLine, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(15));
        output.WriteLine($"setup {stopwatch.ElapsedMilliseconds} ms, python {python}");

        stopwatch.Restart();
        using WoofVoice voice = await WoofVoice.StartAsync(python, Path.Combine(AppContext.BaseDirectory, "Voice", "woof_helper.py"),
            woofFolder, CancellationToken.None);
        output.WriteLine($"helper ready {stopwatch.ElapsedMilliseconds} ms");

        stopwatch.Restart();
        long firstPieceMs = -1;
        int sampleCount = 0;
        await foreach (float[] piece in voice.SpeakAsync("Your order 4471 ships on 03/12 for $1,249.99.", CancellationToken.None))
        {
            if (firstPieceMs < 0) firstPieceMs = stopwatch.ElapsedMilliseconds;
            sampleCount += piece.Length;
        }
        output.WriteLine($"first piece {firstPieceMs} ms, {sampleCount / 24000.0:F1} s of audio in {stopwatch.ElapsedMilliseconds} ms");
        Assert.True(sampleCount > 24000, "at least a second of speech");
    }
}
