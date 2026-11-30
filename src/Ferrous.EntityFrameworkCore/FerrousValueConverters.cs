using System.Numerics;
using Ferrous.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Ferrous.EntityFrameworkCore;

/// <summary>
/// EF Core <see cref="ValueConverter{TModel, TProvider}"/> that persists <see cref="NonEmptyString"/>
/// as a database <see cref="string"/> column and re-validates on materialization.
/// </summary>
public sealed class NonEmptyStringConverter : ValueConverter<NonEmptyString, string>
{
    /// <summary>Initializes a new <see cref="NonEmptyStringConverter"/>.</summary>
    public NonEmptyStringConverter()
        : base(
            value => value.Value,
            raw => FromProvider(raw))
    {
    }

    private static NonEmptyString FromProvider(string raw)
    {
        return NonEmptyString.TryCreate(raw).Match(
            some => some,
            () => throw new InvalidOperationException(
                "Database column mapped to NonEmptyString contained a null, empty, or whitespace value."));
    }
}

/// <summary>
/// EF Core <see cref="ValueConverter{TModel, TProvider}"/> that persists <see cref="NonZero{T}"/>
/// as its underlying numeric column and re-validates on materialization.
/// </summary>
/// <typeparam name="T">The underlying numeric value type.</typeparam>
public sealed class NonZeroConverter<T> : ValueConverter<NonZero<T>, T>
    where T : struct, INumberBase<T>, IComparable<T>
{
    /// <summary>Initializes a new <see cref="NonZeroConverter{T}"/>.</summary>
    public NonZeroConverter()
        : base(
            value => value.Value,
            raw => FromProvider(raw))
    {
    }

    private static NonZero<T> FromProvider(T raw)
    {
        return NonZero<T>.TryCreate(raw).Match(
            some => some,
            () => throw new InvalidOperationException(
                $"Database column mapped to NonZero<{typeof(T).Name}> contained zero."));
    }
}

/// <summary>
/// Reflection-free EF Core <see cref="ValueConverter{TModel, TProvider}"/> for Ferrous
/// <c>[Newtype]</c> wrapper structs.
/// </summary>
/// <typeparam name="TNewtype">The strongly-typed newtype wrapper.</typeparam>
/// <typeparam name="TUnderlying">The underlying primitive database column type.</typeparam>
public sealed class NewtypeValueConverter<TNewtype, TUnderlying> : ValueConverter<TNewtype, TUnderlying>
{
    /// <summary>
    /// Initializes a new <see cref="NewtypeValueConverter{TNewtype, TUnderlying}"/> using explicit
    /// conversion delegates (typically <c>id =&gt; id.Value</c> and <c>raw =&gt; new MyId(raw)</c>).
    /// </summary>
    public NewtypeValueConverter(
        Func<TNewtype, TUnderlying> toProvider,
        Func<TUnderlying, TNewtype> fromProvider)
        : base(
            value => toProvider(value),
            raw => fromProvider(raw))
    {
        ArgumentNullException.ThrowIfNull(toProvider);
        ArgumentNullException.ThrowIfNull(fromProvider);
    }
}

/// <summary>
/// Extension methods for registering Ferrous value converters in EF Core <see cref="DbContext"/> models.
/// </summary>
public static class FerrousModelConfigurationExtensions
{
    /// <summary>
    /// Registers default EF Core model conventions for <see cref="NonEmptyString"/> and
    /// <see cref="NonZero{T}"/> across common numeric types (<see cref="int"/>, <see cref="long"/>,
    /// <see cref="short"/>, <see cref="byte"/>, <see cref="uint"/>, <see cref="ulong"/>,
    /// <see cref="decimal"/>, <see cref="double"/>, and <see cref="float"/>).
    /// Call from <see cref="DbContext.ConfigureConventions(ModelConfigurationBuilder)"/>.
    /// </summary>
    public static ModelConfigurationBuilder UseFerrousConventions(this ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        configurationBuilder.Properties<NonEmptyString>().HaveConversion<NonEmptyStringConverter>();
        configurationBuilder.Properties<NonZero<int>>().HaveConversion<NonZeroConverter<int>>();
        configurationBuilder.Properties<NonZero<long>>().HaveConversion<NonZeroConverter<long>>();
        configurationBuilder.Properties<NonZero<short>>().HaveConversion<NonZeroConverter<short>>();
        configurationBuilder.Properties<NonZero<byte>>().HaveConversion<NonZeroConverter<byte>>();
        configurationBuilder.Properties<NonZero<uint>>().HaveConversion<NonZeroConverter<uint>>();
        configurationBuilder.Properties<NonZero<ulong>>().HaveConversion<NonZeroConverter<ulong>>();
        configurationBuilder.Properties<NonZero<decimal>>().HaveConversion<NonZeroConverter<decimal>>();
        configurationBuilder.Properties<NonZero<double>>().HaveConversion<NonZeroConverter<double>>();
        configurationBuilder.Properties<NonZero<float>>().HaveConversion<NonZeroConverter<float>>();

        return configurationBuilder;
    }

    /// <summary>
    /// Configures a property of a <c>[Newtype]</c> struct to persist as its underlying column type
    /// using <see cref="NewtypeValueConverter{TNewtype, TUnderlying}"/>.
    /// </summary>
    public static PropertyBuilder<TNewtype> HasNewtypeConversion<TNewtype, TUnderlying>(
        this PropertyBuilder<TNewtype> propertyBuilder,
        Func<TNewtype, TUnderlying> toProvider,
        Func<TUnderlying, TNewtype> fromProvider)
    {
        ArgumentNullException.ThrowIfNull(propertyBuilder);
        ArgumentNullException.ThrowIfNull(toProvider);
        ArgumentNullException.ThrowIfNull(fromProvider);

        return propertyBuilder.HasConversion(new NewtypeValueConverter<TNewtype, TUnderlying>(toProvider, fromProvider));
    }
}
