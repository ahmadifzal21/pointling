using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingAudioDevicesTests
{
    [Theory]
    // What this laptop's endpoints reported on 3 Dec 2026 (form factor, bus).
    [InlineData("Speakers (Realtek(R) Audio)", 1, "INTELAUDIO", "Speakers")]
    [InlineData("Headphones (Realtek(R) Audio)", 3, "INTELAUDIO", "Headphones")]
    [InlineData("Headphones (Buds Pro)", 3, "BTHENUM", "Headphones")]
    [InlineData("Headphones (AirPods Pro )", 3, "BTHENUM", "Headphones")]
    [InlineData("Headphones (Buds Pro)", 3, "INTELAUDIO", "Headphones")] // Bluetooth through Intel's audio offload.
    [InlineData("Headset (Buds Pro Hands-Free)", 5, "INTELAUDIO", "Headphones")]
    [InlineData("Speakers (EarPods)", 1, "USB", "Headphones")] // The name wins over the driver's "Speakers".
    [InlineData("Speakers (Intel® Smart Sound Technology for Bluetooth® Audio)", 1, "INTELAUDIO", "Unknown")]
    [InlineData("Speakers (Intel® Smart Sound Technology for USB Audio)", 1, "INTELAUDIO", "Speakers")]
    [InlineData("Speakers (DualSense Wireless Controller)", 1, "INTELAUDIO", "Speakers")]
    [InlineData("AML TV (HD Audio Driver for Display Audio)", 9, "HDAUDIO", "Speakers")]
    [InlineData("Digital Output (Tab S9 FE+)", 9, "AudioEndpointPlugin", "Speakers")]
    [InlineData("Internal AUX Jack (Intel® Smart Sound Technology for Digital Microphones)", 10, "INTELAUDIO", "Unknown")]
    // Others.
    [InlineData("Hands-Free AG Audio", null, "BTHHFENUM", "Headphones")]
    [InlineData("Speakers (JBL Flip 5)", 1, "BTHENUM", "Unknown")]
    [InlineData("Handset (Polycom)", 6, "USB", "Headphones")]
    [InlineData("Line Out (Realtek(R) Audio)", 2, "HDAUDIO", "Speakers")]
    [InlineData("SPDIF Out (Realtek(R) Audio)", 8, "HDAUDIO", "Speakers")]
    [InlineData("Remote Audio", null, null, "Unknown")]
    [InlineData("Galaxy Buds2 Stereo", null, "BTHENUM", "Headphones")]
    public void Classify_TellsHeadphonesFromSpeakers_ByFormFactorThenBusThenName(string name, int? formFactor, string? enumerator, string expected) =>
        Assert.Equal(expected, MeetingAudioDevices.Classify(new MeetingAudioEndpoint("id", name, formFactor, enumerator)).ToString());

    [Fact]
    public void OnHeadphones_IsTheEchoCancellersSwitch()
    {
        Assert.True(new MeetingCallHeardOn(MeetingOutputKind.Headphones, "Buds").OnHeadphones);
        Assert.False(new MeetingCallHeardOn(MeetingOutputKind.Speakers, "Speakers").OnHeadphones);
        Assert.Null(new MeetingCallHeardOn(MeetingOutputKind.Unknown, null).OnHeadphones);
    }

    [Fact]
    public void Options_OfferTheDefaultThenEachDevice_AndAChosenDeviceThatIsntConnectedStillShows()
    {
        MeetingAudioEndpoint[] microphones = [new("array", "Microphone Array"), new("usb", "USB mic")];
        Func<string, MeetingAudioEndpoint?> find = id => id == "jabra" ? new MeetingAudioEndpoint("jabra", "Jabra Evolve", IsActive: false) : null;

        Assert.Equal(
            [new MeetingDeviceOption(MeetingChannel.Me, null, MeetingAudioDevices.DefaultLabel, true),
             new MeetingDeviceOption(MeetingChannel.Me, "array", "Microphone Array", false),
             new MeetingDeviceOption(MeetingChannel.Me, "usb", "USB mic", false)],
            MeetingAudioDevices.Options(MeetingChannel.Me, null, microphones, find));
        Assert.Equal([false, false, true], MeetingAudioDevices.Options(MeetingChannel.Me, "usb", microphones, find).Select(option => option.IsChosen));
        Assert.Equal(new MeetingDeviceOption(MeetingChannel.Them, "jabra", "Jabra Evolve (not connected)", true),
            MeetingAudioDevices.Options(MeetingChannel.Them, "jabra", microphones, find).Last());
        Assert.Equal("A removed device (not connected)", MeetingAudioDevices.Options(MeetingChannel.Me, "gone", [], find).Last().Label);
    }

    [Fact]
    public void Choose_SavesEachChannelsDevice_AndChosenReadsItBack()
    {
        MeetingSettings settings = new();

        MeetingAudioDevices.Choose(settings, new MeetingDeviceOption(MeetingChannel.Me, "usb", "USB mic", false));
        MeetingAudioDevices.Choose(settings, new MeetingDeviceOption(MeetingChannel.Them, "buds", "Buds", false));

        Assert.Equal(("usb", "buds"), (settings.MicrophoneDevice, settings.OutputDevice));
        Assert.Equal("usb", MeetingAudioDevices.Chosen(settings, MeetingChannel.Me));
        Assert.Equal("buds", MeetingAudioDevices.Chosen(settings, MeetingChannel.Them));
        MeetingAudioDevices.Choose(settings, new MeetingDeviceOption(MeetingChannel.Them, null, MeetingAudioDevices.DefaultLabel, false));
        Assert.Null(settings.OutputDevice);
    }
}
