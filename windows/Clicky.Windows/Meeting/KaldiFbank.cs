namespace Clicky.Windows.Meeting;

/// <summary>
/// Kaldi's 80-bin log-mel filterbank at 16 kHz with the settings 3D-Speaker trained CAM++ on (torchaudio's
/// <c>compliance.kaldi.fbank</c> defaults, dither 0): 25 ms povey-windowed frames every 10 ms, edges snipped, DC removed,
/// pre-emphasis 0.97, a 512-point FFT, mel bins from 20 Hz to Nyquist, no energy, log floored at float epsilon.
/// Checked against kaldi-native-fbank 1.23.3 with those options: largest difference 3.8e-6 (MeetingSpeakerTests, 2 Dec 2026).
/// sherpa-onnx's own runtime keeps edges and stops at 7600 Hz for this model, which moves embeddings to cosine 0.95-0.97 of
/// these; the training front end is the one the model was fitted to.
/// </summary>
internal static class KaldiFbank
{
    public const int BinCount = 80;
    public const int FrameLength = 400; // 25 ms at 16 kHz.
    public const int FrameShift = 160; // 10 ms.
    private const int FftSize = 512;
    private const float PreEmphasis = 0.97f;
    private const float LowFrequency = 20;
    private const float SampleRate = 16000;

    private static readonly float[] PoveyWindow = BuildPoveyWindow();
    private static readonly (int FirstFftBin, float[] Weights)[] MelBanks = BuildMelBanks();
    private static readonly (double Cos, double Sin)[] Twiddles = Enumerable.Range(0, FftSize / 2)
        .Select(index => (Math.Cos(-2 * Math.PI * index / FftSize), Math.Sin(-2 * Math.PI * index / FftSize))).ToArray();

    public static int FrameCount(int sampleCount) => sampleCount < FrameLength ? 0 : 1 + (sampleCount - FrameLength) / FrameShift;

    /// <summary>The features of 16 kHz mono <paramref name="samples"/> times <paramref name="sampleScale"/>, frame by frame ([frames × 80]).</summary>
    public static float[] Compute(ReadOnlySpan<float> samples, float sampleScale)
    {
        int frameCount = FrameCount(samples.Length);
        float[] features = new float[frameCount * BinCount];
        float[] frame = new float[FrameLength];
        double[] real = new double[FftSize];
        double[] imaginary = new double[FftSize];
        double[] power = new double[FftSize / 2];
        for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            // float arithmetic, in Kaldi's order, so the features match it to float rounding.
            float mean = 0;
            for (int index = 0; index < FrameLength; index++)
            {
                frame[index] = samples[frameIndex * FrameShift + index] * sampleScale;
                mean += frame[index];
            }
            mean /= FrameLength;
            for (int index = 0; index < FrameLength; index++) frame[index] -= mean;
            for (int index = FrameLength - 1; index > 0; index--) frame[index] -= PreEmphasis * frame[index - 1];
            frame[0] -= PreEmphasis * frame[0];

            Array.Clear(imaginary);
            for (int index = 0; index < FftSize; index++) real[index] = index < FrameLength ? frame[index] * PoveyWindow[index] : 0;
            Fft(real, imaginary);
            for (int index = 0; index < power.Length; index++) power[index] = real[index] * real[index] + imaginary[index] * imaginary[index];

            for (int bin = 0; bin < BinCount; bin++)
            {
                (int firstFftBin, float[] weights) = MelBanks[bin];
                double energy = 0;
                for (int index = 0; index < weights.Length; index++) energy += weights[index] * power[firstFftBin + index];
                features[frameIndex * BinCount + bin] = MathF.Log(Math.Max((float)energy, FloatEpsilon));
            }
        }
        return features;
    }

    /// <summary>Kaldi's log floor: C's FLT_EPSILON (not .NET's <see cref="float.Epsilon"/>, the smallest subnormal).</summary>
    public const float FloatEpsilon = 1.1920929e-7f;

    /// <summary>Subtracts each bin's mean over all frames (CAM++'s "global-mean" normalisation, per utterance).</summary>
    public static void SubtractMean(float[] features)
    {
        int frameCount = features.Length / BinCount;
        for (int bin = 0; bin < BinCount; bin++)
        {
            double sum = 0;
            for (int frameIndex = 0; frameIndex < frameCount; frameIndex++) sum += features[frameIndex * BinCount + bin];
            float mean = (float)(sum / frameCount);
            for (int frameIndex = 0; frameIndex < frameCount; frameIndex++) features[frameIndex * BinCount + bin] -= mean;
        }
    }

    private static float[] BuildPoveyWindow() => Enumerable.Range(0, FrameLength)
        .Select(index => (float)Math.Pow(0.5 - 0.5 * Math.Cos(2 * Math.PI * index / (FrameLength - 1)), 0.85)).ToArray();

    private static float MelScale(float frequency) => 1127.0f * MathF.Log(1.0f + frequency / 700.0f);

    /// <summary>Kaldi's triangular mel filters over the FFT bins below Nyquist, kept as each filter's non-zero run.</summary>
    private static (int, float[])[] BuildMelBanks()
    {
        float fftBinWidth = SampleRate / FftSize;
        float lowMel = MelScale(LowFrequency);
        float highMel = MelScale(SampleRate / 2);
        float melDelta = (highMel - lowMel) / (BinCount + 1);
        var banks = new (int, float[])[BinCount];
        for (int bin = 0; bin < BinCount; bin++)
        {
            float leftMel = lowMel + bin * melDelta, centerMel = lowMel + (bin + 1) * melDelta, rightMel = lowMel + (bin + 2) * melDelta;
            List<(int FftBin, float Weight)> weights = [];
            for (int fftBin = 0; fftBin < FftSize / 2; fftBin++)
            {
                float mel = MelScale(fftBinWidth * fftBin);
                if (mel <= leftMel || mel >= rightMel) continue;
                weights.Add((fftBin, mel <= centerMel ? (mel - leftMel) / (centerMel - leftMel) : (rightMel - mel) / (rightMel - centerMel)));
            }
            banks[bin] = (weights[0].FftBin, weights.Select(weight => weight.Weight).ToArray());
        }
        return banks;
    }

    /// <summary>In-place radix-2 complex FFT of <see cref="FftSize"/> points.</summary>
    private static void Fft(double[] real, double[] imaginary)
    {
        for (int index = 1, reversed = 0; index < FftSize; index++)
        {
            int bit = FftSize >> 1;
            for (; (reversed & bit) != 0; bit >>= 1) reversed ^= bit;
            reversed ^= bit;
            if (index < reversed)
            {
                (real[index], real[reversed]) = (real[reversed], real[index]);
                (imaginary[index], imaginary[reversed]) = (imaginary[reversed], imaginary[index]);
            }
        }
        for (int length = 2; length <= FftSize; length <<= 1)
        {
            int twiddleStep = FftSize / length;
            for (int start = 0; start < FftSize; start += length)
            {
                for (int offset = 0; offset < length / 2; offset++)
                {
                    (double cos, double sin) = Twiddles[offset * twiddleStep];
                    int even = start + offset, odd = even + length / 2;
                    double oddReal = real[odd] * cos - imaginary[odd] * sin;
                    double oddImaginary = real[odd] * sin + imaginary[odd] * cos;
                    real[odd] = real[even] - oddReal;
                    imaginary[odd] = imaginary[even] - oddImaginary;
                    real[even] += oddReal;
                    imaginary[even] += oddImaginary;
                }
            }
        }
    }
}
