using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Ferrous.Results;

namespace Ferrous.Http;

/// <summary>
/// Exception-free <see cref="HttpClient"/> extension methods returning
/// <see cref="Task{TResult}"/> of <see cref="Result{T, TError}"/> with exhaustive <see cref="HttpError"/> variants.
/// </summary>
public static class FerrousHttpClientExtensions
{
    private const string JsonAotMessage = "JSON reflection serialization may require unreferenced code; pass a JsonTypeInfo<T> overload for NativeAOT.";

    /// <summary>Sends a GET request and returns the raw response body as a <see cref="string"/>.</summary>
    public static async Task<Result<string, HttpError>> GetStringResultAsync(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        Result<HttpResponseMessage, HttpError> sent = await SendCoreAsync(client, request, cancellationToken).ConfigureAwait(false);
        if (!sent.TryGetOk(out HttpResponseMessage? response))
        {
            return ExtractError<string>(sent);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return Result.Ok<string, HttpError>(body);
        }
    }

    /// <summary>Sends a GET request and deserializes the JSON body using an AOT-safe <see cref="JsonTypeInfo{T}"/>.</summary>
    public static async Task<Result<T, HttpError>> GetResultAsync<T>(
        this HttpClient client,
        string requestUri,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        return await SendAndReadJsonAsync(client, request, jsonTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a GET request and deserializes the JSON body into <typeparamref name="T"/>.</summary>
    [RequiresUnreferencedCode(JsonAotMessage)]
    [RequiresDynamicCode(JsonAotMessage)]
    public static async Task<Result<T, HttpError>> GetResultAsync<T>(
        this HttpClient client,
        string requestUri,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        return await SendAndReadJsonAsync<T>(client, request, jsonOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a JSON POST request and deserializes the response using AOT-safe <see cref="JsonTypeInfo{T}"/> metadata.</summary>
    public static async Task<Result<TResponse, HttpError>> PostResultAsync<TRequest, TResponse>(
        this HttpClient client,
        string requestUri,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);
        ArgumentNullException.ThrowIfNull(requestTypeInfo);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = JsonContent.Create(payload, requestTypeInfo),
        };
        return await SendAndReadJsonAsync(client, request, responseTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a JSON POST request and deserializes the response into <typeparamref name="TResponse"/>.</summary>
    [RequiresUnreferencedCode(JsonAotMessage)]
    [RequiresDynamicCode(JsonAotMessage)]
    public static async Task<Result<TResponse, HttpError>> PostResultAsync<TRequest, TResponse>(
        this HttpClient client,
        string requestUri,
        TRequest payload,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = JsonContent.Create(payload, options: jsonOptions),
        };
        return await SendAndReadJsonAsync<TResponse>(client, request, jsonOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a JSON PUT request and deserializes the response into <typeparamref name="TResponse"/>.</summary>
    [RequiresUnreferencedCode(JsonAotMessage)]
    [RequiresDynamicCode(JsonAotMessage)]
    public static async Task<Result<TResponse, HttpError>> PutResultAsync<TRequest, TResponse>(
        this HttpClient client,
        string requestUri,
        TRequest payload,
        JsonSerializerOptions? jsonOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);

        using var request = new HttpRequestMessage(HttpMethod.Put, requestUri)
        {
            Content = JsonContent.Create(payload, options: jsonOptions),
        };
        return await SendAndReadJsonAsync<TResponse>(client, request, jsonOptions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a DELETE request and returns the 2xx HTTP status code on success.</summary>
    public static async Task<Result<int, HttpError>> DeleteResultAsync(
        this HttpClient client,
        string requestUri,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestUri);

        using var request = new HttpRequestMessage(HttpMethod.Delete, requestUri);
        Result<HttpResponseMessage, HttpError> sent = await SendCoreAsync(client, request, cancellationToken).ConfigureAwait(false);
        if (!sent.TryGetOk(out HttpResponseMessage? response))
        {
            return ExtractError<int>(sent);
        }

        using (response)
        {
            return Result.Ok<int, HttpError>((int)response.StatusCode);
        }
    }

    private static async Task<Result<HttpResponseMessage, HttpError>> SendCoreAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                int code = (int)response.StatusCode;
                string reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                response.Dispose();
                return Result.Err<HttpResponseMessage, HttpError>(HttpError.HttpStatus(code, reason, body));
            }

            return Result.Ok<HttpResponseMessage, HttpError>(response);
        }
        catch (HttpRequestException ex)
        {
            return Result.Err<HttpResponseMessage, HttpError>(HttpError.NetworkError(ex.Message));
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result.Err<HttpResponseMessage, HttpError>(HttpError.Timeout(ex.Message));
        }
    }

    private static async Task<Result<T, HttpError>> SendAndReadJsonAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        Result<HttpResponseMessage, HttpError> sent = await SendCoreAsync(client, request, cancellationToken).ConfigureAwait(false);
        if (!sent.TryGetOk(out HttpResponseMessage? response))
        {
            return ExtractError<T>(sent);
        }

        using (response)
        {
            try
            {
                T? value = await response.Content.ReadFromJsonAsync(jsonTypeInfo, cancellationToken).ConfigureAwait(false);
                return value is not null
                    ? Result.Ok<T, HttpError>(value)
                    : Result.Err<T, HttpError>(HttpError.DeserializationError($"Response body deserialized to null for '{typeof(T).Name}'."));
            }
            catch (JsonException ex)
            {
                return Result.Err<T, HttpError>(HttpError.DeserializationError(ex.Message));
            }
        }
    }

    [RequiresUnreferencedCode(JsonAotMessage)]
    [RequiresDynamicCode(JsonAotMessage)]
    private static async Task<Result<T, HttpError>> SendAndReadJsonAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        JsonSerializerOptions? jsonOptions,
        CancellationToken cancellationToken)
    {
        Result<HttpResponseMessage, HttpError> sent = await SendCoreAsync(client, request, cancellationToken).ConfigureAwait(false);
        if (!sent.TryGetOk(out HttpResponseMessage? response))
        {
            return ExtractError<T>(sent);
        }

        using (response)
        {
            try
            {
                T? value = await response.Content.ReadFromJsonAsync<T>(jsonOptions, cancellationToken).ConfigureAwait(false);
                return value is not null
                    ? Result.Ok<T, HttpError>(value)
                    : Result.Err<T, HttpError>(HttpError.DeserializationError($"Response body deserialized to null for '{typeof(T).Name}'."));
            }
            catch (JsonException ex)
            {
                return Result.Err<T, HttpError>(HttpError.DeserializationError(ex.Message));
            }
        }
    }

    private static Result<T, HttpError> ExtractError<T>(Result<HttpResponseMessage, HttpError> failed)
    {
        return failed.TryGetErr(out HttpError err)
            ? Result.Err<T, HttpError>(err)
            : Result.Err<T, HttpError>(HttpError.NetworkError("Unknown HTTP error."));
    }
}
