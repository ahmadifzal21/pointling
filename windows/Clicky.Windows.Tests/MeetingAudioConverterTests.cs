using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Clicky.Windows.Meeting;
using NAudio.Dmo;
using NAudio.Wave;

namespace Clicky.Windows.Tests;

public sealed class MeetingAudioConverterTests
{
    [Fact]
    public void Downmix_AveragesTheChannelsOfFloatAudio()
    {
        byte[] bytes = FloatBytes(0.5f, -0.5f, 1f, 0f, -0.25f, -0.75f);
        Assert.Equal([0f, 0.5f, -0.5f], MeetingAudioConverter.Downmix(bytes, WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)));
        Assert.Equal([0f, 0.5f, -0.5f], MeetingAudioConverter.Downmix(bytes, new WaveFormatExtensible(48000, 32, 2)));
    }

    [Fact]
    public void Downmix_ReadsSixteenTwentyFourAndThirtyTwoBitPcm()
    {
        byte[] sixteenBit = new byte[6];
        BinaryPrimitives.WriteInt16LittleEndian(sixteenBit, 16384);
        BinaryPrimitives.WriteInt16LittleEndian(sixteenBit.AsSpan(2), short.MinValue);
        BinaryPrimitives.WriteInt16LittleEndian(sixteenBit.AsSpan(4), -16384);
        Assert.Equal([0.5f, -1f, -0.5f], MeetingAudioConverter.Downmix(sixteenBit, new WaveFormat(16000, 16, 1)));
        Assert.Equal([0.5f, -1f, -0.5f], MeetingAudioConverter.Downmix(sixteenBit, new WaveFormatExtensible(16000, 16, 1)));

        byte[] twentyFourBit = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0]; // +0x400000 and -0x400000.
        Assert.Equal([0.5f, -0.5f], MeetingAudioConverter.Downmix(twentyFourBit, new WaveFormat(16000, 24, 1)));

        byte[] thirtyTwoBit = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(thirtyTwoBit, 1 << 30);
        BinaryPrimitives.WriteInt32LittleEndian(thirtyTwoBit.AsSpan(4), -(1 << 30));
        Assert.Equal([0f], MeetingAudioConverter.Downmix(thirtyTwoBit, new WaveFormat(16000, 32, 2)));
        Assert.Equal([0.5f, -0.5f], MeetingAudioConverter.Downmix(thirtyTwoBit, new WaveFormat(16000, 32, 1)));
    }

    [Fact]
    public void Downmix_IgnoresAPartialFrame_AndReturnsNothingForNoBytes()
    {
        byte[] sevenBytes = new byte[7];
        BinaryPrimitives.WriteInt16LittleEndian(sevenBytes, 16384);
        BinaryPrimitives.WriteInt16LittleEndian(sevenBytes.AsSpan(2), 16384);
        Assert.Equal([0.5f], MeetingAudioConverter.Downmix(sevenBytes, new WaveFormat(16000, 16, 2)));
        Assert.Empty(MeetingAudioConverter.Downmix([], new WaveFormat(16000, 16, 2)));
    }

    [Fact]
    public void Constructor_RefusesFormatsItCantRead()
    {
        Assert.True(MeetingAudioConverter.IsSupported(new WaveFormatExtensible(48000, 24, 2)));
        Assert.False(MeetingAudioConverter.IsSupported(new WaveFormat(16000, 8, 1)));
        Assert.False(MeetingAudioConverter.IsSupported(WaveFormat.CreateCustomFormat(WaveFormatEncoding.IeeeFloat, 48000, 1, 384000, 8, 64)));
        Assert.False(MeetingAudioConverter.IsSupported(WaveFormat.CreateCustomFormat(WaveFormatEncoding.Adpcm, 16000, 1, 8000, 256, 4)));
        Assert.False(MeetingAudioConverter.IsSupported(WaveFormat.CreateCustomFormat(WaveFormatEncoding.Pcm, 16000, 0, 0, 0, 16)));
        Assert.False(MeetingAudioConverter.IsSupported(ExtensibleWithSubFormat(AudioMediaSubtypes.MEDIASUBTYPE_MPEG1Payload)));
        Assert.True(MeetingAudioConverter.IsSupported(ExtensibleWithSubFormat(AudioMediaSubtypes.MEDIASUBTYPE_PCM)));
        NotSupportedException refusal = Assert.Throws<NotSupportedException>(() => new MeetingAudioConverter(new WaveFormat(16000, 8, 1)));
        Assert.Contains("can't read", refusal.Message);
    }

    [Fact]
    public void Convert_PassesSixteenKilohertzMonoThrough()
    {
        MeetingAudioConverter converter = new(WaveFormat.CreateIeeeFloatWaveFormat(16000, 1));
        byte[] bytes = FloatBytes(0.1f, 0.2f, -0.3f);
        Assert.Equal([0.1f, 0.2f, -0.3f], converter.Convert(bytes, bytes.Length));
    }

    [Theory]
    [InlineData(48000, 480)] // The usual mix format, in WASAPI's 10 ms packets.
    [InlineData(44100, 441)]
    [InlineData(48000, 1)]
    [InlineData(48000, 2)]
    [InlineData(48000, 3)]
    [InlineData(48000, 7)]
    [InlineData(48000, 47)]
    [InlineData(44100, 7)]
    public void Convert_ResamplesAToneToSixteenKilohertz_KeepingItsPitchLevelAndLength(int sampleRate, int framesPerBuffer)
    {
        MeetingAudioConverter converter = new(WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 2));
        float[] output = ConvertTone(converter, sampleRate, channels: 2, framesPerBuffer, toneHertz: 1000, seconds: 2);

        Assert.InRange(output.Length, 32000 - 64, 32000 + 2); // The filter holds back a few samples, never adds any.
        float[] steady = output[4000..28000]; // 1.5 s, past the filter's start.
        Assert.InRange(ZeroCrossings(steady) / 1.5, 1990, 2010); // 1 kHz: two crossings a cycle.
        Assert.InRange(RootMeanSquare(steady), 0.5 * 0.7071 * 0.95, 0.5 * 0.7071 * 1.05);
    }

    [Fact]
    public void Convert_DoesNotFoldSoundAboveEightKilohertzBackIntoSpeech()
    {
        // 12 kHz can't exist at 16 kHz; unfiltered it would come back as a 4 kHz tone.
        MeetingAudioConverter converter = new(WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        float[] output = ConvertTone(converter, 48000, channels: 1, 480, toneHertz: 12000, seconds: 1);
        Assert.True(RootMeanSquare(output[1600..]) < 0.5 * 0.7071 * 0.1, $"alias level {RootMeanSquare(output[1600..])}");
    }

    private static float[] ConvertTone(MeetingAudioConverter converter, int sampleRate, int channels, int framesPerBuffer, double toneHertz, double seconds)
    {
        List<float> output = [];
        int totalFrames = (int)(sampleRate * seconds);
        for (int start = 0; start < totalFrames; start += framesPerBuffer)
        {
            int frames = Math.Min(framesPerBuffer, totalFrames - start);
            float[] interleaved = new float[frames * channels];
            for (int frame = 0; frame < frames; frame++)
            {
                float sample = (float)(0.5 * Math.Sin(2 * Math.PI * toneHertz * (start + frame) / sampleRate));
                for (int channel = 0; channel < channels; channel++) interleaved[frame * channels + channel] = sample;
            }
            byte[] bytes = FloatBytes(interleaved);
            output.AddRange(converter.Convert(bytes, bytes.Length));
        }
        return [.. output];
    }

    internal static byte[] FloatBytes(params float[] samples) => MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();

    private static int ZeroCrossings(float[] samples)
    {
        int crossings = 0;
        for (int index = 1; index < samples.Length; index++) if (samples[index - 1] < 0 != samples[index] < 0) crossings++;
        return crossings;
    }

    private static double RootMeanSquare(float[] samples) => Math.Sqrt(samples.Average(sample => (double)sample * sample));

    /// <summary>A WAVE_FORMAT_EXTENSIBLE as WASAPI hands it over, with any sub-format.</summary>
    private static WaveFormat ExtensibleWithSubFormat(Guid subFormat)
    {
        byte[] structure = new byte[40];
        BinaryPrimitives.WriteUInt16LittleEndian(structure, (ushort)WaveFormatEncoding.Extensible);
        BinaryPrimitives.WriteUInt16LittleEndian(structure.AsSpan(2), 1); // Channels.
        BinaryPrimitives.WriteInt32LittleEndian(structure.AsSpan(4), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(structure.AsSpan(8), 32000);
        BinaryPrimitives.WriteUInt16LittleEndian(structure.AsSpan(12), 2); // Block align.
        BinaryPrimitives.WriteUInt16LittleEndian(structure.AsSpan(14), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(structure.AsSpan(16), 22); // Extra bytes.
        BinaryPrimitives.WriteUInt16LittleEndian(structure.AsSpan(18), 16); // Valid bits.
        BinaryPrimitives.WriteInt32LittleEndian(structure.AsSpan(20), 4); // Channel mask.
        subFormat.TryWriteBytes(structure.AsSpan(24));
        GCHandle pinned = GCHandle.Alloc(structure, GCHandleType.Pinned);
        try { return WaveFormat.MarshalFromPtr(pinned.AddrOfPinnedObject()); }
        finally { pinned.Free(); }
    }
}
