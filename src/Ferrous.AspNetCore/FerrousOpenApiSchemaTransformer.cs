using System.Reflection;
using Ferrous.Results;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Ferrous.AspNetCore;

/// <summary>
/// OpenAPI schema transformer that unwraps Ferrous refined types (<see cref="NonEmptyString"/>,
/// <see cref="NonZero{T}"/>) and <c>[Newtype(typeof(T))]</c> structs into their underlying primitive
/// OpenAPI schemas instead of wrapper objects.
/// </summary>
public sealed class FerrousOpenApiSchemaTransformer : IOpenApiSchemaTransformer
{
    /// <inheritdoc />
    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(context);

        Type clrType = context.JsonTypeInfo.Type;

        if (clrType == typeof(NonEmptyString))
        {
            ApplyPrimitiveSchema(schema, typeof(string));
            schema.MinLength = 1;
            return Task.CompletedTask;
        }

        if (clrType.IsGenericType && clrType.GetGenericTypeDefinition() == typeof(NonZero<>))
        {
            ApplyPrimitiveSchema(schema, clrType.GetGenericArguments()[0]);
            schema.Description ??= "Non-zero numeric value.";
            return Task.CompletedTask;
        }

        if (clrType.GetCustomAttribute<NewtypeAttribute>() is { } newtypeAttr)
        {
            ApplyPrimitiveSchema(schema, newtypeAttr.UnderlyingType);
            return Task.CompletedTask;
        }

        if (clrType.GetCustomAttribute<DiscriminatedUnionAttribute>() is not null)
        {
            schema.Description ??= $"Ferrous discriminated union ({clrType.Name}).";
        }

        return Task.CompletedTask;
    }

    private static void ApplyPrimitiveSchema(OpenApiSchema schema, Type underlyingType)
    {
        schema.Properties?.Clear();
        schema.Required?.Clear();
        schema.AdditionalPropertiesAllowed = true;

        if (underlyingType == typeof(string))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = null;
        }
        else if (underlyingType == typeof(Guid))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = "uuid";
        }
        else if (underlyingType == typeof(int) || underlyingType == typeof(short) || underlyingType == typeof(byte) || underlyingType == typeof(uint))
        {
            schema.Type = JsonSchemaType.Integer;
            schema.Format = "int32";
        }
        else if (underlyingType == typeof(long) || underlyingType == typeof(ulong))
        {
            schema.Type = JsonSchemaType.Integer;
            schema.Format = "int64";
        }
        else if (underlyingType == typeof(float))
        {
            schema.Type = JsonSchemaType.Number;
            schema.Format = "float";
        }
        else if (underlyingType == typeof(double) || underlyingType == typeof(decimal))
        {
            schema.Type = JsonSchemaType.Number;
            schema.Format = "double";
        }
        else if (underlyingType == typeof(bool))
        {
            schema.Type = JsonSchemaType.Boolean;
            schema.Format = null;
        }
        else
        {
            schema.Type = JsonSchemaType.String;
        }
    }
}

/// <summary>
/// Extension methods for registering Ferrous OpenAPI schema transformations on <see cref="OpenApiOptions"/>.
/// </summary>
public static class FerrousOpenApiExtensions
{
    /// <summary>
    /// Registers <see cref="FerrousOpenApiSchemaTransformer"/> so <c>[Newtype]</c>,
    /// <see cref="NonEmptyString"/>, <see cref="NonZero{T}"/>, and <c>[DiscriminatedUnion]</c>
    /// types emit clean OpenAPI schemas.
    /// </summary>
    public static OpenApiOptions AddFerrousOpenApi(this OpenApiOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AddSchemaTransformer<FerrousOpenApiSchemaTransformer>();
    }
}
