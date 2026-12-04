using Clicky.Windows.AI;
using Clicky.Windows.Configuration;
using Clicky.Windows.Meeting;

namespace Clicky.Windows.Tests;

public sealed class MeetingAttendeeReaderTests
{
    private static readonly TimeSpan SnapTime = TimeSpan.FromMinutes(5);
    private static readonly LabeledScreenshotImage MeetingScreenshot = new([0xFF, 0xD8, 0xFF], "meeting window (image dimensions: 1280x720 pixels)");

    private const string GoodReply = """
        {"platform": "Microsoft Teams", "layout": "gallery", "attendeeCount": 7, "countSource": "participants-list",
         "names": ["Ana Lopez", "Bob Smith", "Ahmad"], "speaking": ["Bob Smith"], "selfName": "Ahmad"}
        """;

    [Fact]
    public void Parse_AGoodReply_ReadsEveryField()
    {
        MeetingAttendeeSnapshot snapshot = MeetingAttendeeReader.Parse(GoodReply, SnapTime)!;

        Assert.Equal(SnapTime, snapshot.MeetingTime);
        Assert.Equal("Microsoft Teams", snapshot.Platform);
        Assert.Equal("gallery", snapshot.Layout);
        Assert.Equal(7, snapshot.AttendeeCount);
        Assert.Equal("participants-list", snapshot.CountSource);
        Assert.Equal(["Ana Lopez", "Bob Smith", "Ahmad"], snapshot.Names);
        Assert.Equal(["Bob Smith"], snapshot.Speaking);
        Assert.Equal("Ahmad", snapshot.SelfName);
    }

    [Fact]
    public void Parse_ACodeFenceAndTextAround_AreIgnored()
    {
        MeetingAttendeeSnapshot? snapshot = MeetingAttendeeReader.Parse($"Here you go:\n```json\n{GoodReply}\n```\nHope that helps.", SnapTime);

        Assert.Equal(7, snapshot?.AttendeeCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("I can't see a meeting here.")]
    [InlineData("} nothing {")]
    [InlineData("{ not json at all }")]
    [InlineData("[1, 2] {\"unrelated\": true}")]
    [InlineData("{\"answer\": \"Bob\"}")]
    public void Parse_Garbage_IsNull(string reply)
    {
        Assert.Null(MeetingAttendeeReader.Parse(reply, SnapTime));
    }

    [Fact]
    public void Parse_MissingFields_FallBack()
    {
        MeetingAttendeeSnapshot snapshot = MeetingAttendeeReader.Parse("{\"names\": [\"Ana\"]}", SnapTime)!;

        Assert.Null(snapshot.Platform);
        Assert.Equal("other", snapshot.Layout);
        Assert.Null(snapshot.AttendeeCount);
        Assert.Equal("unknown", snapshot.CountSource);
        Assert.Equal(["Ana"], snapshot.Names);
        Assert.Empty(snapshot.Speaking);
        Assert.Null(snapshot.SelfName);
    }

    [Fact]
    public void Parse_WrongTypes_FallBackFieldByField()
    {
        MeetingAttendeeSnapshot snapshot = MeetingAttendeeReader.Parse("""
            {"platform": 3, "layout": "Mosaic", "attendeeCount": "seven", "countSource": 2,
             "names": ["Ana", 5, "", "  Ana  ", null, "Bob", "{LONG}"], "speaking": "Bob", "selfName": "   ",}
            """.Replace("{LONG}", new string('x', 101)), SnapTime)!;

        Assert.Null(snapshot.Platform);
        Assert.Equal("other", snapshot.Layout);
        Assert.Null(snapshot.AttendeeCount);
        Assert.Equal("unknown", snapshot.CountSource);
        Assert.Equal(["Ana", "Bob"], snapshot.Names);
        Assert.Equal(["Bob"], snapshot.Speaking);
        Assert.Null(snapshot.SelfName);
    }

    [Theory]
    [InlineData("7", 7)]
    [InlineData("\"12\"", 12)]
    [InlineData("0", null)]
    [InlineData("-3", null)]
    [InlineData("4.5", null)]
    [InlineData("null", null)]
    [InlineData("[3]", null)]
    public void Parse_AttendeeCount_IsAPositiveWholeNumber(string countJson, int? expectedCount)
    {
        Assert.Equal(expectedCount, MeetingAttendeeReader.Parse($"{{\"attendeeCount\": {countJson}}}", SnapTime)!.AttendeeCount);
    }

    [Fact]
    public void Parse_LayoutAndCountSource_AreReadCaseInsensitively()
    {
        MeetingAttendeeSnapshot snapshot = MeetingAttendeeReader.Parse("{\"layout\": \"Screen-Share\", \"countSource\": \"TILES\", \"speaking\": {}}", SnapTime)!;

        Assert.Equal("screen-share", snapshot.Layout);
        Assert.Equal("tiles", snapshot.CountSource);
        Assert.Empty(snapshot.Speaking);
    }

    [Fact]
    public async Task Read_SendsOneRequestWithTheScreenshotAndLogsCountsNotNames()
    {
        ScriptedBackend backend = new(_ => Task.FromResult(GoodReply));
        using RecordingTrace trace = new();

        MeetingAttendeeSnapshot? snapshot = await new MeetingAttendeeReader(backend, logText: false).ReadAsync(MeetingScreenshot, SnapTime, CancellationToken.None);

        Assert.Equal(7, snapshot?.AttendeeCount);
        CompanionChatRequest request = Assert.Single(backend.Requests);
        Assert.Equal(MeetingAttendeeReader.SystemPrompt, request.SystemPrompt);
        Assert.Contains("STRICT JSON", request.SystemPrompt);
        Assert.Same(MeetingScreenshot, Assert.Single(request.LabeledScreenshotImages));
        Assert.Empty(request.ConversationHistory);
        Assert.Null(request.HistoryVersion);
        string logLine = Assert.Single(trace.Messages, message => message.Contains("Meeting attendees read"));
        Assert.Contains("3 names, 1 speaking, count 7 (participants-list), layout gallery.", logLine);
        Assert.DoesNotContain(trace.Messages, message => message.Contains("Bob Smith"));
    }

    [Fact]
    public async Task Read_WithLogTextOn_LogsTheNames()
    {
        ScriptedBackend backend = new(_ => Task.FromResult("{\"names\": [\"Ana\"]}"));
        using RecordingTrace trace = new();

        await new MeetingAttendeeReader(backend, logText: true).ReadAsync(MeetingScreenshot, SnapTime, CancellationToken.None);

        Assert.Contains(trace.Messages, message => message.Contains("count none (unknown), layout other: Ana; speaking ; self "));
    }

    [Fact]
    public async Task Read_AnUnreadableReplyOrAFailedRequest_IsNull()
    {
        using RecordingTrace trace = new();

        Assert.Null(await new MeetingAttendeeReader(new ScriptedBackend(_ => Task.FromResult("Sorry, Bob Smith, no JSON")), logText: false)
            .ReadAsync(MeetingScreenshot, SnapTime, CancellationToken.None));
        Assert.Null(await new MeetingAttendeeReader(new ScriptedBackend(_ => throw new TimeoutException("too slow")), logText: false)
            .ReadAsync(MeetingScreenshot, SnapTime, CancellationToken.None));

        Assert.Contains(trace.Messages, message => message.Contains("unreadable reply (25 characters)"));
        Assert.Contains(trace.Messages, message => message.Contains("the request failed") && message.Contains("TimeoutException"));
        Assert.DoesNotContain(trace.Messages, message => message.Contains("Bob Smith"));
    }

    [Fact]
    public async Task Read_Cancelled_Throws()
    {
        ScriptedBackend backend = new(cancellationToken => Task.FromCanceled<string>(cancellationToken));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new MeetingAttendeeReader(backend, logText: false).ReadAsync(MeetingScreenshot, SnapTime, new CancellationToken(canceled: true)));
    }

    private sealed class ScriptedBackend(Func<CancellationToken, Task<string>> reply) : ICompanionChatBackend
    {
        public List<CompanionChatRequest> Requests { get; } = [];
        public ChatBackendKind BackendKind => ChatBackendKind.ClaudeCodeCli;
        public string DisplayName => "scripted";

        public Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
            Action<string>? onTextDelta = null)
        {
            Requests.Add(companionChatRequest);
            return reply(cancellationToken);
        }
    }
}

/// <summary>Records trace messages while it lives (other tests may trace too: assert with Contains).</summary>
file sealed class RecordingTrace : System.Diagnostics.TraceListener
{
    private readonly List<string> messages = [];
    public RecordingTrace() => System.Diagnostics.Trace.Listeners.Add(this);

    public IReadOnlyList<string> Messages
    {
        get { lock (messages) return [.. messages]; }
    }

    public override void Write(string? message) { lock (messages) messages.Add(message ?? ""); }
    public override void WriteLine(string? message) => Write(message);

    protected override void Dispose(bool disposing)
    {
        System.Diagnostics.Trace.Listeners.Remove(this);
        base.Dispose(disposing);
    }
}
