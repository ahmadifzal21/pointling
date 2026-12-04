namespace Clicky.Windows.Configuration;

/// <summary>A service turned the API key down (HTTP 401/403, or an auth error message): retrying with the same key won't help.</summary>
internal sealed class ApiKeyRejectedException(string message) : Exception(message);
