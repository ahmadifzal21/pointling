using System.IO;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingStopTests
{
    private sealed class Rig
    {
        public int Stops { get; private set; }
        public int Saves { get; private set; }
        public Queue<Func<Task<string?>>> SaveResults { get; } = [];
        public MeetingStop Stop { get; }

        public Rig(Func<Task>? stop = null)
        {
            Stop = new MeetingStop(
                () => { Stops++; return stop?.Invoke() ?? Task.CompletedTask; },
                () => { Saves++; return SaveResults.Count > 0 ? SaveResults.Dequeue()() : Task.FromResult<string?>("notes.md"); });
        }
    }

    [Fact]
    public async Task TheFirstPress_StopsTheMeeting_ThenSavesIt()
    {
        Rig rig = new();

        Assert.Equal("notes.md", await rig.Stop.RunAsync());
        Assert.Equal((1, 1), (rig.Stops, rig.Saves));
    }

    [Fact]
    public async Task APressAfterAFailedSave_TriesOnlyTheSaveAgain()
    {
        Rig rig = new();
        rig.SaveResults.Enqueue(() => throw new IOException("disk full"));
        rig.SaveResults.Enqueue(() => Task.FromCanceled<string?>(new CancellationToken(canceled: true)));

        await Assert.ThrowsAsync<IOException>(rig.Stop.RunAsync);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(rig.Stop.RunAsync);
        Assert.Equal("notes.md", await rig.Stop.RunAsync());

        Assert.Equal((1, 3), (rig.Stops, rig.Saves));
    }

    [Fact]
    public async Task AFailedStop_StillLeavesTheSaveToBeTriedAgain()
    {
        Rig rig = new(stop: () => throw new InvalidOperationException("the capture wouldn't close"));

        await Assert.ThrowsAsync<InvalidOperationException>(rig.Stop.RunAsync);
        Assert.Equal("notes.md", await rig.Stop.RunAsync());

        Assert.Equal((1, 1), (rig.Stops, rig.Saves));
    }

    [Fact]
    public async Task APressWhileSaving_WaitsForTheSameSave_AndOneAfterItWorked_GetsTheSameFile()
    {
        TaskCompletionSource<string?> saving = new();
        Rig rig = new();
        rig.SaveResults.Enqueue(() => saving.Task);

        Task<string?> first = rig.Stop.RunAsync();
        Task<string?> second = rig.Stop.RunAsync();
        saving.SetResult("notes.md");

        Assert.Same(first, second);
        Assert.Equal("notes.md", await first);
        Assert.Equal("notes.md", await rig.Stop.RunAsync());
        Assert.Equal((1, 1), (rig.Stops, rig.Saves));
    }

    [Fact]
    public async Task NothingToSave_IsNull()
    {
        Rig rig = new();
        rig.SaveResults.Enqueue(() => Task.FromResult<string?>(null));

        Assert.Null(await rig.Stop.RunAsync());
    }

    [Fact]
    public async Task TheLastSaveFailed_AfterAThrownOrCancelledSave_NotBeforeAnyPress_WhileTheRetryRuns_OrOnceItWorked()
    {
        TaskCompletionSource<string?> retry = new();
        Rig rig = new();
        rig.SaveResults.Enqueue(() => throw new IOException("disk full"));
        rig.SaveResults.Enqueue(() => Task.FromCanceled<string?>(new CancellationToken(canceled: true)));
        rig.SaveResults.Enqueue(() => retry.Task);
        Assert.False(rig.Stop.LastSaveFailed);

        await Assert.ThrowsAsync<IOException>(rig.Stop.RunAsync);
        Assert.True(rig.Stop.LastSaveFailed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(rig.Stop.RunAsync);
        Assert.True(rig.Stop.LastSaveFailed);

        Task<string?> retrying = rig.Stop.RunAsync();
        Assert.False(rig.Stop.LastSaveFailed);
        retry.SetResult("notes.md");
        Assert.Equal("notes.md", await retrying);
        Assert.False(rig.Stop.LastSaveFailed);
    }

    [Fact]
    public async Task TheLastSaveDidntFail_WhenThereWasNothingToSave()
    {
        Rig rig = new();
        rig.SaveResults.Enqueue(() => Task.FromResult<string?>(null));

        Assert.Null(await rig.Stop.RunAsync());
        Assert.False(rig.Stop.LastSaveFailed);
    }
}
