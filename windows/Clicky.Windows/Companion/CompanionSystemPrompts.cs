using System.IO;

namespace Clicky.Windows.Companion;

/// <summary>
/// The system prompt: Windows-only since E11 (reply programs; see Prompts/companion.md).
/// </summary>
public static class CompanionSystemPrompts
{
    /// <summary>
    /// Prompt for every answer turn, voice or typed (E11 T11.6): the reply-program format, every call, drawing style,
    /// walkthroughs, the app's context lines and worked examples. Written for this app (not the Mac's prompt), in
    /// Companion/Prompts/companion.md, embedded in the assembly.
    /// </summary>
    public static readonly string CompanionVoiceResponseSystemPrompt = ReadEmbeddedPrompt("Clicky.Prompts.companion.md");

    internal static string ReadEmbeddedPrompt(string resourceName)
    {
        using Stream stream = typeof(CompanionSystemPrompts).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The prompt resource {resourceName} is missing from the build.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }
}
