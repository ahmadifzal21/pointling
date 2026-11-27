using System.Diagnostics;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

/// <summary>The reply plus which backend produced it (the fallback, if the routed one failed).</summary>
public sealed record RoutedChatResponse(string ResponseText, ChatBackendKind AnsweringBackendKind);

/// <summary>
/// Sends each job to the backend the user picked for it and, if that backend throws or times out before any text arrived, tries
/// the configured fallback exactly once. Once text has streamed (and may already be spoken), a failure ends the turn instead.
/// Routing is read on every request, so tray / panel changes apply to the next question.
/// </summary>
/// <param name="getEmbeddingClassifier">
/// The routing classifier once loaded, else null (the keyword rule's word count decides); called at each press while routing
/// is on, which also starts loading it.
/// </param>
internal sealed class ChatBackendRouter(Func<JobBackendRouting> getCurrentRouting, IEnumerable<ICompanionChatBackend> chatBackends,
    Func<Companion.QuestionEmbeddingClassifier?>? getEmbeddingClassifier = null)
{
    private readonly IReadOnlyDictionary<ChatBackendKind, ICompanionChatBackend> chatBackendsByKind =
        chatBackends.ToDictionary(chatBackend => chatBackend.BackendKind);

    /// <summary>
    /// The keyword rule's pick for a question (E12 T12.5), logged; null when routing is off (no Complex backend, or the same as
    /// Answer) or there is no question (a follow-up), so the job's backend answers.
    /// </summary>
    public ChatBackendKind? ChooseBackendForQuestion(string question)
    {
        JobBackendRouting routing = getCurrentRouting();
        if (routing.Complex is not { } complexBackendKind || complexBackendKind == routing.Answer || string.IsNullOrWhiteSpace(question)) return null;
        (bool isComplex, string reason) = Companion.QuestionComplexityRule.Classify(question, getEmbeddingClassifier?.Invoke(), routing.GetComplexWordCount());
        ChatBackendKind chosenBackendKind = isComplex ? complexBackendKind : routing.Answer;
        Console.WriteLine($"Route: {(isComplex ? "complex" : "simple")} ({reason}) -> {chosenBackendKind}");
        return chosenBackendKind;
    }

    /// <param name="backendOverride">
    /// The backend <see cref="ChooseBackendForQuestion"/> picked (or a walkthrough's), instead of the job's. If it fails, the
    /// fallback is tried, or the job's own backend when the fallback is the one that just failed.
    /// </param>
    public async Task<RoutedChatResponse> GetResponseAsync(
        CompanionJobKind companionJobKind, CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null, ChatBackendKind? backendOverride = null)
    {
        JobBackendRouting routing = getCurrentRouting();
        ChatBackendKind jobBackendKind = routing.GetBackendForJob(companionJobKind);
        ChatBackendKind routedBackendKind = backendOverride ?? jobBackendKind;
        ChatBackendKind? fallbackBackendKind = routing.Fallback is { } configuredFallback && configuredFallback != routedBackendKind
            ? configuredFallback
            : routedBackendKind != jobBackendKind ? jobBackendKind : null;
        bool hasStreamedText = false;
        Action<string>? onRoutedTextDelta = onTextDelta is null ? null : textDelta =>
        {
            hasStreamedText = true;
            onTextDelta(textDelta);
        };
        try
        {
            return await GetResponseFromAsync(routedBackendKind, companionChatRequest, cancellationToken, onRoutedTextDelta).ConfigureAwait(false);
        }
        catch (Exception routedException) when (!cancellationToken.IsCancellationRequested && !hasStreamedText &&
                                                fallbackBackendKind is { } fallbackKind)
        {
            Trace.TraceWarning($"{companionJobKind} via {routedBackendKind} failed, trying {fallbackKind}: {routedException.Message}");
            try
            {
                return await GetResponseFromAsync(fallbackKind, companionChatRequest with { IsFallback = true }, cancellationToken, onTextDelta)
                    .ConfigureAwait(false);
            }
            catch (Exception fallbackException) when (!cancellationToken.IsCancellationRequested)
            {
                // Both messages matter: the first says why the user's choice failed, the second why the rescue did.
                throw new InvalidOperationException(
                    $"{routedException.Message} Fallback {DescribeBackend(fallbackKind)} also failed: {fallbackException.Message}",
                    new AggregateException(routedException, fallbackException));
            }
        }
    }

    /// <summary>
    /// Prestarts the request on the backend the job is routed to now (see <see cref="ICompanionChatBackend.Prestart"/>), and on the
    /// Complex backend too while routing is on: at the press the question isn't known yet. The one not chosen is discarded.
    /// </summary>
    public void Prestart(CompanionJobKind companionJobKind, string systemPrompt, IReadOnlyList<LabeledScreenshotImage> screenshots)
    {
        JobBackendRouting routing = getCurrentRouting();
        ChatBackendKind jobBackendKind = routing.GetBackendForJob(companionJobKind);
        if (chatBackendsByKind.TryGetValue(jobBackendKind, out ICompanionChatBackend? chatBackend))
            chatBackend.Prestart(systemPrompt, screenshots);
        if (routing.Complex is { } complexBackendKind && complexBackendKind != jobBackendKind)
        {
            getEmbeddingClassifier?.Invoke(); // Starts loading it, so it's usually ready by the release.
            if (chatBackendsByKind.TryGetValue(complexBackendKind, out ICompanionChatBackend? complexBackend))
                complexBackend.Prestart(systemPrompt, screenshots);
        }
    }

    /// <summary>Kills prestarted processes nobody will use; <paramref name="keep"/> is the backend about to answer.</summary>
    public void DiscardPrestarted(ChatBackendKind? keep = null)
    {
        foreach (ICompanionChatBackend chatBackend in chatBackendsByKind.Values)
            if (chatBackend.BackendKind != keep) chatBackend.DiscardPrestarted();
    }

    /// <summary>Clicky is quitting: every backend stops what it keeps alive (prestarted processes, a Claude session).</summary>
    public void Shutdown()
    {
        foreach (ICompanionChatBackend chatBackend in chatBackendsByKind.Values) chatBackend.Shutdown();
    }

    private async Task<RoutedChatResponse> GetResponseFromAsync(
        ChatBackendKind chatBackendKind, CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
        Action<string>? onTextDelta)
    {
        if (!chatBackendsByKind.TryGetValue(chatBackendKind, out ICompanionChatBackend? chatBackend))
            throw new InvalidOperationException($"No {chatBackendKind} backend is available.");
        string responseText = await chatBackend.GetResponseTextAsync(companionChatRequest, cancellationToken, onTextDelta).ConfigureAwait(false);
        return new RoutedChatResponse(responseText, chatBackendKind);
    }

    private string DescribeBackend(ChatBackendKind chatBackendKind) =>
        chatBackendsByKind.TryGetValue(chatBackendKind, out ICompanionChatBackend? chatBackend) ? chatBackend.DisplayName : chatBackendKind.ToString();
}
