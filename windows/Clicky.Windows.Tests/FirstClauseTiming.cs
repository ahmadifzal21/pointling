namespace Clicky.Windows.Tests;

/// <summary>
/// Kokoro first-sound plan, step B: from a reply's streamed text pieces and their arrival times, when the first <c>say("…")</c>
/// line was complete (its closing <c>")</c>) against when a first clause of it was: the first , . ? ! ; : after at least
/// <see cref="MinClauseTokens"/> Kokoro tokens, or a forced cut once <see cref="ForcedCutTokens"/> tokens had arrived.
/// The difference is what speaking the first clause early (step C) would save on the wait for the line.
/// </summary>
internal static class FirstClauseTiming
{
    public const int MinClauseTokens = 15, ForcedCutTokens = 30;

    /// <param name="ClauseTokens">Tokens in the first chunk step C would speak (the whole line when no cut came first).</param>
    public sealed record Result(double FirstTextMs, double ClauseMs, double LineMs, int ClauseTokens, int LineTokens, string Clause, string Line);

    /// <param name="countTokens">Kokoro's token count for a piece of spoken text.</param>
    /// <returns>Null when the reply never completed a say line.</returns>
    public static Result? Analyze(IReadOnlyList<(double Ms, string Delta)> pieces, Func<string, int> countTokens)
    {
        string text = "";
        double clauseMs = double.NaN;
        string clause = "";
        foreach ((double ms, string delta) in pieces)
        {
            text += delta;
            int sayStart = text.IndexOf("say(\"", StringComparison.Ordinal);
            if (sayStart < 0) continue;
            string afterSay = text[(sayStart + 5)..];
            int closing = afterSay.IndexOf("\")", StringComparison.Ordinal);
            string spoken = closing >= 0 ? afterSay[..closing] : afterSay;
            if (double.IsNaN(clauseMs))
            {
                for (int index = 0; index < spoken.Length; index++)
                {
                    if (",.?!;:".Contains(spoken[index]) && countTokens(spoken[..(index + 1)]) >= MinClauseTokens)
                    {
                        (clauseMs, clause) = (ms, spoken[..(index + 1)]);
                        break;
                    }
                }
                // Forced cut at the last whole word, while the line is still open.
                if (double.IsNaN(clauseMs) && closing < 0 && countTokens(spoken) >= ForcedCutTokens && spoken.LastIndexOf(' ') is > 0 and var space)
                    (clauseMs, clause) = (ms, spoken[..space]);
            }
            if (closing < 0) continue;
            if (double.IsNaN(clauseMs)) (clauseMs, clause) = (ms, spoken);
            return new Result(pieces[0].Ms, clauseMs, ms, countTokens(clause), countTokens(spoken), clause, spoken);
        }
        return null;
    }
}
