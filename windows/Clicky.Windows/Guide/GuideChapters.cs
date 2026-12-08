using Clicky.Windows.Configuration;
using Clicky.Windows.Guide.Chapters;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Guide;

/// <summary>Where each chapter's steps live (one file per chapter under Chapters/) and what the card calls it.</summary>
internal static class GuideChapters
{
    /// <summary>The order the tour walks the chapters in, forwards and back; a chapter missing from it (Keys) is never walked.</summary>
    public static readonly IReadOnlyList<GuideChapterId> Order =
        [GuideChapterId.Welcome, GuideChapterId.SetUp, GuideChapterId.Talk, GuideChapterId.Dictate, GuideChapterId.Meetings];

    /// <summary>A chapter's steps, built from the live config so key names follow the user's shortcuts. Empty: not written yet.</summary>
    public static IReadOnlyList<GuideStep> Steps(GuideChapterId chapter, ClickyConfiguration configuration) => chapter switch
    {
        GuideChapterId.Welcome => WelcomeChapter.Steps(configuration),
        GuideChapterId.SetUp => SignInChapter.Steps(configuration),
        GuideChapterId.Talk => TalkChapter.Steps(configuration),
        GuideChapterId.Dictate => DictateChapter.Steps(configuration),
        GuideChapterId.Meetings => MeetingsChapter.Steps(configuration),
        _ => [] // Keys: kept so an older guide.json loads, never walked.
    };

    /// <summary>The small line above the card's title.</summary>
    public static string Name(GuideChapterId chapter) => chapter switch
    {
        GuideChapterId.Welcome => "Welcome",
        GuideChapterId.SetUp => "Set up",
        GuideChapterId.Talk => "Try it: talk",
        GuideChapterId.Dictate => "Try it: dictate",
        _ => "Try it: meeting notes"
    };

    /// <summary>The talk shortcut Clicky really listens for, one key cap per key (e.g. "Ctrl", "Alt").</summary>
    public static IReadOnlyList<string> TalkKeys(ClickyConfiguration configuration) =>
        CompanionPanelText.FormatEffectiveShortcutForDisplay(configuration.PushToTalkShortcut).Split(" + ");
}
