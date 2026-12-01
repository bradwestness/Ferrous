using Ferrous;
using Ferrous.Results;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Unions.Tests;

[TypedBuilder]
public partial record HttpRequestConfig(string Url, int TimeoutMs, bool Retry = true);

[TypedBuilder]
public partial class ConnectionOptions
{
    public required string Host { get; init; }

    public required int Port { get; init; }

    public bool UseTls { get; set; } = true;
}

[TryFromEnum]
public enum OrderStatus : byte
{
    Pending = 0,
    Paid = 1,
    Shipped = 2,
}

public sealed class V300DeriveGeneratorsTests
{
    [Fact]
    public void TypedBuilder_RecordWithConstructor_BuildsWithRequiredAndOptionalFields()
    {
        HttpRequestConfig defaultRetry = HttpRequestConfig.CreateBuilder()
            .WithUrl("https://ferrous.westness.cc")
            .WithTimeoutMs(5000)
            .Build();

        Assert.Equal("https://ferrous.westness.cc", defaultRetry.Url);
        Assert.Equal(5000, defaultRetry.TimeoutMs);
        Assert.True(defaultRetry.Retry);

        HttpRequestConfig noRetry = HttpRequestConfig.CreateBuilder()
            .WithUrl("https://ferrous.westness.cc")
            .WithTimeoutMs(1000)
            .WithRetry(false)
            .Build();

        Assert.False(noRetry.Retry);
    }

    [Fact]
    public void TypedBuilder_ClassWithRequiredProperties_BuildsCorrectly()
    {
        ConnectionOptions opts = ConnectionOptions.CreateBuilder()
            .WithHost("db.internal")
            .WithPort(5432)
            .WithUseTls(false)
            .Build();

        Assert.Equal("db.internal", opts.Host);
        Assert.Equal(5432, opts.Port);
        Assert.False(opts.UseTls);
    }

    [Fact]
    public void TypedBuilder_IncompleteChain_FailsToCompile_AndInvalidDeclarationReportsFE0102()
    {
        const string incomplete = """
            using Ferrous;
            [TypedBuilder]
            public partial record User(string Name, string Email);
            public static class Demo
            {
                public static User Bad() => User.CreateBuilder().WithName("Ada").Build();
            }
            """;

        CompileAssert.Fails(incomplete, "CS1061");

        const string nonPartial = """
            using Ferrous;
            [TypedBuilder]
            public record NotPartial(string Name);
            """;

        CompileAssert.Fails(nonPartial, FerrousDiagnostics.InvalidTypedBuilder);
    }

    [Fact]
    public void TryFromEnum_GeneratesZeroAllocIsDefinedAndResultTryFrom()
    {
        Assert.True(OrderStatusTryFrom.IsDefined(0));
        Assert.True(OrderStatusTryFrom.IsDefined(2));
        Assert.False(OrderStatusTryFrom.IsDefined(99));

        Assert.True(OrderStatusTryFrom.TryFrom(1, out OrderStatus status));
        Assert.Equal(OrderStatus.Paid, status);
        Assert.False(OrderStatusTryFrom.TryFrom(42, out _));

        Result<OrderStatus, byte> ok = OrderStatusTryFrom.TryFrom(2);
        Assert.True(ok.IsOk);
        Assert.Equal(OrderStatus.Shipped, ok.Unwrap());

        Result<OrderStatus, byte> err = OrderStatusTryFrom.TryFrom(99);
        Assert.True(err.IsErr);
        Assert.Equal((byte)99, err.UnwrapErr());
    }

    [Fact]
    public void TryFromEnum_FlagsEnum_ReportsFE0103()
    {
        const string bad = """
            using System;
            using Ferrous;
            [Flags]
            [TryFromEnum]
            public enum Perms { None = 0, Read = 1, Write = 2 }
            """;

        CompileAssert.Fails(bad, FerrousDiagnostics.InvalidTryFromEnum);
    }

    [Fact]
    public void TypedBuilder_And_TryFromEnum_InProcessCompileAssert_CoversAllGeneratorBranches()
    {
        const string validSources = """
            using Ferrous;
            using Ferrous.Results;

            namespace InProcDemo
            {
                [TypedBuilder]
                public partial record RecordCfg(string Name, int Count, string Tag = "v1", char Prefix = 'a', bool Enabled = true, int Limit = 10);

                [TypedBuilder]
                public partial class PropCfg
                {
                    public required string Host { get; init; }
                    public int Port { get; set; } = 80;
                }

                [TypedBuilder]
                public partial struct StructCfg
                {
                    public required int Id { get; init; }
                }

                [TypedBuilder]
                public partial record struct RecordStructCfg(int X);

                [TryFromEnum]
                public enum Color : byte { Red = 1, Green = 2, Blue = 3 }

                [TryFromEnum]
                internal enum InternalMode { Off = 0, On = 1 }

                public static class Usage
                {
                    public static void Run()
                    {
                        _ = RecordCfg.CreateBuilder().WithName("a").WithCount(1).WithTag("b").WithPrefix('z').WithEnabled(false).WithLimit(5).Build();
                        _ = PropCfg.CreateBuilder().WithHost("localhost").WithPort(443).Build();
                        _ = StructCfg.CreateBuilder().WithId(7).Build();
                        _ = RecordStructCfg.CreateBuilder().WithX(3).Build();
                        _ = ColorTryFrom.IsDefined(1);
                        _ = ColorTryFrom.TryFrom(2, out _);
                        _ = ColorTryFrom.TryFrom(3);
                        _ = InternalModeTryFrom.IsDefined(0);
                    }
                }
            }
            """;

        CompileAssert.Succeeds(validSources);

        CompileAssert.Fails("""
            using Ferrous;
            [TypedBuilder]
            public abstract partial class AbstractBad { public required int X { get; init; } }
            """, "FE0102");

        CompileAssert.Fails("""
            using Ferrous;
            [TypedBuilder]
            public partial class EmptyBad { }
            """, "FE0102");
    }
}
