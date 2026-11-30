namespace Ferrous.Http;

/// <summary>
/// Exhaustive, zero-boxing discriminated union of outbound HTTP failure modes.
/// Replaces <see cref="HttpRequestException"/>, timeout <see cref="TaskCanceledException"/>,
/// non-success status codes, and <see cref="System.Text.Json.JsonException"/>.
/// </summary>
[DiscriminatedUnion(GenerateJsonConverter = false)]
public readonly partial struct HttpError
{
    /// <summary>Transport or DNS failure (<see cref="HttpRequestException"/>).</summary>
    [ErrorMessage("HTTP network error: {message}")]
    public static partial HttpError NetworkError(string message);

    /// <summary>Request exceeded <see cref="HttpClient.Timeout"/>.</summary>
    [ErrorMessage("HTTP request timed out: {message}")]
    public static partial HttpError Timeout(string message);

    /// <summary>Server responded with a non-2xx HTTP status code.</summary>
    [ErrorMessage("HTTP {statusCode} {reason}: {body}")]
    public static partial HttpError HttpStatus(int statusCode, string reason, string body);

    /// <summary>Response body could not be deserialized into the target type.</summary>
    [ErrorMessage("Failed to deserialize HTTP response: {message}")]
    public static partial HttpError DeserializationError(string message);
}
