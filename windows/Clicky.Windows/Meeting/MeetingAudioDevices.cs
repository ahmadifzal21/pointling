using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Clicky.Windows.Configuration;
using NAudio.CoreAudioApi;

namespace Clicky.Windows.Meeting;

/// <summary>Whether the call's sound reaches the user through something worn (the mic can't hear it) or into the room.</summary>
internal enum MeetingOutputKind
{
    Unknown,
    Headphones,
    Speakers
}

/// <summary>
/// A sound device as Windows lists it: its endpoint id, its name ("Headphones (Buds Pro)"), and what tells headphones from
/// speakers.
/// </summary>
/// <param name="FormFactor">PKEY_AudioEndpoint_FormFactor: 1 speakers, 2 line out, 3 headphones, 5 headset, 6 handset,
/// 8 S/PDIF, 9 a monitor or TV; null when the driver gives none.</param>
/// <param name="Enumerator">The bus that found it (PKEY_Device_EnumeratorName): BTHENUM (Bluetooth), BTHHFENUM (Bluetooth
/// hands-free), USB, HDAUDIO, INTELAUDIO…</param>
/// <param name="IsActive">Connected and enabled; a chosen device that isn't is replaced by the Windows default.</param>
internal sealed record MeetingAudioEndpoint(string Id, string Name, int? FormFactor = null, string? Enumerator = null, bool IsActive = true);

/// <summary>Where the call is heard: the kind of output it plays on and that device's name (null: no output is open).</summary>
internal sealed record MeetingCallHeardOn(MeetingOutputKind Kind, string? DeviceName)
{
    /// <summary>True on headphones, false on speakers, null when it can't be told. The echo canceller's switch.</summary>
    public bool? OnHeadphones => Kind switch
    {
        MeetingOutputKind.Headphones => true,
        MeetingOutputKind.Speakers => false,
        _ => null
    };
}

/// <summary>One line of the device picker: a channel's device (null id: the Windows default) and whether it is the chosen one.</summary>
internal sealed record MeetingDeviceOption(MeetingChannel Channel, string? DeviceId, string Label, bool IsChosen);

/// <summary>
/// The microphone and output meeting mode listens to, as chosen in the panel or Settings, and whether the call is heard on
/// headphones. Only the members that read Windows' device list are untested; the choices are made here.
/// </summary>
internal static class MeetingAudioDevices
{
    public const string DefaultLabel = "Windows default (follows changes)";

    /// <summary>PKEY_Device_EnumeratorName, which NAudio doesn't name.</summary>
    private static readonly PropertyKey EnumeratorNameKey = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 24);

    /// <summary>Words in a device's name that mean it is worn. Last resort: some drivers call earbuds "Speakers".</summary>
    private static readonly string[] WornNameParts =
        ["headphone", "headset", "earphone", "earbud", "buds", "airpods", "earpods", "hands-free", "handsfree", "neckband", "in-ear"];

    /// <summary>
    /// Headphones, speakers, or can't tell. On this laptop (3 Dec 2026) the Realtek jack and Bluetooth earbuds say Headphones
    /// (on BTHENUM, or INTELAUDIO when Intel offloads the Bluetooth) and their hands-free side says Headset, but USB EarPods
    /// say Speakers, so a worn-sounding name beats the speaker form factor. A Bluetooth device that says Speakers can be
    /// earbuds or a speaker, so it stays unknown; jack details aren't read.
    /// </summary>
    public static MeetingOutputKind Classify(MeetingAudioEndpoint endpoint)
    {
        if (endpoint.FormFactor is 3 or 5 or 6) return MeetingOutputKind.Headphones;
        // The Bluetooth hands-free profile is a headset's.
        if (string.Equals(endpoint.Enumerator, "BTHHFENUM", StringComparison.OrdinalIgnoreCase)) return MeetingOutputKind.Headphones;
        if (WornNameParts.Any(part => endpoint.Name.Contains(part, StringComparison.OrdinalIgnoreCase))) return MeetingOutputKind.Headphones;
        bool isBluetooth = string.Equals(endpoint.Enumerator, "BTHENUM", StringComparison.OrdinalIgnoreCase)
            || endpoint.Name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase);
        if (endpoint.FormFactor == 1 && isBluetooth) return MeetingOutputKind.Unknown;
        // Speakers, line out, S/PDIF, a monitor or TV: sound in the room.
        return endpoint.FormFactor is 1 or 2 or 8 or 9 ? MeetingOutputKind.Speakers : MeetingOutputKind.Unknown;
    }

    /// <summary>The device chosen for <paramref name="channel"/> in the settings, or null for the Windows default.</summary>
    public static string? Chosen(MeetingSettings settings, MeetingChannel channel) =>
        channel == MeetingChannel.Me ? settings.MicrophoneDevice : settings.OutputDevice;

    public static void Choose(MeetingSettings settings, MeetingDeviceOption option)
    {
        if (option.Channel == MeetingChannel.Me) settings.MicrophoneDevice = option.DeviceId;
        else settings.OutputDevice = option.DeviceId;
    }

    /// <summary>
    /// What the picker offers for <paramref name="channel"/>: the Windows default, each active device, and the chosen device
    /// when it isn't connected (so the choice still shows, by the name Windows remembers it by).
    /// </summary>
    public static IReadOnlyList<MeetingDeviceOption> Options(MeetingChannel channel, string? chosenId, IReadOnlyList<MeetingAudioEndpoint> activeDevices,
        Func<string, MeetingAudioEndpoint?> findDevice)
    {
        List<MeetingDeviceOption> options = [new(channel, null, DefaultLabel, chosenId is null)];
        options.AddRange(activeDevices.Select(device => new MeetingDeviceOption(channel, device.Id, device.Name, device.Id == chosenId)));
        if (chosenId is not null && activeDevices.All(device => device.Id != chosenId))
            options.Add(new(channel, chosenId, $"{findDevice(chosenId)?.Name ?? "A removed device"} (not connected)", true));
        return options;
    }

    /// <summary>Both channels' options on this PC now, microphones first.</summary>
    [ExcludeFromCodeCoverage(Justification = "Lists the real Windows sound devices; the options are Options, tested with fixed lists.")]
    public static IReadOnlyList<MeetingDeviceOption> ListOptions(MeetingSettings settings) =>
    [
        .. Options(MeetingChannel.Me, settings.MicrophoneDevice, ListActive(DataFlow.Capture), Find),
        .. Options(MeetingChannel.Them, settings.OutputDevice, ListActive(DataFlow.Render), Find)
    ];

    [ExcludeFromCodeCoverage(Justification = "Enumerates the real Windows sound devices.")]
    private static IReadOnlyList<MeetingAudioEndpoint> ListActive(DataFlow flow)
    {
        try
        {
            using MMDeviceEnumerator enumerator = new();
            List<MeetingAudioEndpoint> devices = [];
            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                using (device) devices.Add(Read(device));
            return devices;
        }
        catch (COMException exception)
        {
            Console.WriteLine($"Meeting devices: couldn't list the {flow} devices ({exception.Message}).");
            return [];
        }
    }

    /// <summary>A device by id in any state (Windows remembers unplugged ones), or null when it is no longer installed.</summary>
    [ExcludeFromCodeCoverage(Justification = "Reads a real Windows sound device.")]
    public static MeetingAudioEndpoint? Find(string deviceId)
    {
        try
        {
            using MMDeviceEnumerator enumerator = new();
            using MMDevice device = enumerator.GetDevice(deviceId);
            return Read(device);
        }
        catch (COMException)
        {
            return null;
        }
    }

    [ExcludeFromCodeCoverage(Justification = "Reads a real device's property store; the decision is Classify.")]
    internal static MeetingAudioEndpoint Read(MMDevice device)
    {
        PropertyStore properties = device.Properties;
        return new MeetingAudioEndpoint(device.ID, device.FriendlyName,
            properties.Contains(PropertyKeys.PKEY_AudioEndpoint_FormFactor) ? Convert.ToInt32(properties[PropertyKeys.PKEY_AudioEndpoint_FormFactor].Value) : null,
            properties.Contains(EnumeratorNameKey) ? properties[EnumeratorNameKey].Value as string : null,
            device.State == DeviceState.Active);
    }
}
