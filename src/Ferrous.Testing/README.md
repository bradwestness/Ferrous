# Ferrous.Testing

Rust-grade testing utilities for .NET:

- **`CompileAssert`** (`trybuild`-style in-memory compile-pass & compile-fail assertions for `[Typestate]`, `[Consuming]`, `[BorrowMut]`, `[NoDefault]`, `[Closed]`, and all `FE*` diagnostics)
- **`ResultAssertions`** (framework-agnostic `AssertOk()`, `AssertErr()`, `AssertSome()`, `AssertNone()` extensions compatible with xUnit, NUnit, MSTest, and TUnit)
- **`AllocAssert`** (`Zero`, `AtMost`, `PerOperation`, `NoGc`, plus async `ZeroAsync`, `AtMostAsync`, `PerOperationAsync`, and `NoGcAsync` backed by `GC.GetAllocatedBytesForCurrentThread()`, `GC.GetTotalAllocatedBytes(precise: true)`, and `GC.CollectionCount`)

```csharp
using Ferrous.Results;
using Ferrous.Testing;

int value = Result.Ok<int, string>(42).AssertOk();
AllocAssert.Zero(() => Result.Ok<int, string>(42).Map(static x => x + 1));

CompileAssert.Fails("""
    using Ferrous;
    public class Demo {
        public static void Take([Consuming] string s) {}
        public static void Run() {
            var buf = "hi";
            Take(buf);
            _ = buf.Length;
        }
    }
    """, "FE0200");
```
