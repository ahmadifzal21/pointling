using Clicky.Windows.Companion;
using Clicky.Windows.Tray;

namespace Clicky.Windows.Tests;

public sealed class CompanionPanelTextTests
{
    [Theory]
    [InlineData(false, CompanionVoiceState.Listening, "Ready")]
    [InlineData(true, CompanionVoiceState.Idle, "Active")]
    [InlineData(true, CompanionVoiceState.Listening, "Listening")]
    [InlineData(true, CompanionVoiceState.Processing, "Thinking")]
    [InlineData(true, CompanionVoiceState.Responding, "Responding")]
    public void StatusText_MatchesOverlayAndVoiceState(bool isCursorOverlayVisible, CompanionVoiceState voiceState, string expectedStatusText)
    {
        Assert.Equal(expectedStatusText, CompanionPanelText.GetStatusText(isCursorOverlayVisible, voiceState));
    }

    [Fact]
    public void StatusText_UnknownVoiceState_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CompanionPanelText.GetStatusText(true, (CompanionVoiceState)99));
    }

    [Fact]
    public void StatusDot_InactiveReadyBusy()
    {
        Assert.Equal(CompanionStatusDotColor.Inactive, CompanionPanelText.GetStatusDotColor(false, CompanionVoiceState.Idle));
        Assert.Equal(CompanionStatusDotColor.Ready, CompanionPanelText.GetStatusDotColor(true, CompanionVoiceState.Idle));
        Assert.Equal(CompanionStatusDotColor.Busy, CompanionPanelText.GetStatusDotColor(true, CompanionVoiceState.Processing));
    }

    [Theory]
    [InlineData("ctrl+alt", "Ctrl + Alt")]
    [InlineData(" Ctrl + shift+F9", "Ctrl + Shift + F9")]
    [InlineData("win+space", "Win + Space")]
    [InlineData("alt+k", "Alt + K")]
    [InlineData("", "(no shortcut set)")]
    [InlineData("control+option+shift", "Ctrl + Alt + Shift")]
    [InlineData("windows+meta+cmd+SPACE", "Win + Win + Win + Space")]
    [InlineData("ctrx+altx+shifx+wix+spacx+controx+optiox+windowx+metx+cmx", "Ctrx + Altx + Shifx + Wix + Spacx + Controx + Optiox + Windowx + Metx + Cmx")]
    public void Shortcut_FormattedForDisplay(string configuredShortcut, string expectedDisplayText)
    {
        Assert.Equal(expectedDisplayText, CompanionPanelText.FormatShortcutForDisplay(configuredShortcut));
    }

    [Theory]
    [InlineData("ctrl+shift+space", "Ctrl + Shift + Space")]
    [InlineData("ctrl+hyper", "Ctrl + Alt")]
    [InlineData("", "Ctrl + Alt")]
    public void EffectiveShortcut_FallsBackToCtrlAltWhenInvalid(string configuredShortcut, string expectedDisplayText)
    {
        Assert.Equal(expectedDisplayText, CompanionPanelText.FormatEffectiveShortcutForDisplay(configuredShortcut));
    }

    [Fact]
    public void ShortcutNote_ExplainsInvalidShortcutsAndTheAltGrClash()
    {
        Assert.Contains("isn't a valid shortcut", CompanionPanelText.GetShortcutNote("ctrl+hyper"));
        Assert.Contains("AltGr", CompanionPanelText.GetShortcutNote("ctrl+alt"));
        Assert.Contains("AltGr", CompanionPanelText.GetShortcutNote("ctrl+alt+space"));
        Assert.DoesNotContain("restart", CompanionPanelText.GetShortcutNote("ctrl+alt")); // The shortcut applies live now.
        Assert.Contains("Settings > General", CompanionPanelText.GetShortcutNote("ctrl+hyper"));
        Assert.Null(CompanionPanelText.GetShortcutNote("ctrl+shift+space"));
        Assert.Null(CompanionPanelText.GetShortcutNote("alt+f1"));
    }

    [Theory]
    [InlineData(Configuration.ChatBackendKind.ClaudeCodeCli, Configuration.ChatBackendKind.CodexCli, "Codex")]
    [InlineData(Configuration.ChatBackendKind.CodexCli, Configuration.ChatBackendKind.ClaudeCodeCli, "Claude")]
    [InlineData(Configuration.ChatBackendKind.CodexCli, Configuration.ChatBackendKind.ApiEndpoint, "the API endpoint")]
    [InlineData(Configuration.ChatBackendKind.CodexCli, Configuration.ChatBackendKind.CodexCli, null)] // Same backend: no routing.
    [InlineData(Configuration.ChatBackendKind.ClaudeCodeCli, null, null)] // Routing off.
    public void RoutingNote_SaysWhereComplexQuestionsGo(Configuration.ChatBackendKind answer, Configuration.ChatBackendKind? complex, string? target)
    {
        string? note = CompanionPanelText.GetRoutingNote(new Configuration.JobBackendRouting { Answer = answer, Complex = complex });

        if (target is null) Assert.Null(note);
        else Assert.StartsWith($"Complex questions (why, explain, fix, plan…) go to {target}.", note);
    }
}
