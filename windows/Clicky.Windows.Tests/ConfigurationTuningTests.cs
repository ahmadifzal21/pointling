using System.Text.Json;
using Clicky.Windows.AI;
using Clicky.Windows.Companion;
using Clicky.Windows.Configuration;
using Clicky.Windows.Input;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

/// <summary>The timing and limit settings: their defaults are the old built-in values, and out-of-range values are clamped.</summary>
public sealed class ConfigurationTuningTests
{
    [Fact]
    public void Defaults_KeepTheOldBuiltInTimingsAndLimits()
    {
        ClickyConfiguration configuration = new();
        PushToTalkGestureRecognizer recognizer = new();

        Assert.Equal(0.5, configuration.History.HideSeconds);
        Assert.Equal(3.0, configuration.Overlay.GetBubbleHoldSeconds());
        Assert.Equal(6.0, configuration.Overlay.GetAnswerBubbleHoldSeconds());
        Assert.Equal(Overlay.CursorOverlayManager.DrawingLifetimeSeconds, configuration.Overlay.GetDrawingSeconds());
        Assert.Equal(recognizer.TapMaximumDuration, configuration.Voice.GetTapMaximumDuration());
        Assert.Equal(recognizer.DoubleTapMaximumGap, configuration.Voice.GetDoubleTapMaximumGap());
        Assert.Equal(DictationNotepadSession.PauseBeforePolish, configuration.Dictation.GetPauseBeforePolish());
        Assert.Equal(QuestionComplexityRule.LongQuestionWordCount, configuration.JobRouting.GetComplexWordCount());
        Assert.Equal(CompanionConversationHistory.MaximumExchangeCount, configuration.Ai.GetHistoryExchanges());
        Assert.Equal(ClaudeCodeCliChatBackend.SessionIdleLimit, configuration.ClaudeCodeCli.GetSessionIdleLimit());
        Assert.Equal(1280, configuration.Screen.GetMaxDimension());
        Assert.Equal(0.8f, configuration.Screen.GetJpegQuality());
        Assert.Equal(4000, configuration.Screen.GetMaxTextChars());
        Assert.Equal(AnthropicMessagesProtocol.MaximumResponseTokens, configuration.ApiEndpoint.GetMaxTokens());
    }

    [Fact]
    public void ValuesBelowTheRange_AreRaisedToTheLowestSafeValue()
    {
        ClickyConfiguration configuration = new()
        {
            Overlay = new() { BubbleHoldSeconds = 0, AnswerBubbleHoldSeconds = 0, DrawingSeconds = 0 },
            Voice = new() { TapMaxMs = 0, DoubleTapGapMs = 0 },
            Dictation = new() { PauseBeforePolishSeconds = 0 },
            JobRouting = new() { ComplexWordCount = 0 },
            Ai = new() { HistoryExchanges = -1 },
            ClaudeCodeCli = new() { SessionIdleMinutes = 0 },
            Screen = new() { MaxDimension = 1, JpegQuality = 0, MaxTextChars = 1 },
            ApiEndpoint = new() { MaxTokens = 1 }
        };

        Assert.Equal(0.5, configuration.Overlay.GetBubbleHoldSeconds());
        Assert.Equal(1, configuration.Overlay.GetAnswerBubbleHoldSeconds());
        Assert.Equal(3, configuration.Overlay.GetDrawingSeconds());
        Assert.Equal(TimeSpan.FromMilliseconds(100), configuration.Voice.GetTapMaximumDuration());
        Assert.Equal(TimeSpan.FromMilliseconds(100), configuration.Voice.GetDoubleTapMaximumGap());
        Assert.Equal(TimeSpan.FromSeconds(0.3), configuration.Dictation.GetPauseBeforePolish());
        Assert.Equal(1, configuration.JobRouting.GetComplexWordCount());
        Assert.Equal(0, configuration.Ai.GetHistoryExchanges());
        Assert.Equal(TimeSpan.FromMinutes(1), configuration.ClaudeCodeCli.GetSessionIdleLimit());
        Assert.Equal(640, configuration.Screen.GetMaxDimension());
        Assert.Equal(0.3f, configuration.Screen.GetJpegQuality());
        Assert.Equal(500, configuration.Screen.GetMaxTextChars());
        Assert.Equal(64, configuration.ApiEndpoint.GetMaxTokens());
    }

    [Fact]
    public void ValuesAboveTheRange_AreLoweredToTheHighestSafeValue()
    {
        ClickyConfiguration configuration = new()
        {
            Overlay = new() { BubbleHoldSeconds = 999, AnswerBubbleHoldSeconds = 999, DrawingSeconds = 9999 },
            Voice = new() { TapMaxMs = 99999, DoubleTapGapMs = 99999 },
            Dictation = new() { PauseBeforePolishSeconds = 99 },
            JobRouting = new() { ComplexWordCount = 9999 },
            Ai = new() { HistoryExchanges = 999 },
            ClaudeCodeCli = new() { SessionIdleMinutes = 9999 },
            Screen = new() { MaxDimension = 99999, JpegQuality = 5, MaxTextChars = 9_999_999 },
            ApiEndpoint = new() { MaxTokens = 9_999_999 }
        };

        Assert.Equal(30, configuration.Overlay.GetBubbleHoldSeconds());
        Assert.Equal(120, configuration.Overlay.GetAnswerBubbleHoldSeconds());
        Assert.Equal(600, configuration.Overlay.GetDrawingSeconds());
        Assert.Equal(TimeSpan.FromMilliseconds(1000), configuration.Voice.GetTapMaximumDuration());
        Assert.Equal(TimeSpan.FromMilliseconds(1500), configuration.Voice.GetDoubleTapMaximumGap());
        Assert.Equal(TimeSpan.FromSeconds(5), configuration.Dictation.GetPauseBeforePolish());
        Assert.Equal(200, configuration.JobRouting.GetComplexWordCount());
        Assert.Equal(50, configuration.Ai.GetHistoryExchanges());
        Assert.Equal(TimeSpan.FromMinutes(240), configuration.ClaudeCodeCli.GetSessionIdleLimit());
        Assert.Equal(3840, configuration.Screen.GetMaxDimension());
        Assert.Equal(1.0f, configuration.Screen.GetJpegQuality());
        Assert.Equal(50000, configuration.Screen.GetMaxTextChars());
        Assert.Equal(32000, configuration.ApiEndpoint.GetMaxTokens());
    }

    [Fact]
    public void TheFile_UsesTheDocumentedNames()
    {
        const string json = """
            {
              "history": { "hideSeconds": 1.5 },
              "overlay": { "bubbleHoldSeconds": 4, "answerBubbleHoldSeconds": 9, "drawingSeconds": 12 },
              "voice": { "tapMaxMs": 300, "doubleTapGapMs": 450 },
              "dictation": { "pauseBeforePolishSeconds": 2 },
              "jobRouting": { "complexWordCount": 20 },
              "ai": { "historyExchanges": 4 },
              "claudeCodeCli": { "sessionIdleMinutes": 30 },
              "screen": { "maxDimension": 1920, "jpegQuality": 0.9, "maxTextChars": 8000 },
              "apiEndpoint": { "maxTokens": 2048 }
            }
            """;

        ClickyConfiguration configuration = JsonSerializer.Deserialize<ClickyConfiguration>(json, ClickyConfigurationStore.ConfigurationJsonSerializerOptions)!;

        Assert.Equal(1.5, configuration.History.HideSeconds);
        Assert.Equal((4.0, 9.0, 12.0), (configuration.Overlay.BubbleHoldSeconds, configuration.Overlay.AnswerBubbleHoldSeconds, configuration.Overlay.DrawingSeconds));
        Assert.Equal((300, 450), (configuration.Voice.TapMaxMs, configuration.Voice.DoubleTapGapMs));
        Assert.Equal(2, configuration.Dictation.PauseBeforePolishSeconds);
        Assert.Equal(20, configuration.JobRouting.ComplexWordCount);
        Assert.Equal(4, configuration.Ai.HistoryExchanges);
        Assert.Equal(30, configuration.ClaudeCodeCli.SessionIdleMinutes);
        Assert.Equal((1920, 0.9, 8000), (configuration.Screen.MaxDimension, configuration.Screen.JpegQuality, configuration.Screen.MaxTextChars));
        Assert.Equal(2048, configuration.ApiEndpoint.MaxTokens);

        string saved = JsonSerializer.Serialize(new ClickyConfiguration(), ClickyConfigurationStore.ConfigurationJsonSerializerOptions);
        Assert.Contains("\"overlay\": {", saved); // A saved file shows every setting, ready to edit.
        Assert.Contains("\"maxTextChars\": 4000", saved);
        Assert.DoesNotContain("getMaxTextChars", saved, StringComparison.OrdinalIgnoreCase);
    }
}
