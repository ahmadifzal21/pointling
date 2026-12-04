using Clicky.Windows.Configuration;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Guide;

/// <summary>Where each chapter's steps live (one file per chapter under Chapters/) and what the card calls it.</summary>
internal static class GuideChapters
{
    /// <summary>A chapter's steps, built from the live config so key names follow the user's shortcuts. Empty: not written yet.</summary>
    public static IReadOnlyList<GuideStep> Steps(GuideChapterId chapter, ClickyConfiguration configuration) => chapter switch
    {
        GuideChapterId.Welcome => WelcomeChapter.Steps(configuration),
        GuideChapterId.Talk => TalkChapter.Steps(configuration),
        GuideChapterId.Dictate => DictateChapter.Steps(configuration),
        GuideChapterId.Meetings => MeetingsChapter.Steps(configuration),
        GuideChapterId.Keys => KeysChapter.Steps(configuration),
        _ => SignInChapter.Steps(configuration)
    };

    /// <summary>The small line above the card's title.</summary>
    public static string Name(GuideChapterId chapter) => chapter switch
    {
        GuideChapterId.Welcome => "Welcome",
        GuideChapterId.Talk => "Talk to Pointling",
        GuideChapterId.Dictate => "Dictate anywhere",
        GuideChapterId.Meetings => "Meeting notes",
        GuideChapterId.Keys => "Service keys",
        _ => "Choose your AI"
    };

    /// <summary>The talk shortcut Clicky really listens for, one key cap per key (e.g. "Ctrl", "Alt").</summary>
    public static IReadOnlyList<string> TalkKeys(ClickyConfiguration configuration) =>
        CompanionPanelText.FormatEffectiveShortcutForDisplay(configuration.PushToTalkShortcut).Split(" + ");
}
