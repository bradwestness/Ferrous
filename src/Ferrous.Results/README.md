# Ferrous.Results

Allocation-free `readonly struct` `Result<T, TError>` and `Option<T>` types for .NET inspired by Rust—with explicit uninitialized-`default` protection, NativeAOT/trimming compatibility, and `[MustUse]` integration.

## Installation

```bash
dotnet add package Ferrous.Results
```

## Quick Example

```csharp
using Ferrous.Results;

Result<int, string> ParsePort(string input) =>
    int.TryParse(input, out int port) && port is > 0 and <= 65535
        ? Result.Ok<int, string>(port)
        : Result.Err<int, string>($"Invalid port: {input}");

string status = ParsePort("8080")
    .Map(p => p + 1)
    .Match(
        onOk: p => $"Listening on {p}",
        onErr: err => $"Failed: {err}");

// Zero-allocation span slicing & iterators
if ("Content-Type: application/json".AsSpan().TrySplitOnce(": ".AsSpan(), out var key, out var value))
{
    // key = "Content-Type", value = "application/json"
}

foreach (ReadOnlySpan<int> window in new[] { 1, 2, 3, 4 }.AsSpan().Windows(2)) { }

// Monotonic clock (immune to NTP/DST jumps, TimeProvider-testable)
Instant started = Instant.Now(timeProvider);
TimeSpan elapsed = started.Elapsed();

// Clone-on-Write, NonEmptyReadOnlySpan<T>, and single-threaded OnceCell<T>
CowStr normalized = input.Contains(' ') ? CowStr.Owned(input.Replace(' ', '_')) : CowStr.Borrowed(input);
if (NonEmptyReadOnlySpan<int>.TryCreate(values, out var nonEmpty)) { int head = nonEmpty.Head; }
OnceCell<string> lazy = default;
string cached = lazy.GetOrInit(static () => "computed-once");
```

See the [Results & Options Guide](https://github.com/bradwestness/Ferrous/wiki/Results-and-Options) and [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
