using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Clicky.Windows.Automation;

/// <summary>
/// One UI Automation read at a time, on its own MTA thread, given up on at the caller's budget. A timed-out COM call can't be
/// aborted safely, so its slot is kept until it really exits: repeated turns can't pile up threads, and a hung read isn't
/// joined by another one. Each reader (outline, page, highlight, snap) has its own.
/// </summary>
internal sealed class UiaReadOperation(string name)
{
    private int isReading;

    /// <summary>The read's result; default when it failed, was too slow, or another read still holds the slot.</summary>
    internal async Task<T?> ReadAsync<T>(Func<T?> read, TimeSpan budget, Action<Thread>? startReader = null)
    {
        startReader ??= StartReader;
        if (Interlocked.CompareExchange(ref isReading, 1, 0) != 0) return default;
        TaskCompletionSource<T?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread reader = new(() =>
        {
            T? value = default;
            // The type only: a provider's message can carry what's on screen into the log.
            try { value = read(); }
            catch (Exception exception) { Trace.WriteLine($"{name} skipped ({exception.GetType().Name})."); }
            finally
            {
                Interlocked.Exchange(ref isReading, 0);
                result.TrySetResult(value);
            }
        }) { IsBackground = true, Name = $"Pointling {name.ToLowerInvariant()}" };
        try
        {
            startReader(reader);
        }
        catch
        {
            Interlocked.Exchange(ref isReading, 0);
            throw;
        }
        if (await Task.WhenAny(result.Task, Task.Delay(budget)).ConfigureAwait(false) != result.Task)
        {
            Trace.WriteLine($"{name} exceeded its caller budget; skipped.");
            return default;
        }
        return await result.Task.ConfigureAwait(false);
    }

    [ExcludeFromCodeCoverage(Justification = "Starts the native MTA thread; startup-failure cleanup uses an injected starter and MTA behavior has its own test.")]
    private static void StartReader(Thread reader)
    {
        reader.SetApartmentState(ApartmentState.MTA);
        reader.Start();
    }
}
