#pragma warning disable FE0406 // JSON deserializer returns T?/TError? for generic payload types
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ferrous.Results;

/// <summary>
/// NativeAOT-compatible <see cref="JsonConverter{T}"/> for <see cref="Option{T}"/>.
/// Serializes <c>Some(v)</c> directly as <c>v</c> and <c>None</c> as JSON <c>null</c>.
/// </summary>
/// <typeparam name="T">The wrapped value type.</typeparam>
public sealed class OptionJsonConverter<T> : JsonConverter<Option<T>>
{
    private readonly JsonTypeInfo<T>? _typeInfo;

    /// <summary>
    /// Initializes a new converter using the <see cref="JsonSerializerOptions"/> passed at read/write time.
    /// </summary>
    public OptionJsonConverter()
    {
    }

    /// <summary>
    /// Initializes a new NativeAOT-safe converter using an explicit <see cref="JsonTypeInfo{T}"/>.
    /// </summary>
    /// <param name="typeInfo">The source-generated <see cref="JsonTypeInfo{T}"/> for <typeparamref name="T"/>.</param>
    public OptionJsonConverter(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _typeInfo = typeInfo;
    }

    /// <inheritdoc />
    public override bool HandleNull => true;

    /// <inheritdoc />
    public override Option<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return Option<T>.None;
        }

        JsonTypeInfo<T> info = _typeInfo ?? ResolveTypeInfo<T>(options);
        T? value = JsonSerializer.Deserialize(ref reader, info);
        return value is not null ? Option<T>.Some(value) : Option<T>.None;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Option<T> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (!value.TryGetValue(out T? inner))
        {
            writer.WriteNullValue();
            return;
        }

        JsonTypeInfo<T> info = _typeInfo ?? ResolveTypeInfo<T>(options);
        JsonSerializer.Serialize(writer, inner, info);
    }

    private static JsonTypeInfo<TValue> ResolveTypeInfo<TValue>(JsonSerializerOptions options) =>
#if NET11_0_OR_GREATER
        options.GetTypeInfo<TValue>();
#else
        (JsonTypeInfo<TValue>)options.GetTypeInfo(typeof(TValue));
#endif
}

/// <summary>
/// NativeAOT-compatible <see cref="JsonConverter{T}"/> for <see cref="Result{T, TError}"/>.
/// Serializes <c>Ok(v)</c> as <c>{"ok":v}</c> and <c>Err(e)</c> as <c>{"err":e}</c> (Rust <c>serde</c> externally tagged format).
/// </summary>
/// <typeparam name="T">The success value type.</typeparam>
/// <typeparam name="TError">The error value type.</typeparam>
public sealed class ResultJsonConverter<T, TError> : JsonConverter<Result<T, TError>>
{
    private readonly JsonTypeInfo<T>? _okTypeInfo;
    private readonly JsonTypeInfo<TError>? _errTypeInfo;

    /// <summary>
    /// Initializes a new converter using the <see cref="JsonSerializerOptions"/> passed at read/write time.
    /// </summary>
    public ResultJsonConverter()
    {
    }

    /// <summary>
    /// Initializes a new NativeAOT-safe converter using explicit <see cref="JsonTypeInfo{T}"/> metadata.
    /// </summary>
    public ResultJsonConverter(JsonTypeInfo<T> okTypeInfo, JsonTypeInfo<TError> errTypeInfo)
    {
        ArgumentNullException.ThrowIfNull(okTypeInfo);
        ArgumentNullException.ThrowIfNull(errTypeInfo);
        _okTypeInfo = okTypeInfo;
        _errTypeInfo = errTypeInfo;
    }

    /// <inheritdoc />
    [SuppressMessage("Usage", FerrousDiagnostics.ThrowInNoThrow, Justification = "JsonConverter.Read must throw JsonException on malformed JSON per System.Text.Json contract.")]
    public override Result<T, TError> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected start of JSON object for Result<T, TError>.");
        }

        if (!reader.Read() || reader.TokenType != JsonTokenType.PropertyName)
        {
            throw new JsonException("Expected 'ok' or 'err' property for Result<T, TError>.");
        }

        string? propName = reader.GetString();
        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON while reading Result<T, TError>.");
        }

        Result<T, TError> result;
        if (string.Equals(propName, "ok", StringComparison.OrdinalIgnoreCase))
        {
            JsonTypeInfo<T> okInfo = _okTypeInfo ?? ResolveTypeInfo<T>(options);
            T value = JsonSerializer.Deserialize(ref reader, okInfo)!;
            result = Result<T, TError>.Ok(value);
        }
        else if (string.Equals(propName, "err", StringComparison.OrdinalIgnoreCase))
        {
            JsonTypeInfo<TError> errInfo = _errTypeInfo ?? ResolveTypeInfo<TError>(options);
            TError error = JsonSerializer.Deserialize(ref reader, errInfo)!;
            result = Result<T, TError>.Err(error);
        }
        else
        {
            throw new JsonException($"Unexpected property '{propName}' for Result<T, TError>. Expected 'ok' or 'err'.");
        }

        if (!reader.Read() || reader.TokenType != JsonTokenType.EndObject)
        {
            throw new JsonException("Expected end of JSON object for Result<T, TError>.");
        }

        return result;
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, Result<T, TError> value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);

        writer.WriteStartObject();
        if (value.TryGetOk(out T? okValue))
        {
            writer.WritePropertyName("ok");
            JsonTypeInfo<T> okInfo = _okTypeInfo ?? ResolveTypeInfo<T>(options);
            JsonSerializer.Serialize(writer, okValue, okInfo);
        }
        else if (value.TryGetErr(out TError? errValue))
        {
            writer.WritePropertyName("err");
            JsonTypeInfo<TError> errInfo = _errTypeInfo ?? ResolveTypeInfo<TError>(options);
            JsonSerializer.Serialize(writer, errValue, errInfo);
        }
        else
        {
            throw new InvalidOperationException("Cannot serialize an uninitialized Result<T, TError>.");
        }

        writer.WriteEndObject();
    }

    private static JsonTypeInfo<TValue> ResolveTypeInfo<TValue>(JsonSerializerOptions options) =>
#if NET11_0_OR_GREATER
        options.GetTypeInfo<TValue>();
#else
        (JsonTypeInfo<TValue>)options.GetTypeInfo(typeof(TValue));
#endif
}
