using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Clicky.Windows.AI;

/// <summary>Error text from a service or a CLI's stderr, made safe to show in the panel and write to the log.</summary>
internal static partial class ErrorText
{
    /// <summary>The most of an error body read: a server that answers an error with megabytes can't fill memory.</summary>
    internal const int MaximumBodyCharacters = 64 * 1024;

    /// <summary>Hides API keys and tokens a CLI or server echoed back, and drops control characters (except line breaks and tabs).</summary>
    internal static string Redact(string text) =>
        ControlCharacterRegex().Replace(SecretRegex().Replace(text, match => match.Groups["label"].Success ? match.Groups["label"].Value + "[key]" : "[key]"), "");

    /// <summary>The start of an error body, at most <see cref="MaximumBodyCharacters"/>, for a response read as a stream.</summary>
    internal static async Task<string> ReadBodyStartAsync(HttpContent content, CancellationToken cancellationToken)
    {
        using StreamReader reader = new(await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        char[] buffer = new char[MaximumBodyCharacters];
        int read = await reader.ReadBlockAsync(buffer, cancellationToken).ConfigureAwait(false);
        return new string(buffer, 0, read);
    }

    [GeneratedRegex(@"(?<label>(?:x-api-key|api[_-]?key|authorization)[""']?\s*[:=]\s*[""']?(?:Bearer\s+)?)[^\s""',;]+|Bearer\s+[^\s""',;]+|\bsk-[A-Za-z0-9_\-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex SecretRegex();

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]")]
    private static partial Regex ControlCharacterRegex();
}
