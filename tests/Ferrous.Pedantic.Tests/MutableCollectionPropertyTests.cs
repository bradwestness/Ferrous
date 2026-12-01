using Ferrous.Testing;
using Xunit;

namespace Ferrous.Pedantic.Tests;

public sealed class MutableCollectionPropertyTests
{
    [Fact]
    public void FlagsMutableCollectionsOnRecordsAndImmutableTypes()
    {
        const string badRecord = """
            using System.Collections.Generic;

            public sealed record PlaylistDto(string Name, List<string> Tracks, Dictionary<string, int> Counts);
            """;

        CompileAssert.Fails(badRecord, FerrousDiagnostics.MutableCollectionProperty);

        const string badImmutable = """
            using Ferrous;

            [Immutable]
            public sealed class Snapshot
            {
                public int[] Values { get; } = [];
            }
            """;

        CompileAssert.Fails(badImmutable, FerrousDiagnostics.MutableCollectionProperty);
    }

    [Fact]
    public void AllowsImmutableAndReadOnlyCollectionsOnRecords()
    {
        const string goodRecord = """
            using System.Collections.Generic;
            using System.Collections.Immutable;

            public sealed record PlaylistDto(
                string Name,
                ImmutableArray<string> Tracks,
                IReadOnlyList<int> Ids,
                ImmutableDictionary<string, int> Counts);
            """;

        CompileAssert.Succeeds(goodRecord);
    }
}
