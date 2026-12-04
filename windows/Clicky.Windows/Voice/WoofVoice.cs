using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Clicky.Windows.Voice;

/// <summary>Woof Juno, ready to speak: each line comes back as audio pieces (24 kHz floats) as Woof makes them.</summary>
internal interface IWoofVoice : IDisposable
{
    IAsyncEnumerable<float[]> SpeakAsync(string text, CancellationToken cancellationToken);
}

/// <summary>
/// Talks to woof_helper.py over its stdin and stdout (the protocol is in the script). The helper makes one line at a time;
/// a line that was stopped still finishes in the helper, and its leftover pieces are dropped here.
/// </summary>
internal sealed class WoofVoice : IWoofVoice
{
    private readonly Stream requests;
    private readonly Action onDispose;
    private readonly ConcurrentDictionary<int, Channel<float[]>> openLines = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private int lastLineId;
    private volatile bool hasEnded;

    /// <param name="frames">The helper's stdout.</param>
    /// <param name="requests">The helper's stdin.</param>
    /// <param name="onDispose">Ends the helper.</param>
    public WoofVoice(Stream frames, Stream requests, Action onDispose)
    {
        this.requests = requests;
        this.onDispose = onDispose;
        _ = ReadFramesAsync(frames);
    }

    /// <summary>Completes when the helper has loaded Woof; fails if it ends first.</summary>
    public Task Ready => ready.Task;

    public async IAsyncEnumerable<float[]> SpeakAsync(string text, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (hasEnded) throw new IOException("The Woof helper has stopped.");
        int lineId = Interlocked.Increment(ref lastLineId);
        Channel<float[]> pieces = Channel.CreateUnbounded<float[]>();
        openLines[lineId] = pieces;
        try
        {
            byte[] request = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id = lineId, text }) + "\n");
            await writeLock.WaitAsync(cancellationToken);
            try
            {
                await requests.WriteAsync(request, cancellationToken);
                await requests.FlushAsync(cancellationToken);
            }
            finally
            {
                writeLock.Release();
            }
            await foreach (float[] piece in pieces.Reader.ReadAllAsync(cancellationToken)) yield return piece;
        }
        finally
        {
            openLines.TryRemove(lineId, out _);
        }
    }

    private async Task ReadFramesAsync(Stream frames)
    {
        Exception ending = new IOException("The Woof helper stopped.");
        try
        {
            byte[] header = new byte[8];
            while (await ReadExactlyOrEndAsync(frames, header))
            {
                int lineId = BinaryPrimitives.ReadInt32LittleEndian(header);
                int count = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                float[]? samples = null;
                if (count > 0)
                {
                    byte[] data = new byte[count * sizeof(float)];
                    if (!await ReadExactlyOrEndAsync(frames, data)) break;
                    samples = new float[count];
                    Buffer.BlockCopy(data, 0, samples, 0, data.Length); // Little-endian floats, as on every Windows PC.
                }
                if (lineId == -1 && count == 0)
                {
                    ready.TrySetResult();
                    continue;
                }
                if (!openLines.TryGetValue(lineId, out Channel<float[]>? pieces)) continue; // A stopped line's leftovers.
                if (samples is not null) pieces.Writer.TryWrite(samples);
                else pieces.Writer.TryComplete(count == 0 ? null : new InvalidOperationException("Woof couldn't say this line."));
            }
        }
        catch (Exception exception)
        {
            ending = exception;
        }
        hasEnded = true;
        ready.TrySetException(ending);
        foreach (Channel<float[]> pieces in openLines.Values) pieces.Writer.TryComplete(ending);
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer)
    {
        int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
        return read == buffer.Length;
    }

    public void Dispose()
    {
        hasEnded = true;
        onDispose();
    }

    /// <summary>Starts woof_helper.py in Woof's Python environment and waits until Woof is loaded.</summary>
    [ExcludeFromCodeCoverage(Justification = "Starts the real Python helper; WoofVoice is tested over in-memory streams.")]
    public static async Task<WoofVoice> StartAsync(string python, string helperScript, string woofFolder, CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(python, ["-I", helperScript, woofFolder])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // Woof runs about ten times slower with numpy's BLAS on many threads.
        startInfo.Environment["OPENBLAS_NUM_THREADS"] = "1";
        startInfo.Environment["OMP_NUM_THREADS"] = "1";
        Process process = Process.Start(startInfo)!;
        process.ErrorDataReceived += [ExcludeFromCodeCoverage] (_, line) => { if (line.Data is { Length: > 0 }) Console.WriteLine($"Woof helper: {line.Data}"); };
        process.BeginErrorReadLine();
        WoofVoice voice = new(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, [ExcludeFromCodeCoverage] () =>
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            process.Dispose();
        });
        try
        {
            await voice.Ready.WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
        }
        catch
        {
            voice.Dispose();
            throw;
        }
        return voice;
    }
}
