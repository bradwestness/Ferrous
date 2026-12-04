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
        return await SendAndReadAsync(
            client,
            request,
            static async (response, ct) => Result.Ok<string, HttpError>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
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
        return await SendAndReadAsync(
            client,
            request,
            static (response, _) => Task.FromResult(Result.Ok<int, HttpError>((int)response.StatusCode)),
            cancellationToken).ConfigureAwait(false);
    }

    private static Task<Result<T, HttpError>> SendAndReadJsonAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        return SendAndReadAsync(
            client,
            request,
            async (response, ct) =>
            {
                T? value = await response.Content.ReadFromJsonAsync(jsonTypeInfo, ct).ConfigureAwait(false);
                return UnwrapDeserialized(value);
            },
            cancellationToken);
    }

    [RequiresUnreferencedCode(JsonAotMessage)]
    [RequiresDynamicCode(JsonAotMessage)]
    private static Task<Result<T, HttpError>> SendAndReadJsonAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        JsonSerializerOptions? jsonOptions,
        CancellationToken cancellationToken)
    {
        return SendAndReadAsync(
            client,
            request,
            async (response, ct) =>
            {
                T? value = await response.Content.ReadFromJsonAsync<T>(jsonOptions, ct).ConfigureAwait(false);
                return UnwrapDeserialized(value);
            },
            cancellationToken);
    }

    private static async Task<Result<T, HttpError>> SendAndReadAsync<T>(
        HttpClient client,
        HttpRequestMessage request,
        Func<HttpResponseMessage, CancellationToken, Task<Result<T, HttpError>>> reader,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string body = await ReadErrorBodySafeAsync(response.Content, cancellationToken).ConfigureAwait(false);
                int code = (int)response.StatusCode;
                string reason = response.ReasonPhrase ?? response.StatusCode.ToString();
                return Result.Err<T, HttpError>(HttpError.HttpStatus(code, reason, body));
            }

            return await ReadSuccessBodyAsync(response, reader, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return Result.Err<T, HttpError>(HttpError.NetworkError(ex.Message));
        }
        catch (IOException ex)
        {
            return Result.Err<T, HttpError>(HttpError.NetworkError(ex.Message));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return Result.Err<T, HttpError>(HttpError.Timeout(ex.Message));
        }
        catch (JsonException ex)
        {
            return Result.Err<T, HttpError>(HttpError.DeserializationError(ex.Message));
        }
        catch (NotSupportedException ex)
        {
            return Result.Err<T, HttpError>(HttpError.DeserializationError(ex.Message));
        }
    }

    private static async Task<Result<T, HttpError>> ReadSuccessBodyAsync<T>(
        HttpResponseMessage response,
        Func<HttpResponseMessage, CancellationToken, Task<Result<T, HttpError>>> reader,
        CancellationToken cancellationToken)
    {
        try
        {
            return await reader(response, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            return Result.Err<T, HttpError>(HttpError.DeserializationError(ex.Message));
        }
    }

    private static async Task<string> ReadErrorBodySafeAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            return await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static Result<T, HttpError> UnwrapDeserialized<T>(T? value)
    {
        return value is not null
            ? Result.Ok<T, HttpError>(value)
            : Result.Err<T, HttpError>(HttpError.DeserializationError($"Response body deserialized to null for '{typeof(T).Name}'."));
    }
}
