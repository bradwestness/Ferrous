using System.Collections.Immutable;
using Ferrous.Annotations;
using Ferrous.Concurrency.Analyzers;
using Ferrous.Ownership;
using Ferrous.Pedantic;
using Ferrous.States;
using Ferrous.Unions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ferrous.Testing;

internal static class FerrousAnalyzerRegistry
{
    public static ImmutableArray<IIncrementalGenerator> CreateGenerators()
    {
        return
        [
            new DiscriminatedUnionGenerator(),
            new NewtypeGenerator(),
            new InstrumentGenerator(),
            new TypedBuilderGenerator(),
            new EnumTryFromGenerator(),
            new InlineVecGenerator(),
        ];
    }

    public static ImmutableArray<DiagnosticAnalyzer> CreateAnalyzers()
    {
        return
        [
            .. CreateCoreAnalyzers(),
            .. CreatePedanticAnalyzers(),
            .. CreateConcurrencyAnalyzers(),
        ];
    }

    private static DiagnosticAnalyzer[] CreateCoreAnalyzers()
    {
        return
        [
            new MustUseAnalyzer(),
            new OwnershipAnalyzer(),
            new BorrowAnalyzer(),
            new CollectionMutationAnalyzer(),
            new GuardStructCopyAnalyzer(),
            new TypestateAnalyzer(),
        ];
    }

    private static DiagnosticAnalyzer[] CreatePedanticAnalyzers()
    {
        return
        [
            new PedanticAnalyzer(),
            new PedanticSafetyAnalyzer(),
            new ImmutabilityAnalyzer(),
            new ResourceLeakAnalyzer(),
            new IndexingSafetyAnalyzer(),
            new InterproceduralContractAnalyzer(),
            new ClippyParityAnalyzer(),
            new MutableCollectionPropertyAnalyzer(),
            new UncheckedEnumCastAnalyzer(),
            new MemorySafetyAnalyzer(),
            new DivisionSafetyAnalyzer(),
            new EqualityAndHashAnalyzer(),
            new OwnedDisposableFieldAnalyzer(),
            new WildcardMatchArmAnalyzer(),
            new UnconditionalRecursionAnalyzer(),
            new MemoryPoolSafetyAnalyzer(),
            new ArrayPoolSafetyAnalyzer(),
            new ReadOnlyMemorySafetyAnalyzer(),
            new InlineArraySafetyAnalyzer(),
            new UnmanagedMemorySafetyAnalyzer(),
            new FormatStringSafetyAnalyzer(),
            new CultureInvarianceAnalyzer(),
            new TimeDisciplineAnalyzer(),
            new AotJsonSerializationAnalyzer(),
        ];
    }

    private static DiagnosticAnalyzer[] CreateConcurrencyAnalyzers()
    {
        return
        [
            new ConcurrencyAnalyzer(),
            new LockAcrossAwaitAnalyzer(),
            new DetachedTaskAnalyzer(),
            new DisposedBeforeAwaitAnalyzer(),
            new LockOrderDeadlockAnalyzer(),
            new CancellationPropagationAnalyzer(),
            new ValueTaskSafetyAnalyzer(),
            new UncancellableAsyncLoopAnalyzer(),
        ];
    }
}
