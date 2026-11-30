using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Ferrous.EntityFrameworkCore;

/// <summary>
/// Parameterless EF Core <see cref="ValueConverter{TModel, TProvider}"/> used by
/// <see cref="FerrousNewtypeConventionExtensions.UseFerrousNewtypes(ModelConfigurationBuilder, Assembly[])"/>
/// to automatically map <c>[Newtype(typeof(TUnderlying))]</c> structs to their underlying column type.
/// </summary>
/// <typeparam name="TNewtype">The <c>[Newtype]</c> wrapper struct.</typeparam>
/// <typeparam name="TUnderlying">The underlying primitive type.</typeparam>
[RequiresDynamicCode("Builds expression trees to bind [Newtype] Value property and constructor.")]
[RequiresUnreferencedCode("Reflects on [Newtype] Value property and constructor.")]
public sealed class AutoNewtypeValueConverter<TNewtype, TUnderlying> : ValueConverter<TNewtype, TUnderlying>
{
    /// <summary>Initializes a new <see cref="AutoNewtypeValueConverter{TNewtype, TUnderlying}"/>.</summary>
    public AutoNewtypeValueConverter()
        : base(BuildToProviderExpression(), BuildFromProviderExpression())
    {
    }

    private static Expression<Func<TNewtype, TUnderlying>> BuildToProviderExpression()
    {
        ParameterExpression param = Expression.Parameter(typeof(TNewtype), "value");
        PropertyInfo prop = typeof(TNewtype).GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Type '{typeof(TNewtype).Name}' does not expose a public 'Value' property.");
        return Expression.Lambda<Func<TNewtype, TUnderlying>>(Expression.Property(param, prop), param);
    }

    private static Expression<Func<TUnderlying, TNewtype>> BuildFromProviderExpression()
    {
        ParameterExpression param = Expression.Parameter(typeof(TUnderlying), "raw");
        ConstructorInfo ctor = typeof(TNewtype).GetConstructor([typeof(TUnderlying)])
            ?? throw new InvalidOperationException(
                $"Type '{typeof(TNewtype).Name}' does not expose a public constructor accepting '{typeof(TUnderlying).Name}'.");
        return Expression.Lambda<Func<TUnderlying, TNewtype>>(Expression.New(ctor, param), param);
    }
}

/// <summary>
/// Convention extensions for zero-boilerplate <c>[Newtype]</c> discovery in EF Core <see cref="DbContext"/> models.
/// </summary>
public static class FerrousNewtypeConventionExtensions
{
    /// <summary>
    /// Scans <paramref name="assemblies"/> for structs annotated with <see cref="NewtypeAttribute"/>
    /// and registers EF Core value converters for all of them automatically.
    /// Call from <see cref="DbContext.ConfigureConventions(ModelConfigurationBuilder)"/>.
    /// </summary>
    [RequiresDynamicCode("Constructs closed generic AutoNewtypeValueConverter<,> types at model-building time.")]
    [RequiresUnreferencedCode("Scans assemblies for [Newtype]-annotated structs.")]
    public static ModelConfigurationBuilder UseFerrousNewtypes(
        this ModelConfigurationBuilder configurationBuilder,
        params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        ArgumentNullException.ThrowIfNull(assemblies);

        foreach (Assembly assembly in assemblies)
        {
            foreach (Type type in assembly.GetTypes())
            {
                if (!type.IsValueType || type.IsGenericTypeDefinition)
                {
                    continue;
                }

                if (type.GetCustomAttribute<NewtypeAttribute>() is not { } attr)
                {
                    continue;
                }

                if (type.GetConstructor([attr.UnderlyingType]) is null)
                {
                    continue;
                }

                Type converterType = typeof(AutoNewtypeValueConverter<,>).MakeGenericType(type, attr.UnderlyingType);
                configurationBuilder.Properties(type).HaveConversion(converterType);
            }
        }

        return configurationBuilder;
    }

    /// <summary>
    /// Scans the assembly containing <typeparamref name="TAssemblyMarker"/> for <c>[Newtype]</c> structs
    /// and registers EF Core value converters for all of them automatically.
    /// </summary>
    [RequiresDynamicCode("Constructs closed generic AutoNewtypeValueConverter<,> types at model-building time.")]
    [RequiresUnreferencedCode("Scans assemblies for [Newtype]-annotated structs.")]
    public static ModelConfigurationBuilder UseFerrousNewtypes<TAssemblyMarker>(
        this ModelConfigurationBuilder configurationBuilder)
    {
        return configurationBuilder.UseFerrousNewtypes(typeof(TAssemblyMarker).Assembly);
    }
}
