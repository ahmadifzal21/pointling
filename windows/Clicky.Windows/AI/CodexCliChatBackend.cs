using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

/// <summary>
/// One ephemeral, read-only <c>codex exec</c> run per request, using the user's existing Codex login. Codex only takes images
/// as files, so each request gets its own temp folder (screenshots + last-message file) that is deleted afterwards. A run can be
/// prestarted (<see cref="Prestart"/>): Codex spends about 1.5 s starting up before it reads the prompt from stdin. It reads its
/// --image files only after stdin is complete (checked against codex-cli, E11 T11.22), so a prestarted run reserves the image
/// paths and the request writes the screenshots there just before sending the prompt: a walkthrough step can prestart before
/// its screenshot exists.
/// </summary>
internal sealed class CodexCliChatBackend(Func<CodexCliBackendSettings> getSettings) : ICompanionChatBackend
{
    private CodexCliBackendSettings settings => getSettings(); // Read per request: a hand edit of the config file replaces the object.
    private readonly PrestartedCliProcessSlot prestartedProcess = new();

    public ChatBackendKind BackendKind => ChatBackendKind.CodexCli;
    public string DisplayName => "Codex CLI";

    /// <summary>What a prestarted run was started with; it suits a request with as many screenshots and the same settings.</summary>
    internal sealed record PrestartKey(int ScreenshotCount, string ExecutablePath, string? Model, string? ReasoningEffort)
    {
        public bool Suits(IReadOnlyList<LabeledScreenshotImage> screenshots, CodexCliBackendSettings currentSettings) =>
            ExecutablePath == currentSettings.ExecutablePath && Model == currentSettings.Model &&
            ReasoningEffort == currentSettings.ReasoningEffort && ScreenshotCount == screenshots.Count;

        /// <summary>Whether a held process's match key is a prestart that suits this request.</summary>
        public static bool MatchKeySuits(object matchKey, IReadOnlyList<LabeledScreenshotImage> screenshots, CodexCliBackendSettings currentSettings) =>
            matchKey is PrestartKey prestartKey && prestartKey.Suits(screenshots, currentSettings);
    }

    /// <summary>Screenshots with no bytes yet (a walkthrough step before its capture) only reserve their files.</summary>
    public void Prestart(string systemPrompt, IReadOnlyList<LabeledScreenshotImage> screenshots)
    {
        string requestDirectory = NewRequestDirectory();
        try
        {
            List<string> screenshotFilePaths = WriteScreenshots(requestDirectory, screenshots);
            CliChatProcess chatProcess = CliChatProcess.Start(CodexCliProtocol.BuildStartInfo(
                settings, screenshotFilePaths, LastMessageFilePath(requestDirectory), requestDirectory));
            prestartedProcess.Put(new PrestartedCliProcess(chatProcess,
                new PrestartKey(screenshots.Count, settings.ExecutablePath, settings.Model, settings.ReasoningEffort),
                requestDirectory, () => _ = DeleteRequestDirectoryAsync(requestDirectory)));
        }
        catch (Exception exception)
        {
            // The request will start its own run (and report a missing executable properly).
            Trace.TraceWarning($"Couldn't prestart Codex: {exception.Message}");
            _ = DeleteRequestDirectoryAsync(requestDirectory);
        }
    }

    public void DiscardPrestarted() => prestartedProcess.Discard();

    public async Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Console.WriteLine(CodexCliProtocol.DescribeRun(settings, companionChatRequest.IsFallback));
        // A prestarted run was started with --search, so a fallback request starts its own run without it.
        using PrestartedCliProcess? prestarted = companionChatRequest.IsFallback ? null : prestartedProcess.Take(matchKey =>
            PrestartKey.MatchKeySuits(matchKey, companionChatRequest.LabeledScreenshotImages, settings));
        string requestDirectory = prestarted?.WorkPath ?? NewRequestDirectory();
        // shortcut: a second agent message would be spoken too, though only the last is the answer; tools are off, so Codex sends
        // one. Upgrade if multi-message replies show up in the logs.
        Action<string>? onOutputLine = outputLine =>
        {
            if (companionChatRequest.OnWebContent is { } onWebContent && outputLine.Contains("\"web_search\"", StringComparison.Ordinal)) onWebContent();
            if (companionChatRequest.OnTokenUsage is { } onTokenUsage && CodexCliProtocol.TryGetTurnUsage(outputLine) is { } usage) onTokenUsage(usage);
            if (onTextDelta is not null && CodexCliProtocol.TryGetAgentMessageText(outputLine) is { Length: > 0 } messageText) onTextDelta(messageText);
        };
        try
        {
            string prompt = CodexCliProtocol.BuildPrompt(companionChatRequest);
            TimeSpan responseTimeout = TimeSpan.FromSeconds(settings.ResponseTimeoutSeconds);
            string lastMessageFilePath = LastMessageFilePath(requestDirectory);
            (string StandardOutput, string StandardError, int ExitCode) result;
            if (prestarted is not null)
            {
                // The run was started with these paths; the screenshots (the same ones, or the step's fresh ones) go there now.
                await Task.Run(() => WriteScreenshots(requestDirectory, companionChatRequest.LabeledScreenshotImages), cancellationToken).ConfigureAwait(false);
                result = await prestarted.Process.SendAsync(prompt, responseTimeout, cancellationToken, onOutputLine).ConfigureAwait(false);
            }
            else
            {
                List<string> screenshotFilePaths = await Task.Run(() => WriteScreenshots(requestDirectory, companionChatRequest.LabeledScreenshotImages),
                    cancellationToken).ConfigureAwait(false);
                result = await CliChatProcess.RunAsync(
                    CodexCliProtocol.BuildStartInfo(settings, screenshotFilePaths, lastMessageFilePath, requestDirectory, companionChatRequest.IsFallback),
                    prompt, responseTimeout, cancellationToken, onOutputLine).ConfigureAwait(false);
            }
            string? lastMessageText = File.Exists(lastMessageFilePath)
                ? await File.ReadAllTextAsync(lastMessageFilePath, CancellationToken.None).ConfigureAwait(false)
                : null;
            return CodexCliProtocol.ParseResponse(lastMessageText, result.StandardError, result.ExitCode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is 2 or 3)
        {
            throw new InvalidOperationException(
                $"Codex was not found at '{settings.ExecutablePath}'. Install Codex or set codexCli.executablePath in clicky.config.json to its executable.", exception);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException($"Codex did not respond within {settings.ResponseTimeoutSeconds} seconds.", exception);
        }
        finally
        {
            if (prestarted is null) await DeleteRequestDirectoryAsync(requestDirectory).ConfigureAwait(false); // A prestarted run cleans up on dispose.
        }
    }

    /// <summary>
    /// "Codex CLI: codex-cli 0.163.0" for the launch log, so a CLI auto-update shows up between launches; or why the version
    /// couldn't be read. Never throws.
    /// </summary>
    internal static async Task<string> DescribeVersionAsync(ProcessStartInfo versionStartInfo, TimeSpan timeout)
    {
        try
        {
            (string output, _, int exitCode) = await CliChatProcess.RunAsync(versionStartInfo, "", timeout, CancellationToken.None).ConfigureAwait(false);
            return exitCode == 0 ? $"Codex CLI: {output.Trim()}" : $"Codex CLI version unknown: exit code {exitCode}";
        }
        catch (Exception exception) when (exception is Win32Exception or TimeoutException)
        {
            return $"Codex CLI version unknown: {exception.Message}";
        }
    }

    private static int hasSweptOldRequestDirectories;

    private static string NewRequestDirectory()
    {
        // Folders (with screenshots) that a crash or a held file left behind: swept once per run, off the turn's path.
        if (Interlocked.Exchange(ref hasSweptOldRequestDirectories, 1) == 0)
            _ = Task.Run(() => DeleteOldFolders(Path.GetTempPath(), "clicky-codex-*", DateTime.UtcNow - TimeSpan.FromHours(1)));
        string requestDirectory = Path.Combine(Path.GetTempPath(), "clicky-codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(requestDirectory);
        return requestDirectory;
    }

    /// <summary>Deletes the folders matching <paramref name="pattern"/> last written before <paramref name="olderThanUtc"/>; one in use is left.</summary>
    internal static void DeleteOldFolders(string parentFolder, string pattern, DateTime olderThanUtc)
    {
        foreach (string folder in Directory.EnumerateDirectories(parentFolder, pattern))
        {
            if (Directory.GetLastWriteTimeUtc(folder) >= olderThanUtc) continue;
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // Next run.
        }
    }

    private static string LastMessageFilePath(string requestDirectory) => Path.Combine(requestDirectory, "last-message.txt");

    private static List<string> WriteScreenshots(string requestDirectory, IReadOnlyList<LabeledScreenshotImage> screenshots)
    {
        var screenshotFilePaths = new List<string>();
        for (int index = 0; index < screenshots.Count; index++)
        {
            string screenshotFilePath = Path.Combine(requestDirectory, $"screen-{index + 1}.jpg");
            if (screenshots[index].JpegImageBytes.Length > 0) File.WriteAllBytes(screenshotFilePath, screenshots[index].JpegImageBytes);
            screenshotFilePaths.Add(screenshotFilePath);
        }
        return screenshotFilePaths;
    }

    /// <summary>
    /// CliChatProcess waits for Codex itself, but after a cancel the rest of the killed tree can hold this folder (its working
    /// directory) for a moment longer, so retry briefly.
    /// </summary>
    private static Task DeleteRequestDirectoryAsync(string requestDirectory) => DeleteRequestDirectoryAsync(requestDirectory, TimeProvider.System);

    internal static async Task DeleteRequestDirectoryAsync(string requestDirectory, TimeProvider timeProvider)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { Directory.Delete(requestDirectory, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 10)
                {
                    Trace.TraceWarning($"Could not delete Codex temp folder '{requestDirectory}': {exception.Message}");
                    return;
                }
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), timeProvider, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
