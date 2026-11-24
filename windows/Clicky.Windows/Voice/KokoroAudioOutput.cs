using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Clicky.Windows.Voice;

/// <summary>
/// The sound output Kokoro plays through, opened once and kept. Opening a Windows audio device took 0.3–1.3 s on the dev PC
/// (WinMM and WASAPI alike), and it used to happen before every reply's first sound (E12 T12.2). Each reply plays its own
/// buffer through it, so a reply being stopped can't touch the next reply's audio. It is reopened when Windows' default
/// output device changes (headphones plugged in) or the device fails.
/// </summary>
internal sealed class KokoroAudioOutput(Func<IWavePlayer> createWavePlayer, WaveFormat waveFormat, Func<string?> getDefaultOutputDeviceId)
    : IDisposable
{
    private readonly object outputLock = new();
    private Task<Device>? openDevice; // Guarded by outputLock.

    /// <summary>An open sound device; idle (stopped) between replies.</summary>
    internal sealed class Device(IWavePlayer player, string? deviceId, WaveFormat waveFormat) : IWaveProvider
    {
        private readonly object playbackLock = new();
        private volatile IWaveProvider? currentAudio;

        public IWavePlayer Player { get; } = player;
        public string? DeviceId { get; } = deviceId;
        public WaveFormat WaveFormat { get; } = waveFormat;

        /// <summary>Plays <paramref name="audio"/> from now on; any earlier reply's audio is cut off.</summary>
        public void Play(IWaveProvider audio)
        {
            lock (playbackLock)
            {
                currentAudio = audio;
                Player.Play();
            }
        }

        /// <summary>Stops the device, but only while it is still playing <paramref name="audio"/> (a newer reply keeps it).</summary>
        public void Stop(IWaveProvider audio)
        {
            lock (playbackLock)
            {
                if (currentAudio != audio) return;
                Player.Stop();
                currentAudio = null;
            }
        }

        /// <summary>Read by the device: the current reply's audio, or silence.</summary>
        int IWaveProvider.Read(byte[] buffer, int offset, int count)
        {
            if (currentAudio is { } audio) return audio.Read(buffer, offset, count);
            Array.Clear(buffer, offset, count);
            return count;
        }
    }

    /// <summary>
    /// The open device, or one opening on a worker thread when there is none yet or the default device changed. A reply calls this
    /// before synthesizing, so a device that has to open does so alongside the first chunk.
    /// </summary>
    public Task<Device> GetOrOpenAsync()
    {
        string? deviceId = getDefaultOutputDeviceId();
        lock (outputLock)
        {
            if (openDevice is { IsCompletedSuccessfully: true } openTask)
            {
                if (openTask.Result.DeviceId == deviceId) return openTask;
                openTask.Result.Player.Dispose(); // The default output changed: follow it.
            }
            else if (openDevice is { IsCompleted: false } openingTask)
            {
                return openingTask;
            }

            Task<Device> opening = Task.Run(() => Open(deviceId));
            opening.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted); // Retried on the next call.
            openDevice = opening;
            return opening;
        }
    }

    private Device Open(string? deviceId)
    {
        IWavePlayer player = createWavePlayer();
        Device device = new(player, deviceId, waveFormat);
        try
        {
            player.Init(device);
        }
        catch
        {
            player.Dispose();
            throw;
        }

        player.PlaybackStopped += (_, stoppedEventArgs) =>
        {
            if (stoppedEventArgs.Exception is null) return; // Stopped on purpose.
            lock (outputLock)
            {
                if (openDevice is { IsCompletedSuccessfully: true } openTask && openTask.Result == device) openDevice = null;
            }
        };
        return device;
    }

    /// <summary>The default playback device's id, or null when there is none (opening then fails and the Windows voice speaks).</summary>
    internal static string? GetDefaultOutputDeviceId() => GetDefaultOutputDeviceId(() =>
    {
        using MMDeviceEnumerator deviceEnumerator = new();
        using MMDevice defaultDevice = deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return defaultDevice.ID;
    });

    /// <summary>Takes the device lookup so tests can make it fail.</summary>
    internal static string? GetDefaultOutputDeviceId(Func<string> readDefaultOutputDeviceId)
    {
        try
        {
            return readDefaultOutputDeviceId();
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
        lock (outputLock)
        {
            if (openDevice is { IsCompletedSuccessfully: true } openTask) openTask.Result.Player.Dispose();
            openDevice = null;
        }
    }
}
