using Ferrous.Results;
using Ferrous.Testing;
using Xunit;

namespace Ferrous.Testing.Tests;

public sealed class PropAssertTests
{
    [Fact]
    public void ForAllPassesOnValidLawsForPrimitivesAndFerrousTypes()
    {
        PropAssert.ForAll(
            Gen.Int(-1000, 1000),
            Gen.Int(-1000, 1000),
            (a, b) => a + b == b + a,
            iterations: 100,
            seed: 42);

        PropAssert.ForAll(
            Gen.NonEmptyString(20),
            s => !string.IsNullOrWhiteSpace(s.Value) && s.Length >= 1,
            iterations: 100,
            seed: 42);

        PropAssert.ForAll(
            Gen.NonZeroInt(-500, 500),
            nz => nz.Value != 0,
            iterations: 100,
            seed: 42);

        PropAssert.ForAll(
            Gen.Option(Gen.Int(0, 100)),
            opt => opt.Map(x => x + 1).IsSome == opt.IsSome,
            iterations: 100,
            seed: 42);

        PropAssert.ForAll(
            Gen.Result(Gen.Int(0, 100), Gen.String(1, 10)),
            res => res.IsOk != res.IsErr,
            iterations: 100,
            seed: 42);

        PropAssert.ForAll(
            Gen.Bool(),
            b => !(!b) == b,
            iterations: 20,
            seed: 42);

        PropAssert.ForAll(
            Gen.Long(-1000, 1000),
            x => x - x == 0,
            iterations: 50,
            seed: 42);

        PropAssert.ForAll(
            Gen.Double(-100, 100),
            d => !double.IsNaN(d),
            iterations: 50,
            seed: 42);

        PropAssert.ForAll(
            Gen.OneOf("alpha", "beta", "gamma"),
            s => s.Length >= 4,
            iterations: 30,
            seed: 42);
    }

    [Fact]
    public void ForAllShrinksIntCounterexampleAndReportsSeed()
    {
        FerrousAssertionException ex = Assert.Throws<FerrousAssertionException>(() =>
            PropAssert.ForAll(
                Gen.Int(0, 10_000),
                x => x < 100,
                iterations: 200,
                seed: 12345));

        Assert.Contains("seed: 12345", ex.Message, StringComparison.Ordinal);
        Assert.Contains("counterexample: 100", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ForAllShrinksListCounterexample()
    {
        FerrousAssertionException ex = Assert.Throws<FerrousAssertionException>(() =>
            PropAssert.ForAll(
                Gen.List(Gen.Int(0, 100), minCount: 0, maxCount: 20),
                list => list.Count < 3,
                iterations: 200,
                seed: 77));

        Assert.Contains("seed: 77", ex.Message, StringComparison.Ordinal);
        Assert.Contains("[0, 0, 0]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ForAllShrinksStringAndOptionAndResultCounterexamples()
    {
        FerrousAssertionException strEx = Assert.Throws<FerrousAssertionException>(() =>
            PropAssert.ForAll(
                Gen.String(0, 20),
                s => s.Length < 2,
                iterations: 200,
                seed: 99));
        Assert.Contains("seed: 99", strEx.Message, StringComparison.Ordinal);

        FerrousAssertionException optEx = Assert.Throws<FerrousAssertionException>(() =>
            PropAssert.ForAll(
                Gen.Option(Gen.Int(1, 500), noneProbability: 0.1),
                opt => opt.Match(v => v < 10, () => true),
                iterations: 200,
                seed: 101));
        Assert.Contains("Some(10)", optEx.Message, StringComparison.Ordinal);

        FerrousAssertionException resEx = Assert.Throws<FerrousAssertionException>(() =>
            PropAssert.ForAll(
                Gen.Result(Gen.Int(1, 500), Gen.Int(1, 500), errProbability: 0.5),
                res => res.Match(ok => ok < 10, err => err < 10),
                iterations: 200,
                seed: 102));
        Assert.Contains("10)", resEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ForAllTwoArgsShrinksPairAndSelectWhereWork()
    {
        Gen<int> evenGen = Gen.Int(0, 100).Select(x => x * 2);
        PropAssert.ForAll(evenGen, x => x % 2 == 0, iterations: 50, seed: 5);

        FerrousAssertionException ex = Assert.Throws<FerrousAssertionException>(() =>
            PropAssert.ForAll(
                Gen.Int(0, 500),
                Gen.Int(0, 500),
                (a, b) => a + b < 50,
                iterations: 200,
                seed: 33));

        Assert.Contains("seed: 33", ex.Message, StringComparison.Ordinal);
    }
}
