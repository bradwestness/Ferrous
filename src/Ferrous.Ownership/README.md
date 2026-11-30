# Ferrous.Ownership

Flow-sensitive Roslyn diagnostic analyzer built on Roslyn's `ControlFlowGraph` enforcing Rust-style affine move semantics in C#:

- **`FE0200`** (Error): Definite use of a moved/consumed variable (`[Consuming]` parameter or `[ConsumesSelf]` receiver).
- **`FE0201`** (Error): Use of a possibly moved variable across conditional branches (`if`/`else`, `switch`) or loop iterations.
- **`FE0202`** (Error): Conflicting mutable borrow (aliasing-XOR-mutability) on `[Borrow]`, `[BorrowMut]`, or `ref`/`in`/`out` arguments.
- **`FE0203`** (Error): `[Borrow]` or `[BorrowMut]` parameter escaping its lexical scope via return, field/property store, or closure capture.
- **`FE0204`** (Warning): Mutating a collection while a `CollectionsMarshal.AsSpan` / `GetValueRefOrNullRef` borrow or `foreach` enumerator is live (Rust `E0502`).

## Installation

```bash
dotnet add package Ferrous.Ownership
```

## Quick Example

```csharp
using Ferrous;

void Send([Consuming] Packet packet) { /* takes ownership */ }

var packet = new Packet();
Send(packet);
_ = packet.Size; // error FE0200: Value 'packet' was already consumed and cannot be used again
```

See the [Ownership Analyzer Guide](https://github.com/bradwestness/Ferrous/wiki/Ownership-Analyzer) and [ferrous.westness.cc](https://ferrous.westness.cc/) for full documentation.
