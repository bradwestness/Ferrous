# Ownership Analyzer (`Ferrous.Ownership`)

> **What are Ownership, Moves, and Borrowing?** **Ownership** tracks which variable currently controls a resource (like a pooled buffer or state handle). **Moving** transfers ownership to a callee (`[Consuming]` / `[ConsumesSelf]`) so reusing the old variable becomes a compile error. **Borrowing** (`[Borrow]` / `[BorrowMut]`) temporarily lends a value without transferring ownership while preventing simultaneous mutable aliasing or escaping references. *(New to Rust terminology? See [[Rust Concepts for C# Developers|Concepts-Glossary]].)*

`Ferrous.Ownership` runs a forward fixed-point data-flow analysis over Roslyn's `ControlFlowGraph` to enforce Rust-style **affine move semantics** (`FE0200`–`FE0201`), **borrowing exclusivity & escape rules** (`FE0202`–`FE0203`), **live-span/enumerator collection mutation checks** (`FE0204`), and **disposable `[MustUse]` guard-struct copy prevention** (`FE0205`) in C#.

---

## Move Semantics (`FE0200` & `FE0201`)

In vanilla .NET, handing off a pooled `byte[]`, `IMemoryOwner<byte>`, or socket frame to a background writer leaves the original reference live on the stack—so accidentally mutating it after handoff silently corrupts data owned by another thread:

```csharp
// Vanilla C#: compiles cleanly, corrupts a handed-off buffer
var packet = pool.RentPacket();
writer.EnqueueAndOwn(packet);
packet.Header = 0xFF; // Use-after-move
```

Annotate the handoff parameter with `[Consuming]`. Now any subsequent read, mutation, or second transfer—even through a local alias (`var alias = packet;`) or across conditional branches and loops—is a **compile-time error** with a clickable jump to the exact line where the value was moved:

```csharp
using Ferrous;

void EnqueueAndOwn([Consuming] Packet packet) { /* takes ownership */ }

var packet = pool.RentPacket();
EnqueueAndOwn(packet);
packet.Header = 0xFF;
// error FE0200: use of moved value 'packet': value moved into 'EnqueueAndOwn()' at line 6;
//   help: reassign 'packet' before reusing it, or avoid consuming it
```

Conditional moves and loop back-edges are caught by `FE0201`:

```csharp
var handle = new Handle();
if (shouldClose)
{
    Close(handle);
}

_ = handle.Id; // error FE0201: use of possibly moved value 'handle'
```

Reassigning a variable (or initializing it via `out`) revives it cleanly:

```csharp
EnqueueAndOwn(packet);
packet = pool.RentPacket(); // revived
_ = packet.Header;          // OK
```

---

## Borrowing & Escape Checks (`FE0202` & `FE0203`)

In vanilla .NET, nothing stops a caller from aliasing the same buffer as both `src` and `dst` (`Copy(buf, buf)` or `Swap(ref x, ref x)`), nor does anything stop a callee from stashing a temporary borrowed reference into a field or closure where it outlives the caller's scope. `[Borrow]` and `[BorrowMut]` enforce Rust's aliasing-XOR-mutability and lexical borrow scope at compile time:

```csharp
using Ferrous;

public sealed class Processor
{
    private Buffer? _leaked;

    public static void Copy([Borrow] Buffer src, [BorrowMut] Buffer dst) { /* ... */ }

    public void BadStore([Borrow] Buffer buf)
    {
        _leaked = buf;
        // error FE0203: borrowed parameter 'buf' cannot escape 'BadStore()' via storing it in a field or property;
        //   help: copy or clone the needed data instead of letting a borrowed reference outlive the call
    }

    public static void Caller()
    {
        var buf = new Buffer();
        Copy(buf, buf);
        // error FE0202: cannot borrow 'buf' as mutable because it is also borrowed as immutable in 'Copy()';
        //   help: pass distinct values or avoid aliasing a mutable borrow
    }
}
```

---

## Diagnostics

| ID | Severity | Description |
| :--- | :---: | :--- |
| **`FE0200`** | Error | Definite use of a moved/consumed variable (`[Consuming]` parameter or `[ConsumesSelf]` receiver). |
| **`FE0201`** | Error | Use of a possibly moved variable across conditional branches (`if`/`else`, `switch`) or loop iterations. |
| **`FE0202`** | Error | Conflicting mutable borrow (aliasing-XOR-mutability) on `[Borrow]`, `[BorrowMut]`, or `ref`/`in`/`out` arguments in a single invocation. |
| **`FE0203`** | Error | `[Borrow]` or `[BorrowMut]` parameter escapes its method via `return`, field/property assignment, or closure capture. |
| **`FE0204`** | Warning | Collection mutated while a `CollectionsMarshal.AsSpan` / `GetValueRefOrNullRef` borrow or `foreach` enumerator is still live (Rust `E0502`). |
| **`FE0205`** | Warning | Copying a `[MustUse]` disposable guard struct (`AsyncMutexGuard<T>`, `AsyncReadGuard<T>`, `AsyncWriteGuard<T>`, `MutexGuard<T>`, `ReadGuard<T>`, `WriteGuard<T>`, `ScopeGuard`, `RentedBuffer<T>`, `SlabLease`, `SlabCachePin`, etc.) or a mutable BCL guard struct (`System.Buffers.MemoryHandle`, `System.Threading.Lock.Scope`, `System.Threading.AsyncFlowControl`) by value via assignment, argument passing, `with`, boxing, tuples, patterns, or branching expressions. |
