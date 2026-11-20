using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Clicky.Windows.Companion;

/// <summary>One finished turn as the history peek shows it: what the user asked and what Clicky showed and said.</summary>
/// <param name="User">The question as transcribed or typed; empty for a walkthrough's follow-up step.</param>
internal sealed record ConversationTurn(DateTimeOffset At, string User, string Reply, bool Voice, string Backend);

/// <summary>A run of turns with no gap longer than <see cref="ConversationLog.SessionGap"/>; <see cref="Id"/> names its file.</summary>
internal sealed record ConversationSession(string Id, DateTimeOffset StartedAt);

/// <param name="IsUnreadable">The session has saved lines, but none could be decrypted or parsed (another Windows user's file).</param>
internal sealed record ConversationRead(IReadOnlyList<ConversationTurn> Turns, bool IsUnreadable);

/// <summary>
/// The conversation history the user can look back at (the history peek), separate from the 10 exchanges the model gets
/// (<see cref="CompanionConversationHistory"/>). One file per session in a history folder next to the config file, one
/// line per turn, each line encrypted for the current Windows user (DPAPI). Text only: screenshots are never stored.
/// With <see cref="Keep"/> off nothing is written, and only this run's turns are kept, in memory. UI thread only.
/// </summary>
internal sealed class ConversationLog(string historyFolder, Func<DateTimeOffset>? clock = null)
{
    /// <summary>A question asked after this much quiet starts a new session.</summary>
    public static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(30);

    private const string SessionIdFormat = "yyyyMMdd-HHmmss";

    /// <summary>Ties the encrypted lines to this use, so another app's DPAPI blob can't be passed off as a turn.</summary>
    private static readonly byte[] Entropy = "Clicky conversation history v1"u8.ToArray();

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Func<DateTimeOffset> clock = clock ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, List<ConversationTurn>> memorySessions = [];
    private ConversationSession? currentSession;
    private DateTimeOffset lastTurnAt;

    /// <summary>The history folder next to the config file in use, so a test run's copy keeps its own history.</summary>
    public static string FolderNextTo(string configurationFilePath) =>
        Path.Combine(Path.GetDirectoryName(configurationFilePath) ?? ".", "history");

    /// <summary>Whether turns are saved to disk (config history.keep).</summary>
    public bool Keep { get; set; } = true;

    public string HistoryFolder => historyFolder;

    /// <summary>Records a finished turn; returns it and the session it went into (a new one after app start or a long gap).</summary>
    public (ConversationSession Session, ConversationTurn Turn) Append(string user, string reply, bool isVoice, string backend)
    {
        DateTimeOffset now = clock();
        if (currentSession is null || now - lastTurnAt > SessionGap) currentSession = StartSession(now);
        lastTurnAt = now;
        ConversationTurn turn = new(now, user, reply, isVoice, backend);
        if (memorySessions.TryGetValue(currentSession.Id, out List<ConversationTurn>? memoryTurns)) memoryTurns.Add(turn);
        if (!Keep) return (currentSession, turn);
        try
        {
            Directory.CreateDirectory(historyFolder);
            File.AppendAllText(SessionPath(currentSession.Id), Protect(turn) + "\n");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Trace.TraceWarning($"Couldn't save the turn to the conversation history: {exception.Message}");
        }
        return (currentSession, turn);
    }

    /// <summary>Saved sessions plus this run's unsaved ones, newest first.</summary>
    public IReadOnlyList<ConversationSession> Sessions()
    {
        Dictionary<string, ConversationSession> sessions = [];
        foreach (string id in memorySessions.Keys) sessions[id] = new(id, ParseSessionStart(id)!.Value);
        try
        {
            foreach (string path in Directory.EnumerateFiles(historyFolder, "*.jsonl"))
                if (Path.GetFileNameWithoutExtension(path) is var id && ParseSessionStart(id) is { } startedAt)
                    sessions[id] = new(id, startedAt);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing saved yet.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Couldn't list the conversation history: {exception.Message}");
        }
        return sessions.Values.OrderByDescending(session => session.StartedAt).ThenByDescending(session => session.Id, StringComparer.Ordinal).ToArray();
    }

    /// <summary>A session's turns, oldest first. A line that can't be decrypted or parsed is skipped.</summary>
    public ConversationRead Read(ConversationSession session)
    {
        // This run's sessions are whole in memory, even when keep was switched off part-way through.
        if (memorySessions.TryGetValue(session.Id, out List<ConversationTurn>? memoryTurns)) return new(memoryTurns.ToArray(), IsUnreadable: false);
        string[] lines;
        try
        {
            lines = File.ReadAllLines(SessionPath(session.Id));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Couldn't read a conversation: {exception.Message}");
            return new([], IsUnreadable: true);
        }
        List<ConversationTurn> turns = [];
        int savedLines = 0;
        foreach (string line in lines)
        {
            if (line.Length == 0) continue;
            savedLines++;
            if (Unprotect(line) is { } turn) turns.Add(turn);
        }
        if (turns.Count < savedLines) Trace.TraceWarning($"Skipped {savedLines - turns.Count} unreadable line(s) in conversation {session.Id}.");
        return new(turns, IsUnreadable: savedLines > 0 && turns.Count == 0);
    }

    /// <summary>Deletes saved sessions that started more than <paramref name="days"/> days ago (run at start-up).</summary>
    public void DeleteOlderThan(int days)
    {
        if (days <= 0) return;
        DateTimeOffset cutoff = clock() - TimeSpan.FromDays(days);
        foreach (ConversationSession session in Sessions().Where(session => session.StartedAt < cutoff))
            DeleteFile(SessionPath(session.Id));
    }

    /// <summary>Deletes every saved session and forgets this run's; the next turn starts a new session.</summary>
    public void Clear()
    {
        foreach (ConversationSession session in Sessions()) DeleteFile(SessionPath(session.Id));
        memorySessions.Clear();
        currentSession = null;
    }

    private ConversationSession StartSession(DateTimeOffset now)
    {
        // A session saved by an earlier run can have this second's name (after a restart within the second, or a clock change);
        // the new one moves on a second so names stay unique.
        DateTimeOffset startedAt = now;
        string id = startedAt.ToString(SessionIdFormat, CultureInfo.InvariantCulture);
        while (File.Exists(SessionPath(id)))
        {
            startedAt = startedAt.AddSeconds(1);
            id = startedAt.ToString(SessionIdFormat, CultureInfo.InvariantCulture);
        }
        memorySessions[id] = [];
        return new ConversationSession(id, ParseSessionStart(id)!.Value);
    }

    private string SessionPath(string id) => Path.Combine(historyFolder, id + ".jsonl");

    private static DateTimeOffset? ParseSessionStart(string id) =>
        DateTime.TryParseExact(id, SessionIdFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime local)
            ? new DateTimeOffset(local)
            : null;

    private static string Protect(ConversationTurn turn) => ProtectJson(JsonSerializer.SerializeToUtf8Bytes(turn, JsonOptions));

    /// <summary>One saved line: the JSON encrypted for the current Windows user, as base64.</summary>
    internal static string ProtectJson(byte[] json) =>
        Convert.ToBase64String(ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser));

    private static ConversationTurn? Unprotect(string line)
    {
        try
        {
            byte[] json = ProtectedData.Unprotect(Convert.FromBase64String(line), Entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<ConversationTurn>(json, JsonOptions) is { User: not null, Reply: not null } turn ? turn : null;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    private static void DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Couldn't delete {Path.GetFileName(path)} from the conversation history: {exception.Message}");
        }
    }
}

/// <summary>How the history peek names a session and stamps a turn, in the user's own time format.</summary>
internal static class ConversationLabels
{
    /// <summary>"Today, 2:14 PM", "Yesterday, 9:02 AM", "Mon 17 Nov, 4:40 PM" (this week) or "17 Nov 2026, 4:40 PM".</summary>
    public static string Session(DateTimeOffset startedAt, DateTimeOffset now, CultureInfo culture)
    {
        DateTime day = startedAt.LocalDateTime.Date;
        DateTime today = now.LocalDateTime.Date;
        string dayText = (today - day).Days switch
        {
            0 => "Today",
            1 => "Yesterday",
            > 1 and < 7 => startedAt.LocalDateTime.ToString("ddd d MMM", culture),
            _ => startedAt.LocalDateTime.ToString("d MMM yyyy", culture)
        };
        return $"{dayText}, {Time(startedAt, culture)}";
    }

    public static string Time(DateTimeOffset at, CultureInfo culture) => at.LocalDateTime.ToString("t", culture);
}
