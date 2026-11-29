using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using Ferrous;
using Ferrous.Guard;
using Ferrous.Results;

BenchmarkSwitcher.FromAssembly(typeof(FerrousBenchmarks).Assembly).Run(args);

[DiscriminatedUnion]
public readonly partial struct BenchShape
{
    public static partial BenchShape Circle(double radius);
    public static partial BenchShape Rect(double width, double height);
    public static partial BenchShape Point();
}

[MemoryDiagnoser]
public class FerrousBenchmarks
{
    private readonly Counter _counter = new();
    private readonly BenchShape _circle = BenchShape.Circle(3.0);
    private readonly object _boxedCircle = new BoxedCircle(3.0);
    private readonly string _invalidPort = "not-a-port";

    [Benchmark]
    public int ScopeGuard_ZeroAllocStateful()
    {
        using ScopeGuard<Counter> guard = ScopeGuard.Defer(_counter, static c => c.Value++);
        return _counter.Value;
    }

    [Benchmark]
    public int ScopeGuard_HeapDisposableBaseline()
    {
        using var guard = new HeapGuard(_counter);
        return _counter.Value;
    }

    [Benchmark]
    public int Result_ErrPath_ZeroAlloc()
    {
        Result<int, string> result = ParsePort(_invalidPort);
        return result.Match(static ok => ok, static _ => -1);
    }

    [Benchmark]
    public int Exception_ErrPath_Baseline()
    {
        try
        {
            return ParsePortOrThrow(_invalidPort);
        }
        catch (FormatException)
        {
            return -1;
        }
    }

    [Benchmark]
    public double DiscriminatedUnion_Match_ZeroAlloc()
        => _circle.Match(
            static r => Math.PI * r * r,
            static (w, h) => w * h,
            static () => 0.0);

    [Benchmark]
    public double BoxedObjectSwitch_Baseline() => _boxedCircle switch
    {
        BoxedCircle c => Math.PI * c.Radius * c.Radius,
        BoxedRect r => r.Width * r.Height,
        _ => 0.0,
    };

    private static Result<int, string> ParsePort(string input)
        => int.TryParse(input, out int port) && port is > 0 and <= 65535
            ? Result.Ok<int, string>(port)
            : Result.Err<int, string>("invalid port");

    private static int ParsePortOrThrow(string input)
        => int.TryParse(input, out int port) && port is > 0 and <= 65535
            ? port
            : throw new FormatException("invalid port");

    private sealed class Counter
    {
        public int Value { get; set; }
    }

    private sealed class HeapGuard(Counter counter) : IDisposable
    {
        public void Dispose() => counter.Value++;
    }

    private sealed record BoxedCircle(double Radius);

    private sealed record BoxedRect(double Width, double Height);
}
