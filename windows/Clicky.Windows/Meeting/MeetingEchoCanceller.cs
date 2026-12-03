using System.Globalization;
using System.Numerics;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Meeting;

/// <summary>
/// Takes the PC's own sound out of the microphone before the "Me" channel is cut, decoded or streamed: without headphones the
/// mic hears the call (and Clicky's voice) from the speakers. Three stages, on 16 ms blocks of 16 kHz audio:
/// <list type="number">
/// <item>Alignment: the sound output's buffers (every loopback source, added up) are kept for 4 s on the meeting clock. How
/// far behind the mic hears them (device buffering plus the room: 165-215 ms on a Core Ultra laptop's built-in speakers and
/// mic, once past 600 ms) is found by cross-correlating the two (GCC-PHAT at 4 kHz, up to 1 s), and followed as the two
/// device clocks drift apart.</item>
/// <item>A linear echo canceller: a 256 ms partitioned-block frequency-domain adaptive filter (NLMS normalised per frequency)
/// in two copies. The background one always adapts; the foreground one, whose output is used, takes the background's
/// coefficients only while they cancel better, so the user talking over the call (which throws an adapting filter off) never
/// reaches the output, and a changed echo path (volume, device) is relearnt within a second or two.</item>
/// <item>Residual suppression: while the output plays, each frequency of what is left is turned down by how much it still
/// moves with the output (its coherence with the filter's echo estimate or with the aligned output), so echo the filter
/// couldn't model (a laptop's own echo canceller part way through adapting, loudspeaker distortion) goes too, while the
/// user's voice, which doesn't move with the output, stays. When nothing plays the mic passes unchanged.</item>
/// </list>
/// The output lags the input by <see cref="Latency"/>. <see cref="Enabled"/> can be switched off (with headphones nothing comes
/// back): the mic then passes through with the same lag. Only the last seconds of audio are held, in memory.
/// <see cref="Process"/> and <see cref="AddReference"/> may be called from different capture threads.
/// </summary>
internal sealed class MeetingEchoCanceller
{
    internal const int BlockSamples = 256; // 16 ms.
    internal const int Partitions = 16; // 256 ms of echo tail.
    internal const int MarginSamples = BlockSamples; // The loudest echo path is kept 16 ms into the filter: earlier reflections fit before it.
    internal const int MaxLagSamples = 16000; // 1 s: the mic can hear the output this far behind.
    private const int FftSize = 2 * BlockSamples;
    private const int Bins = BlockSamples + 1;
    private const long TicksPerSample = TimeSpan.TicksPerSecond / SpeechClip.SampleRateHertz;
    private const long ReanchorSamples = SpeechClip.SampleRateHertz / 5; // 200 ms: a smaller gap is capture jitter.
    private const int RingSamples = 1 << 16; // 4 s of output.
    private const int RingBlocks = RingSamples / BlockSamples;
    private const int MicHistorySamples = 1 << 15;
    private const int Decimation = 4; // The delay is searched at 4 kHz: plenty for speech, a sixteenth of the work.
    private const int DelayWindowSamples = SpeechClip.SampleRateHertz; // 1 s of mic per estimate.
    private const int DelayFftSize = 8192; // Holds the decimated window plus the lag range, so the correlation doesn't wrap.
    private const int SearchingIntervalSamples = SpeechClip.SampleRateHertz / 2;
    private const int TrackingIntervalSamples = 2 * SpeechClip.SampleRateHertz;
    private const int DelayAgreementSamples = 32; // Two estimates in a row within 2 ms of each other move the filter.
    private const int DelayToleranceSamples = 16;
    private const double DelayPeakRatio = 12; // The correlation peak against its mean: unrelated sound reaches about 11.
    private const double CertainPeakRatio = 20; // So clear that one estimate is enough (a call starting: 25-30).
    private const double ActiveMeanSquare = 1e-7; // About -70 dBFS: the output has something in it.
    private const double StepSize = 0.4;
    private const double Regularisation = FftSize * Partitions * 1e-8;
    private const double EnergySmoothing = 0.6;
    private const double CoherenceSmoothing = 0.8;
    private const double ChanceCoherence = 0.25; // Two unrelated sounds score up to about this over so few frames: not echo.
    private const int BandBins = 2; // Coherence is averaged over 5 bins (156 Hz).
    private const double GainFloor = 0.01; // -40 dB.
    private const int SearchingMuteSamples = 2 * SpeechClip.SampleRateHertz;
    private const int FarEndHoldSamples = SpeechClip.SampleRateHertz * 3 / 10; // The room's echo outlasts the output by up to 300 ms.

    /// <summary>How far behind its input the output is: the controller dates the processed mic audio this much earlier.</summary>
    public static readonly TimeSpan Latency = TimeSpan.FromTicks(2 * BlockSamples * TicksPerSample);

    private static readonly double[] SqrtHann = [.. Enumerable.Range(0, FftSize).Select(index => Math.Sin(Math.PI * index / FftSize))];

    private readonly Lock gate = new();
    private readonly Fft blockFft = new(FftSize), delayFft = new(DelayFftSize);
    private readonly float[] reference = new float[RingSamples];
    private readonly long[] referenceBlockInSlot = [.. Enumerable.Repeat(-1L, RingBlocks)];
    private readonly long[] nextReferenceSample = [-1, -1, -1]; // Per source.
    private readonly float[] micHistory = new float[MicHistorySamples];
    private readonly List<float> input = [];
    private readonly Queue<float> output = new(new float[BlockSamples]);
    private readonly float[] mic = new float[BlockSamples];
    private readonly double[] error = new double[BlockSamples], previousError = new double[BlockSamples];
    private readonly double[] echo = new double[BlockSamples], previousEcho = new double[BlockSamples];
    private readonly double[] backgroundEcho = new double[BlockSamples], overlap = new double[BlockSamples];
    private readonly double[] frame = new double[FftSize];
    private readonly Complex[] errorSpectrum = new Complex[Bins], echoSpectrum = new Complex[Bins], alignedSpectrum = new Complex[Bins];
    private readonly Complex[] gradientSpectrum = new Complex[Bins], sum = new Complex[Bins];
    private readonly double[] referencePower = new double[Bins];
    private readonly Complex[][] referenceSpectra = NewSpectra();
    private Complex[][] foreground = NewSpectra();
    private Complex[][] background = NewSpectra();
    private readonly double[] coherence = new double[Bins];
    private readonly double[] smoothError = new double[Bins], smoothEcho = new double[Bins], smoothAligned = new double[Bins];
    private readonly Complex[] echoCross = new Complex[Bins], alignedCross = new Complex[Bins];
    private volatile bool enabled = true;
    private bool wasEnabled = true;
    private long micPosition = -1; // Meeting-clock sample of input[0].
    private long micSamplesSeen;
    private long blockCount;
    private int newestSpectrum;
    private double micEnergy, foregroundEnergy, backgroundEnergy;
    private int farEndHold;
    private int searchingMuteSamples = SearchingMuteSamples;
    private int quietBlocks = Partitions + 1; // Blocks in a row the output was silent under the filter's newest partition.
    private int samplesToDelayEstimate = SearchingIntervalSamples;
    private long? lastDelayEstimate;
    private bool isDelayFound; // An estimate was clear enough to act on.
    private bool isDelayConfirmed; // Two estimates in a row agreed.

    /// <summary>Whether the echo is taken out; off passes the mic through (still <see cref="Latency"/> late). Any thread.</summary>
    public bool Enabled
    {
        get => enabled;
        set => enabled = value;
    }

    /// <summary>Samples the bulk delay skips: the output this long ago lines up with the start of the filter.</summary>
    internal int DelaySamples { get; private set; }

    /// <summary>A buffer the PC played on <paramref name="source"/>, starting at <paramref name="start"/> on the meeting clock.</summary>
    public void AddReference(MeetingAudioSource source, TimeSpan start, float[] samples)
    {
        if (!enabled) return;
        lock (gate)
        {
            long counted = nextReferenceSample[(int)source];
            long first = Anchor(ref nextReferenceSample[(int)source], start.Ticks / TicksPerSample);
            if (counted >= 0 && first != counted)
            {
                // After a pause the output is placed by its time stamp, a few ms out: the delay is looked for again.
                isDelayConfirmed = false;
                samplesToDelayEstimate = Math.Min(samplesToDelayEstimate, SearchingIntervalSamples);
            }
            for (int index = 0; index < samples.Length; index++)
            {
                long sample = first + index;
                if (sample < 0) continue; // Before the meeting clock started.
                long block = sample / BlockSamples;
                int slot = (int)(block % RingBlocks);
                if (referenceBlockInSlot[slot] != block)
                {
                    referenceBlockInSlot[slot] = block;
                    Array.Clear(reference, slot * BlockSamples, BlockSamples);
                }
                reference[sample % RingSamples] += samples[index];
            }
            nextReferenceSample[(int)source] = first + samples.Length;
        }
    }

    /// <summary>
    /// The mic buffer that started at <paramref name="start"/> with the PC's sound taken out: as many samples as came in,
    /// <see cref="Latency"/> later.
    /// </summary>
    public float[] Process(TimeSpan start, float[] samples)
    {
        lock (gate)
        {
            bool isOn = enabled;
            if (isOn && !wasEnabled) Reset(); // The room may have changed while it was off (headphones came off).
            wasEnabled = isOn;
            Anchor(ref micPosition, start.Ticks / TicksPerSample - input.Count);
            input.AddRange(samples);
            int used = 0;
            for (; input.Count - used >= BlockSamples; used += BlockSamples)
            {
                input.CopyTo(used, mic, 0, BlockSamples);
                if (isOn) CancelEcho(micPosition + used);
                else PassThrough();
            }
            input.RemoveRange(0, used);
            micPosition += used;
            float[] processed = new float[samples.Length];
            for (int index = 0; index < processed.Length; index++) processed[index] = output.Dequeue();
            return processed;
        }
    }

    /// <summary>A stream's next sample: counted on, unless its time stamp is 200 ms or more away (a gap, a restart, drift).</summary>
    private static long Anchor(ref long counted, long stamped) =>
        counted < 0 || Math.Abs(stamped - counted) >= ReanchorSamples ? counted = stamped : counted;

    private void CancelEcho(long blockStart)
    {
        for (int index = 0; index < BlockSamples; index++) micHistory[(blockStart + index) & (MicHistorySamples - 1)] = mic[index];
        micSamplesSeen += BlockSamples;
        blockCount++;
        newestSpectrum = (newestSpectrum + 1) % Partitions;
        quietBlocks = ReferenceSpectrum(blockStart, referenceSpectra[newestSpectrum]) ? 0 : quietBlocks + 1;
        double blockMicEnergy = 0;
        foreach (float sample in mic) blockMicEnergy += sample * (double)sample;
        // Nothing played for the filter's whole length (no echo to predict or learn from), or a muted mic (all zeros, which
        // would teach the filter to cancel the output into silence): the mic passes as it is.
        if (quietBlocks > Partitions || blockMicEnergy <= 1e-12)
        {
            for (int index = 0; index < BlockSamples; index++) error[index] = mic[index];
            Array.Clear(echo);
            Suppress(blockStart);
            return;
        }
        Filter(foreground, echo);
        Filter(background, backgroundEcho);
        double blockForegroundEnergy = 0, blockBackgroundEnergy = 0;
        for (int index = 0; index < BlockSamples; index++)
        {
            error[index] = mic[index] - echo[index];
            backgroundEcho[index] = mic[index] - backgroundEcho[index]; // Now the background filter's error.
            blockForegroundEnergy += error[index] * error[index];
            blockBackgroundEnergy += backgroundEcho[index] * backgroundEcho[index];
        }
        Adapt(backgroundEcho);
        micEnergy = EnergySmoothing * micEnergy + (1 - EnergySmoothing) * blockMicEnergy;
        foregroundEnergy = EnergySmoothing * foregroundEnergy + (1 - EnergySmoothing) * blockForegroundEnergy;
        backgroundEnergy = EnergySmoothing * backgroundEnergy + (1 - EnergySmoothing) * blockBackgroundEnergy;
        // The background filter is taken only when it cancels better than the foreground one and takes something out of the
        // mic: one that has wandered while the mic heard only the user adds its own noise.
        if (backgroundEnergy < 0.8 * foregroundEnergy && backgroundEnergy < micEnergy) CopyFilter(background, foreground);
        else if (backgroundEnergy > 2 * foregroundEnergy) CopyFilter(foreground, background); // Thrown off by the user talking: start again from the good one.
        if (foregroundEnergy > 1.25 * micEnergy) ClearFilter(foreground); // Adding more than it takes away: the echo path has changed.
        FollowDelay(blockStart + BlockSamples);
        Suppress(blockStart);
    }

    /// <summary>Switched off: the mic block passes as it is, through the same overlapping frames, so switching makes no seam.</summary>
    private void PassThrough()
    {
        for (int index = 0; index < BlockSamples; index++) error[index] = mic[index];
        Array.Clear(echo);
        PassFrame();
    }

    /// <summary>
    /// The spectrum of the output under the filter's newest partition: the previous and this block, delayed. False when the
    /// output was silent then (the spectrum is zero).
    /// </summary>
    private bool ReferenceSpectrum(long blockStart, Complex[] spectrum)
    {
        double energy = 0;
        for (int index = 0; index < FftSize; index++)
        {
            frame[index] = ReadReference(blockStart - DelaySamples - BlockSamples + index);
            energy += frame[index] * frame[index];
        }
        if (energy == 0)
        {
            Array.Clear(spectrum);
            return false;
        }
        blockFft.Forward(frame, spectrum);
        return true;
    }

    private float ReadReference(long sample) =>
        sample >= 0 && referenceBlockInSlot[sample / BlockSamples % RingBlocks] == sample / BlockSamples ? reference[sample % RingSamples] : 0;

    private Complex[] Spectrum(int partitionsAgo) => referenceSpectra[(newestSpectrum - partitionsAgo + Partitions) % Partitions];

    /// <summary>The echo the filter predicts for this block (overlap-save: the second half of the circular convolution).</summary>
    private void Filter(Complex[][] coefficients, double[] predicted)
    {
        Array.Clear(sum);
        for (int partition = 0; partition < Partitions; partition++)
        {
            Complex[] spectrum = Spectrum(partition), weights = coefficients[partition];
            for (int bin = 0; bin < Bins; bin++) sum[bin] += weights[bin] * spectrum[bin];
        }
        blockFft.Inverse(sum, frame);
        Array.Copy(frame, BlockSamples, predicted, 0, BlockSamples);
    }

    private void Adapt(double[] backgroundError)
    {
        Array.Clear(frame, 0, BlockSamples);
        Array.Copy(backgroundError, 0, frame, BlockSamples, BlockSamples);
        blockFft.Forward(frame, gradientSpectrum);
        Array.Clear(referencePower);
        for (int partition = 0; partition < Partitions; partition++)
        {
            Complex[] spectrum = Spectrum(partition);
            for (int bin = 0; bin < Bins; bin++) referencePower[bin] += spectrum[bin].Real * spectrum[bin].Real + spectrum[bin].Imaginary * spectrum[bin].Imaginary;
        }
        for (int bin = 0; bin < Bins; bin++) gradientSpectrum[bin] *= StepSize / (referencePower[bin] + Regularisation);
        for (int partition = 0; partition < Partitions; partition++)
        {
            Complex[] spectrum = Spectrum(partition), weights = background[partition];
            for (int bin = 0; bin < Bins; bin++) weights[bin] += Complex.Conjugate(spectrum[bin]) * gradientSpectrum[bin];
        }
        // One partition per block is cut back to its own taps (the gradient constraint, taken in turns to save time).
        Complex[] constrained = background[(int)(blockCount % Partitions)];
        blockFft.Inverse(constrained, frame);
        Array.Clear(frame, BlockSamples, BlockSamples);
        blockFft.Forward(frame, constrained);
    }

    private static void ClearFilter(Complex[][] coefficients)
    {
        foreach (Complex[] partition in coefficients) Array.Clear(partition);
    }

    private static void CopyFilter(Complex[][] from, Complex[][] to)
    {
        for (int partition = 0; partition < Partitions; partition++) from[partition].CopyTo(to[partition], 0);
    }

    /// <summary>
    /// Suppresses what is left of the echo while the output plays, frequency by frequency, on half-overlapping 32 ms frames,
    /// and queues the finished first half of the frame.
    /// </summary>
    private void Suppress(long blockStart)
    {
        long echoLag = DelaySamples + MarginSamples;
        double alignedEnergy = 0;
        for (int index = 0; index < FftSize; index++)
        {
            double sample = ReadReference(blockStart - echoLag - BlockSamples + index);
            alignedEnergy += sample * sample;
            frame[index] = sample * SqrtHann[index];
        }
        bool wasPlaying = farEndHold > 0;
        farEndHold = alignedEnergy / FftSize > ActiveMeanSquare ? FarEndHoldSamples : Math.Max(0, farEndHold - BlockSamples);
        if (farEndHold == 0)
        {
            PassFrame();
            return;
        }
        if (!wasPlaying)
        {
            // Statistics from the last time the output played say nothing about now.
            Array.Clear(smoothError);
            Array.Clear(smoothEcho);
            Array.Clear(smoothAligned);
            Array.Clear(echoCross);
            Array.Clear(alignedCross);
        }
        blockFft.Forward(frame, alignedSpectrum);
        Windowed(previousError, error, errorSpectrum);
        Windowed(previousEcho, echo, echoSpectrum);
        // Until the echo's delay is found (about a second of the output playing), nothing can tell it from the user: the mic
        // is turned down while the output plays, for at most 2 s of it, so a meeting's first words from the speakers don't
        // come back as "Me". With no echo at all (headphones) the delay is never found and the 2 s run out.
        bool isMuted = !isDelayFound && searchingMuteSamples > 0;
        // The filter's echo estimate only tells echo apart while the filter takes some out (any estimate moves with what it
        // takes away from the mic, even a wrong one).
        bool isModellingEcho = foregroundEnergy < 0.8 * micEnergy;
        if (isMuted) searchingMuteSamples -= BlockSamples;
        for (int bin = 0; bin < Bins; bin++)
        {
            Complex errorValue = errorSpectrum[bin], echoValue = echoSpectrum[bin], alignedValue = alignedSpectrum[bin];
            smoothError[bin] = Smooth(smoothError[bin], Power(errorValue));
            smoothEcho[bin] = Smooth(smoothEcho[bin], Power(echoValue));
            smoothAligned[bin] = Smooth(smoothAligned[bin], Power(alignedValue));
            echoCross[bin] = CoherenceSmoothing * echoCross[bin] + (1 - CoherenceSmoothing) * echoValue * Complex.Conjugate(errorValue);
            alignedCross[bin] = CoherenceSmoothing * alignedCross[bin] + (1 - CoherenceSmoothing) * alignedValue * Complex.Conjugate(errorValue);
            coherence[bin] = Math.Max(isModellingEcho ? Coherence(echoCross[bin], smoothEcho[bin], smoothError[bin]) : 0,
                Coherence(alignedCross[bin], smoothAligned[bin], smoothError[bin]));
        }
        for (int bin = 0; bin < Bins; bin++)
        {
            // Averaged with the neighbouring frequencies: echo moves with the output across a band, chance only here and there.
            int first = Math.Max(0, bin - BandBins), last = Math.Min(Bins - 1, bin + BandBins);
            double banded = 0;
            for (int near = first; near <= last; near++) banded += coherence[near];
            banded /= last - first + 1;
            double gain = 1 - Math.Max(0, banded - ChanceCoherence) / (1 - ChanceCoherence);
            errorSpectrum[bin] *= isMuted ? GainFloor : Math.Max(GainFloor, gain * gain); // Squared: the overdrive.
        }
        blockFft.Inverse(errorSpectrum, frame);
        for (int index = 0; index < BlockSamples; index++)
        {
            output.Enqueue((float)(overlap[index] + frame[index] * SqrtHann[index]));
            overlap[index] = frame[BlockSamples + index] * SqrtHann[BlockSamples + index];
        }
        KeepForNextFrame();
    }

    /// <summary>Nothing to suppress: the frame passes whole (the two windows' squares add up to one across the overlap).</summary>
    private void PassFrame()
    {
        for (int index = 0; index < BlockSamples; index++)
        {
            output.Enqueue((float)(overlap[index] + previousError[index] * SqrtHann[index] * SqrtHann[index]));
            overlap[index] = error[index] * SqrtHann[BlockSamples + index] * SqrtHann[BlockSamples + index];
        }
        KeepForNextFrame();
    }

    private void KeepForNextFrame()
    {
        error.CopyTo(previousError, 0);
        echo.CopyTo(previousEcho, 0);
    }

    private static double Power(Complex value) => value.Real * value.Real + value.Imaginary * value.Imaginary;

    private static double Smooth(double smoothed, double value) => CoherenceSmoothing * smoothed + (1 - CoherenceSmoothing) * value;

    private static double Coherence(Complex cross, double firstPower, double secondPower) =>
        Math.Min(1, Power(cross) / (firstPower * secondPower + 1e-30)); // Floored: a muted mic as the output starts has no power at all.

    /// <summary>The spectrum of a 32 ms frame (the previous block, then this one) under the square-root Hann window.</summary>
    private void Windowed(double[] previous, double[] current, Complex[] spectrum)
    {
        for (int index = 0; index < BlockSamples; index++)
        {
            frame[index] = previous[index] * SqrtHann[index];
            frame[BlockSamples + index] = current[index] * SqrtHann[BlockSamples + index];
        }
        blockFft.Forward(frame, spectrum);
    }

    /// <summary>
    /// How far behind the output the mic hears it: searched every half second until two estimates in a row agree, then checked
    /// every 2 s. One very clear estimate is acted on at once (a call's first words), then confirmed. A new delay moves the
    /// filter there, coefficients and all, so drift and a restarted device cost no relearning.
    /// </summary>
    private void FollowDelay(long micEnd)
    {
        samplesToDelayEstimate -= BlockSamples;
        if (samplesToDelayEstimate > 0 || micSamplesSeen < DelayWindowSamples) return;
        samplesToDelayEstimate = isDelayConfirmed ? TrackingIntervalSamples : SearchingIntervalSamples;
        if (EstimateLag(micEnd) is not { } estimate) return;
        bool agrees = lastDelayEstimate is { } last && Math.Abs(last - estimate.Lag) <= DelayAgreementSamples;
        lastDelayEstimate = estimate.Lag;
        if (!agrees && (isDelayConfirmed || !estimate.IsCertain)) return; // Once confirmed, a move needs two estimates.
        isDelayFound = true;
        isDelayConfirmed |= agrees;
        int target = (int)Math.Max(0, estimate.Lag - MarginSamples);
        if (Math.Abs(target - DelaySamples) <= DelayToleranceSamples) return;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Meeting echo canceller: the mic hears the sound output {estimate.Lag / 16.0:F0} ms behind."));
        MoveDelay(target, micEnd - BlockSamples);
    }

    /// <summary>The mic's lag behind the output over the second before <paramref name="micEnd"/>, in samples; null without a clear echo.</summary>
    internal (long Lag, bool IsCertain)? EstimateLag(long micEnd)
    {
        const int window = DelayWindowSamples / Decimation, maxLag = MaxLagSamples / Decimation;
        double[] micSignal = new double[DelayFftSize], outputSignal = new double[DelayFftSize];
        double outputEnergy = 0;
        for (int index = 0; index < window + maxLag; index++)
        {
            long sample = micEnd - (window + maxLag - index) * Decimation;
            for (int part = 0; part < Decimation; part++)
            {
                outputSignal[index] += ReadReference(sample + part);
                if (index >= maxLag) micSignal[index - maxLag] += micHistory[(sample + part) & (MicHistorySamples - 1)];
            }
            outputEnergy += outputSignal[index] * outputSignal[index];
        }
        if (outputEnergy / ((window + maxLag) * Decimation * Decimation) < ActiveMeanSquare) return null;
        Complex[] micSpectrum = new Complex[DelayFftSize / 2 + 1], outputSpectrum = new Complex[DelayFftSize / 2 + 1];
        delayFft.Forward(micSignal, micSpectrum);
        delayFft.Forward(outputSignal, outputSpectrum);
        for (int bin = 0; bin < micSpectrum.Length; bin++)
        {
            Complex cross = Complex.Conjugate(micSpectrum[bin]) * outputSpectrum[bin];
            micSpectrum[bin] = cross / (cross.Magnitude + 1e-20);
        }
        delayFft.Inverse(micSpectrum, micSignal);
        // The mic at n matches the output at n + maxLag - lag of the output window.
        int peakShift = 0;
        double peak = 0, total = 0;
        for (int shift = 0; shift <= maxLag; shift++)
        {
            double value = Math.Abs(micSignal[shift]);
            total += value;
            if (value > peak) (peak, peakShift) = (value, shift);
        }
        double ratio = peak / (total / (maxLag + 1));
        // A peak at the end of the range is an echo from further back, or none.
        return ratio < DelayPeakRatio || peakShift == 0 ? null : ((maxLag - peakShift) * (long)Decimation, ratio >= CertainPeakRatio);
    }

    /// <summary>Moves the bulk delay, shifting both filters' taps the other way so they still describe the same room.</summary>
    internal void MoveDelay(int newDelay, long newestBlockStart)
    {
        int shift = newDelay - DelaySamples;
        Shift(foreground, shift);
        Shift(background, shift);
        DelaySamples = newDelay;
        for (int partition = 0; partition < Partitions; partition++) ReferenceSpectrum(newestBlockStart - partition * BlockSamples, Spectrum(partition));
    }

    private void Shift(Complex[][] coefficients, int shift)
    {
        double[] taps = new double[Partitions * BlockSamples];
        for (int partition = 0; partition < Partitions; partition++)
        {
            blockFft.Inverse(coefficients[partition], frame);
            Array.Copy(frame, 0, taps, partition * BlockSamples, BlockSamples);
        }
        for (int partition = 0; partition < Partitions; partition++)
        {
            Array.Clear(frame);
            for (int index = 0; index < BlockSamples; index++)
            {
                int tap = partition * BlockSamples + index + shift;
                if (tap >= 0 && tap < taps.Length) frame[index] = taps[tap];
            }
            blockFft.Forward(frame, coefficients[partition]);
        }
    }

    private void Reset()
    {
        foreground = NewSpectra();
        background = NewSpectra();
        foreach (Complex[] spectrum in referenceSpectra) Array.Clear(spectrum); // The output wasn't kept while off.
        quietBlocks = Partitions + 1;
        farEndHold = 0;
        micEnergy = foregroundEnergy = backgroundEnergy = 0;
        lastDelayEstimate = null;
        isDelayFound = isDelayConfirmed = false;
        searchingMuteSamples = SearchingMuteSamples;
    }

    private static Complex[][] NewSpectra() => [.. Enumerable.Range(0, Partitions).Select(_ => new Complex[Bins])];

    /// <summary>
    /// The FFT of real frames of one size, as bins 0 to size/2, through a complex FFT of half the size (the even samples as the
    /// real part, the odd ones as the imaginary part). The inverse is scaled by 1/size. Not thread-safe: one scratch buffer.
    /// </summary>
    internal sealed class Fft
    {
        private readonly int size;
        private readonly int[] reversed;
        private readonly Complex[] forwardTwiddles, inverseTwiddles, splitTwiddles;
        private readonly Complex[] scratch;

        public Fft(int realSize)
        {
            int size = realSize / 2;
            this.size = size;
            scratch = new Complex[size];
            splitTwiddles = [.. Enumerable.Range(0, size + 1).Select(index => Complex.FromPolarCoordinates(1, -2 * Math.PI * index / realSize))];
            int bits = BitOperations.Log2((uint)size);
            reversed = [.. Enumerable.Range(0, size).Select(index => (int)(ReverseBits((uint)index) >> (32 - bits)))];
            forwardTwiddles = [.. Enumerable.Range(0, size / 2).Select(index => Complex.FromPolarCoordinates(1, -2 * Math.PI * index / size))];
            inverseTwiddles = [.. forwardTwiddles.Select(Complex.Conjugate)];
        }

        private static uint ReverseBits(uint value)
        {
            uint result = 0;
            for (int bit = 0; bit < 32; bit++, value >>= 1) result = (result << 1) | (value & 1);
            return result;
        }

        public void Forward(double[] samples, Complex[] halfSpectrum)
        {
            for (int index = 0; index < size; index++) scratch[index] = new Complex(samples[2 * index], samples[2 * index + 1]);
            Transform(scratch, inverse: false);
            for (int bin = 0; bin <= size; bin++)
            {
                Complex value = scratch[bin % size], mirror = Complex.Conjugate(scratch[(size - bin) % size]);
                Complex even = (value + mirror) / 2, odd = (value - mirror) / new Complex(0, 2);
                halfSpectrum[bin] = even + splitTwiddles[bin] * odd;
            }
        }

        public void Inverse(Complex[] halfSpectrum, double[] samples)
        {
            for (int bin = 0; bin < size; bin++)
            {
                Complex value = halfSpectrum[bin], mirror = Complex.Conjugate(halfSpectrum[size - bin]);
                Complex even = (value + mirror) / 2, odd = (value - mirror) / 2 * Complex.Conjugate(splitTwiddles[bin]);
                scratch[bin] = even + Complex.ImaginaryOne * odd;
            }
            Transform(scratch, inverse: true);
            for (int index = 0; index < size; index++) (samples[2 * index], samples[2 * index + 1]) = (scratch[index].Real, scratch[index].Imaginary);
        }

        private void Transform(Complex[] data, bool inverse)
        {
            for (int index = 0; index < size; index++)
                if (index < reversed[index]) (data[index], data[reversed[index]]) = (data[reversed[index]], data[index]);
            Complex[] twiddles = inverse ? inverseTwiddles : forwardTwiddles;
            for (int half = 1; half < size; half <<= 1)
            {
                int step = size / (2 * half);
                for (int start = 0; start < size; start += 2 * half)
                    for (int offset = 0; offset < half; offset++)
                    {
                        Complex odd = data[start + offset + half] * twiddles[offset * step];
                        data[start + offset + half] = data[start + offset] - odd;
                        data[start + offset] += odd;
                    }
            }
            if (!inverse) return;
            for (int index = 0; index < size; index++) data[index] /= size;
        }
    }
}
