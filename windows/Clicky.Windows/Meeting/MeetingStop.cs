namespace Clicky.Windows.Meeting;

/// <summary>
/// Stop &amp; save for one meeting, however often it is pressed: the first press stops the meeting, then saves it. A press while
/// that runs waits for the same save, one after a failed save (or a failed stop) tries only the save again, and one after it
/// worked gets the same file. Called on the UI thread.
/// </summary>
/// <param name="stopAsync">Stops hearing the meeting and gathers its last words; runs once.</param>
/// <param name="saveAsync">Writes the notes and returns their path; null when the meeting never started, so there is nothing to save.</param>
internal sealed class MeetingStop(Func<Task> stopAsync, Func<Task<string?>> saveAsync)
{
    private Task<string?>? saving;

    public Task<string?> RunAsync()
    {
        if (saving is null || saving.IsFaulted || saving.IsCanceled) saving = SaveAsync(stopFirst: saving is null);
        return saving;
    }

    /// <summary>The last save failed and no retry has started: the controller lets the meeting go if its panel closes now.</summary>
    internal bool LastSaveFailed => saving is { IsFaulted: true } or { IsCanceled: true };

    private async Task<string?> SaveAsync(bool stopFirst)
    {
        if (stopFirst) await stopAsync().ConfigureAwait(false);
        return await saveAsync().ConfigureAwait(false);
    }
}
