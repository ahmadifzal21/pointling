using System.Buffers.Binary;
using Clicky.Windows.Voice;
using NAudio.Dmo;
using NAudio.Dsp;
using NAudio.Wave;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Turns one capture device's buffers into the 16 kHz mono floats the speech models want: channels averaged, then resampled with
/// NAudio's WDL resampler. WASAPI shared mode hands over the device's mix format (usually 48 kHz stereo 32-bit float, often
/// WAVE_FORMAT_EXTENSIBLE), so float and 16/24/32-bit PCM are read. One converter per open device: the resampler keeps state
/// between buffers, so pieces join without clicks.
/// </summary>
internal sealed class MeetingAudioConverter
{
    private readonly WaveFormat format;
    private readonly WdlResampler? resampler;
    private long inputFramesResampled, outputSamplesResampled;

    /// <exception cref="NotSupportedException">The device's format isn't float or 16/24/32-bit PCM.</exception>
    public MeetingAudioConverter(WaveFormat format)
    {
        if (!IsSupported(format)) throw new NotSupportedException($"Meeting capture can't read {format} audio.");
        this.format = format;
        if (format.SampleRate == SpeechClip.SampleRateHertz) return;
        resampler = new WdlResampler();
        resampler.SetMode(true, 2, false); // NAudio's WdlResamplingSampleProvider settings: interpolating, 2 low-pass filter passes.
        resampler.SetFilterParms();
        resampler.SetFeedMode(true); // Driven by the input: each buffer goes in whole.
        resampler.SetRates(format.SampleRate, SpeechClip.SampleRateHertz);
    }

    public float[] Convert(byte[] buffer, int byteCount) => Resample(Downmix(buffer.AsSpan(0, byteCount), format));

    private float[] Resample(float[] mono)
    {
        if (resampler is null || mono.Length == 0) return mono;
        resampler.ResamplePrepare(mono.Length, 1, out float[] inputBuffer, out int inputOffset);
        mono.CopyTo(inputBuffer, inputOffset);
        // Asked for exactly the samples the input so far is worth: the resampler fills whatever room it is given, and more room
        // than that stretches the audio (47-frame buffers came out 2 % long, 1-frame ones 50 %), so the room is counted across buffers.
        inputFramesResampled += mono.Length;
        long outputSamplesDue = inputFramesResampled * SpeechClip.SampleRateHertz / format.SampleRate;
        float[] output = new float[outputSamplesDue - outputSamplesResampled];
        int outputCount = resampler.ResampleOut(output, 0, mono.Length, output.Length, 1);
        outputSamplesResampled += outputCount;
        return output[..outputCount];
    }

    /// <summary>Each whole frame of <paramref name="bytes"/> as one -1..1 sample, the average of its channels; a partial frame is ignored.</summary>
    internal static float[] Downmix(ReadOnlySpan<byte> bytes, WaveFormat format)
    {
        int bytesPerSample = format.BitsPerSample / 8;
        bool isFloat = IsFloat(format);
        float[] mono = new float[bytes.Length / format.BlockAlign];
        for (int frame = 0; frame < mono.Length; frame++)
        {
            float sum = 0;
            for (int channel = 0; channel < format.Channels; channel++)
            {
                sum += ReadSample(bytes.Slice(frame * format.BlockAlign + channel * bytesPerSample, bytesPerSample), isFloat);
            }
            mono[frame] = sum / format.Channels;
        }
        return mono;
    }

    internal static bool IsSupported(WaveFormat format) => format.Channels > 0
        && (IsFloat(format) ? format.BitsPerSample == 32 : IsPcm(format) && format.BitsPerSample is 16 or 24 or 32);

    private static bool IsFloat(WaveFormat format) => format.Encoding == WaveFormatEncoding.IeeeFloat
        || format is WaveFormatExtensible { SubFormat: var subFormat } && subFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;

    private static bool IsPcm(WaveFormat format) => format.Encoding == WaveFormatEncoding.Pcm
        || format is WaveFormatExtensible { SubFormat: var subFormat } && subFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM;

    private static float ReadSample(ReadOnlySpan<byte> sample, bool isFloat) => isFloat
        ? BinaryPrimitives.ReadSingleLittleEndian(sample)
        : sample.Length switch
        {
            2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
            3 => ((sample[2] << 24) | (sample[1] << 16) | (sample[0] << 8)) / 2147483648f, // 24-bit moved to the top of an int keeps its sign.
            _ => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
        };
}
