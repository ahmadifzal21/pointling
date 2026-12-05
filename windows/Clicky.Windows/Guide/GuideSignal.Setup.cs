using Clicky.Windows.AI;

namespace Clicky.Windows.Guide;

/// <summary>The signals of the Talk, Keys and Sign in chapters that the app (not the turn log) publishes.</summary>
internal abstract partial record GuideSignal
{
    /// <summary>A typed question started a turn (the turn log's TurnStarted "question"; a voice turn starts at "release").</summary>
    public sealed record TypedTurnStarted : GuideSignal;

    /// <summary>Hold to talk waited <see cref="GuideStepWatcher.NoTalkKeyDelay"/> without the talk shortcut going down.</summary>
    public sealed record NoTalkKeyYet : GuideSignal;

    /// <summary>The speech model's status line ("Downloading live speech model: 42%", "Live speech model ready.").</summary>
    public sealed record ModelProgress(string Status) : GuideSignal;

    /// <summary>The speaking voice's status line ("Setting up Woof Juno: downloading…", "Woof Juno is ready. Voice by Underdog Woof.").</summary>
    public sealed record VoiceStatus(string Status) : GuideSignal;

    /// <summary>Settings' Test checked a key: whether it works and the row's message (ApiKeyCheck's words; never the key).</summary>
    public sealed record KeyChecked(string SettingName, bool Works, string Message) : GuideSignal;

    /// <summary>A guide action opened Settings at this page, and the page has been laid out.</summary>
    public sealed record SettingsOpened(string Page) : GuideSignal;

    /// <summary>The CLI probe's report on both Claude Code and Codex (sign-in 5.1, and the pre-flight before Talk 1.2).</summary>
    public sealed record CliReportReady(CliSignInReport Report) : GuideSignal;

    /// <summary>One CLI's status from polling while an install or sign-in step shows.</summary>
    public sealed record CliStatusChanged(CliStatus Status) : GuideSignal;
}
