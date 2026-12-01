using Ferrous;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Unions.Tests;

[InlineVec(4)]
public partial struct SmallVec4<T>
{
}

[InlineVec(4, typeof(int))]
public partial struct IntVec4
{
}

public sealed class InlineVecGeneratorTests
{
    [Fact]
    public void GenericInlineVec_PushPopRangeClear_AndZeroAlloc()
    {
        // Warm up JIT
        _ = RunInlineVec();

        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = RunInlineVec();
        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(10, sum);
        Assert.Equal(0, after - before);

        // Reference type behavior
        var strings = default(SmallVec4<string>);
        Assert.True(strings.IsEmpty);
        Assert.False(strings.IsFull);
        Assert.Equal(4, strings.Capacity);
        Assert.Equal(4, strings.RemainingCapacity);
        Assert.Empty(strings.ToArray());

        Assert.True(strings.TryPush("a"));
        Assert.True(strings.TryPushRange(["b", "c"]));
        Assert.False(strings.TryPushRange(["d", "e"])); // atomic reject
        Assert.True(strings.TryPush("d"));
        Assert.True(strings.IsFull);
        Assert.False(strings.TryPush("overflow"));

        strings[1] = "B";
        Assert.Equal(["a", "B", "c", "d"], strings.ToArray());

        Assert.True(strings.TryPop(out string? last));
        Assert.Equal("d", last);
        Assert.Equal(3, strings.Count);

        strings.Clear();
        Assert.True(strings.IsEmpty);
        Assert.False(strings.TryPop(out _));

        static int RunInlineVec()
        {
            var vec = default(SmallVec4<int>);
            vec.TryPush(1);
            vec.TryPush(2);
            vec.TryPush(3);
            vec.TryPush(4);

            int total = 0;
            foreach (int item in vec.AsReadOnlySpan())
            {
                total += item;
            }

            return total;
        }
    }

    [Fact]
    public void ConcreteInlineVec_WorksWithExplicitElementType()
    {
        var vec = default(IntVec4);
        Assert.Equal(IntVec4.MaxCapacity, vec.Capacity);
        Assert.True(vec.TryPush(10));
        Assert.True(vec.TryPush(20));
        Assert.Equal([10, 20], vec.ToArray());
        Assert.Equal(20, vec[1]);
    }

    [Fact]
    public void ValidInlineVecDeclarations_GenerateCleanlyUnderCompileAssert()
    {
        const string valid = """
            using Ferrous;

            [InlineVec(4)]
            internal partial struct GlobalVec<T> { }

            namespace Demo
            {
                [InlineVec(8)]
                public partial struct GenericVec<T> { }

                [InlineVec(4, typeof(int))]
                public partial struct ConcreteVec { }

                public static class Usage
                {
                    public static int Run()
                    {
                        var v = default(ConcreteVec);
                        v.TryPush(42);
                        return v.Count;
                    }
                }
            }
            """;

        CompileAssert.Succeeds(valid);
    }

    [Fact]
    public void InvalidInlineVecDeclarations_ReportFE0104()
    {
        const string nonPartial = """
            using Ferrous;
            [InlineVec(4)]
            public struct Bad<T> { }
            """;
        CompileAssert.Fails(nonPartial, FerrousDiagnostics.InvalidInlineVec);

        const string readonlyStruct = """
            using Ferrous;
            [InlineVec(4)]
            public readonly partial struct Bad<T> { }
            """;
        CompileAssert.Fails(readonlyStruct, FerrousDiagnostics.InvalidInlineVec);

        const string zeroCapacity = """
            using Ferrous;
            [InlineVec(0)]
            public partial struct Bad<T> { }
            """;
        CompileAssert.Fails(zeroCapacity, FerrousDiagnostics.InvalidInlineVec);

        const string nonGenericMissingType = """
            using Ferrous;
            [InlineVec(4)]
            public partial struct Bad { }
            """;
        CompileAssert.Fails(nonGenericMissingType, FerrousDiagnostics.InvalidInlineVec);

        const string twoTypeParams = """
            using Ferrous;
            [InlineVec(4)]
            public partial struct Bad<T, U> { }
            """;
        CompileAssert.Fails(twoTypeParams, FerrousDiagnostics.InvalidInlineVec);
    }
}
