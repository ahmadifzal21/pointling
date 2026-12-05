namespace Clicky.Windows.Meeting;

/// <summary>Who a meeting channel hears: "Me" is the default microphone, "Them" is everything the PC plays (loopback).</summary>
internal enum MeetingChannel
{
    Me,
    Them
}

/// <summary>
/// Where meeting audio is captured. "Them" can come from two devices: Teams (and other call apps) play the call on the
/// default communications device, which may not be the default output that everything else plays on.
/// </summary>
internal enum MeetingAudioSource
{
    Microphone,
    Output,
    CallOutput
}

internal static class MeetingAudioSources
{
    public static readonly MeetingAudioSource[] All = Enum.GetValues<MeetingAudioSource>();

    public static MeetingChannel Channel(this MeetingAudioSource source) => source == MeetingAudioSource.Microphone ? MeetingChannel.Me : MeetingChannel.Them;

    /// <summary>The source's name in the log.</summary>
    public static string Describe(this MeetingAudioSource source) => source switch
    {
        MeetingAudioSource.Microphone => "Me",
        MeetingAudioSource.Output => "Them",
        _ => "Them (call device)"
    };
}

/// <summary>
/// One utterance cut from a channel at a pause: 16 kHz mono samples, with its start and end measured from the meeting start.
/// Only ever held in memory; meeting audio is never written to disk.
/// <para>
/// Decoding pieces with Parakeet TDT 0.6B v3 (the local meeting model then, since removed; int8, CPU, 4 threads), Core Ultra 5 125H, 2 Dec 2026, warm medians of 5
/// (MeetingAudioBench, other apps running): 2 s piece 355-416 ms, 5 s 621-731 ms, 15 s 1.8-2.0 s, so about 0.13 s per second
/// of speech. Two pieces at once, serial on one model vs in parallel on two: 2 s 1266 vs 1031 ms, 5 s 1835 vs 1270 ms, 15 s
/// 3231 vs 2432 ms. Parallel saves about a quarter of the wait but the second model costs about 900 MB more memory, and both
/// channels talking over each other is the rare case; serial keeps up with two live channels with room to spare (about 0.25 s
/// of decoding per second of meeting at worst). So the meeting pipeline decodes both channels through one model, one lock,
/// in arrival order.
/// </para>
/// </summary>
internal sealed record MeetingAudioPiece(MeetingChannel Channel, TimeSpan Start, TimeSpan End, float[] Samples);
