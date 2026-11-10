using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Clicky.Windows.Configuration;

namespace Clicky.Windows.AI;

/// <summary>
/// Any model the user runs behind an OpenAI-compatible server (llama-server, LM Studio, Ollama, vLLM). It needs a
/// vision model to answer screen questions. Measured on a Core Ultra 5 laptop (10 Nov), a 2B vision model was too slow
/// and too inaccurate, so this is for PCs with a strong GPU, or as a fallback that works offline.
/// </summary>
internal sealed class LocalModelChatBackend(Func<LocalModelBackendSettings> getSettings, HttpClient? httpClient = null)
    : ICompanionChatBackend
{
    private LocalModelBackendSettings settings => getSettings(); // Read per request: a hand edit of the config file replaces the object.
    private static readonly HttpClient SharedHttpClient = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient httpClient = httpClient ?? SharedHttpClient;

    public ChatBackendKind BackendKind => ChatBackendKind.LocalModel;
    public string DisplayName => "Local model";

    public async Task<string> GetResponseTextAsync(CompanionChatRequest companionChatRequest, CancellationToken cancellationToken,
        Action<string>? onTextDelta = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LocalModelBackendSettings requestSettings = settings;
        Uri chatUri = LocalModelProtocol.BuildChatCompletionsUri(requestSettings);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromSeconds(requestSettings.ResponseTimeoutSeconds));
        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, chatUri)
            {
                Content = new StringContent(
                    LocalModelProtocol.BuildRequestJson(companionChatRequest, requestSettings.Model), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(requestSettings.ApiKey))
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", requestSettings.ApiKey.Trim());
            using HttpResponseMessage httpResponse = await httpClient
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token).ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode)
            {
                string errorBody = await httpResponse.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
                throw new InvalidOperationException(LocalModelProtocol.DescribeHttpError((int)httpResponse.StatusCode, errorBody));
            }
            await using Stream eventStream = await httpResponse.Content.ReadAsStreamAsync(timeoutSource.Token).ConfigureAwait(false);
            using var eventStreamReader = new StreamReader(eventStream, Encoding.UTF8);
            return await LocalModelProtocol.ReadResponseTextAsync(eventStreamReader, timeoutSource.Token, onTextDelta).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The local model did not answer within {requestSettings.ResponseTimeoutSeconds} seconds.", exception);
        }
        catch (HttpRequestException exception)
        {
            throw new InvalidOperationException(
                $"Could not reach the local model server at {chatUri.GetLeftPart(UriPartial.Authority)}. Is it running? {exception.Message}", exception);
        }
    }
}
