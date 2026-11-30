# Rust Concepts for C# / .NET Developers

You don't need to know Rust to use **Ferrous**. Every concept in Ferrous solves a concrete, everyday C#/.NET bug class by shifting runtime failures (`NullReferenceException`, `InvalidOperationException`, swapped `Guid` parameters, forgotten `lock`s, leaked `IDisposable`s) into **compile-time errors**.

This glossary translates every Rust-inspired term used in Ferrous into plain C#/.NET mental models.

---

## Quick Translation Table

| Everyday C# / .NET Problem | Rust Concept | Ferrous Equivalent |
| :--- | :--- | :--- |
| Accidentally swapping `Guid userId, Guid orderId` parameters | **Newtype** | `[Newtype(typeof(Guid))]` |
| Calling `Capture()` before `Authorize()` and hitting `InvalidOperationException` | **Typestate** | `[Typestate]` + `[ConsumesSelf]` |
| Fat DTOs with nullable fields (`Amount?`, `Error?`) or non-exhaustive `switch` | **Discriminated Union** (Sum Type) | `[DiscriminatedUnion]` / `[Closed]` |
| Throwing exceptions for expected failures or returning `null` | **`Result<T, E>` & `Option<T>`** | `Result<T, TError>`, `Option<T>` |
| Mutating a pooled buffer after handing it to another component | **Ownership & Move Semantics** | `[Consuming]`, `[ConsumesSelf]` (`FE0200`–`FE0201`) |
| Aliasing two mutable references or mutating a `List<T>` while a `Span<T>` points to it | **Borrowing** (Aliasing-XOR-Mutability) | `[Borrow]`, `[BorrowMut]` (`FE0202`–`FE0204`) |
| Nested `try` / `finally` blocks for cleanup or rollback | **RAII & Scope Guards** (`Drop`) | `ScopeGuard.Defer(...)` (`FE0419`) |
| Ignoring an important return value (error code, `Result`, guard) | **`#[must_use]`** | `[MustUse]` (`FE0001`) |
| Forgetting `lock (_gate)` or capturing a `DbContext`/`List<T>` in `Task.Run` | **Data-Owning `Mutex<T>` & `Send`** | `Mutex<T>`, `AsyncMutex<T>`, `[ThreadConfined]` (`FE0500`–`FE0508`) |
| Background `Task.Run` outliving a request or leaking unobserved exceptions | **Structured Concurrency** | `TaskScope` (`FE0503`) |
| `default(MyStruct)` creating a broken, uninitialized value | **Non-Defaultable Types** | `[NoDefault]` (`FE0404`) |
| Subtle performance/correctness footguns (boxing, defensive copies, format/time/AOT JSON) | **Clippy** (Rust's linter) | `Ferrous.Pedantic` (`FE0400`–`FE0446`) |

---

## Concepts Explained

### Newtype (`[Newtype]`)

A **Newtype** is a zero-overhead, strongly typed wrapper around a primitive value like `Guid`, `int`, or `string`.

In C#, it's easy to mix up parameters that share the same primitive type—like passing `customerId` where `orderId` was expected, or passing an unvalidated `string` as an email address. Wrapping them in separate `readonly struct` types (`OrderId`, `CustomerId`, `EmailAddress`) lets the C# compiler catch mix-ups immediately, with **zero heap allocation**.

```csharp
[Newtype(typeof(Guid))]
public readonly partial struct OrderId;

[Newtype(typeof(Guid))]
public readonly partial struct CustomerId;

void Refund(OrderId orderId, CustomerId customerId) { /* ... */ }
// Refund(customerId, orderId); -> Compile error!
```

*Read more: [[Discriminated Unions & Newtypes|Discriminated-Unions]]*

---

### Typestate (`[Typestate]`)

A **Typestate** encodes an object's lifecycle state directly in the **type system** instead of a private `enum _state` field.

In vanilla C#, workflows like `Draft → Authorized → Captured` usually keep a single class and throw `InvalidOperationException` if you call methods out of order or call a step twice. With `[Typestate]`, each state is its own type (`DraftPayment`, `AuthorizedPayment`, `CapturedPayment`), and each transition method is marked `[ConsumesSelf]`. Calling `draft.Authorize()` returns an `AuthorizedPayment` and **invalidates `draft`** at compile time—making out-of-order calls, double-transitions, and forgotten terminal states impossible to compile.

*Read more: [[Typestate Protocol|Typestate-Protocol]]*

---

### Discriminated Union / Sum Type (`[DiscriminatedUnion]`)

A **Discriminated Union** (also called a *tagged union* or *sum type*) is a closed type that can be **exactly one** of a fixed set of variants—where each variant carries its own typed payload.

Think of it as a C# `enum` where each member can hold different data (like `Charged(decimal amount)` vs. `Failed(string reason)`), or like an `abstract record` hierarchy that lives on the stack with **zero boxing** and forces every caller to handle **all** cases via `.Match(...)` (or native C# 15 `switch` on `.NET 11+`).

*Read more: [[Discriminated Unions|Discriminated-Unions]]*

---

### `Result<T, TError>` & `Option<T>`

- **`Result<T, TError>`** represents an operation that can either succeed with a `T` (`Ok`) or fail with a typed `TError` (`Err`), without throwing an exception. Think of it as a composable, type-safe upgrade to C#'s `bool TryParse(string, out int)` pattern that works seamlessly with `async`/LINQ and forces callers to handle errors (`[MustUse]`).
- **`Option<T>`** represents a value that may (`Some(value)`) or may not (`None`) be present—working uniformly for both reference types and value types (`struct`) without `null` ambiguities.

*Read more: [[Results & Options|Results-and-Options]]*

---

### Ownership & Move Semantics (`[Consuming]`, `[ConsumesSelf]`)

**Ownership** means one variable is responsible for a resource (such as a pooled buffer, socket frame, or typestate handle) at a time. **Moving** transfers that ownership to another method or state: once a value is passed to a `[Consuming]` parameter or a `[ConsumesSelf]` method is called on it, the original variable is considered "moved" and cannot be used again (`FE0200` / `FE0201`) unless reassigned.

*Read more: [[Ownership Analyzer|Ownership-Analyzer]]*

---

### Borrowing & Aliasing-XOR-Mutability (`[Borrow]`, `[BorrowMut]`)

**Borrowing** lets you temporarily lend a value to a method without giving up ownership. Rust's core rule—**aliasing-XOR-mutability**—says you can have *either* many shared read-only references (`[Borrow]` / `in`) *or* one exclusive mutable reference (`[BorrowMut]` / `ref`), never both at the same time (`FE0202`). Borrowed references also cannot escape by being returned, stored in a field, or captured by a closure (`FE0203`), and collections cannot be mutated while a `CollectionsMarshal.AsSpan` or `foreach` borrow is live (`FE0204`).

*Read more: [[Ownership Analyzer|Ownership-Analyzer]]*

---

### RAII & Scope Guards (`ScopeGuard`)

**RAII** (*Resource Acquisition Is Initialization*) ties cleanup directly to lexical scope exit—just like C#'s `using var` for `IDisposable`, except `ScopeGuard.Defer(...)` lets you attach **any** ad-hoc cleanup or rollback action (returning an `ArrayPool<T>` buffer, deleting a temp file, rolling back a transaction) as a stack-only `ref struct` with **zero heap allocation**.

*Read more: [[Scope Guards|Scope-Guards]]*

---

### `#[must_use]` (`[MustUse]`)

In C#, you can call a method that returns an error code, `Result`, or `ScopeGuard` and silently ignore the return value. Annotating a type or method with `[MustUse]` tells Roslyn to warn (`FE0001`) whenever a caller drops the return value without inspecting it or explicitly discarding it with `_ = ...`.

*Read more: [[MustUse Analyzer|MustUse-Analyzer]]*

---

### Data-Owning `Mutex<T>`, `Send` / `!Send`, & Structured Concurrency (`TaskScope`)

- **Data-Owning `Mutex<T>` / `AsyncMutex<T>`**: Instead of keeping a separate `private readonly Lock _gate = new();` next to a `Dictionary` (where it's easy to forget `lock (_gate)`), `Mutex<T>` **wraps and owns** the data. You can only access the inner value through a `using var guard = _mutex.Lock();` scope.
- **`Send` / `!Send` (`[ThreadConfined]`)**: In Rust, types that are safe to move to another thread implement `Send`; thread-confined types are `!Send`. In Ferrous, `FE0500` flags capturing `[ThreadConfined]` types, thread-unsafe collections (`List<T>`, `Dictionary<K,V>`, `DbContext`), structs containing them, or mutably captured locals across `Task.Run`, `Parallel.*`, `ThreadPool`, or channels.
- **Structured Concurrency (`TaskScope`)**: Guarantees that every child task spawned inside `await using var scope = new TaskScope(ct)` finishes or cancels before leaving the `using` block—preventing orphaned fire-and-forget `Task.Run` leaks (`FE0503`).

*Read more: [[Concurrency & Analyzers|Concurrency-Analyzers]]*

---

### Non-Defaultable Types (`[NoDefault]`)

Every C# `struct` has an implicit zero-initialized `default(T)` state, even when all-zeros is invalid (for example, an uninitialized `Result<T, TError>`, `[DiscriminatedUnion]`, or `NonZero<int>`). `[NoDefault]` causes `FE0404` to reject `default` and parameterless `new()` at compile time so every instance must go through a valid factory or constructor.

---

### Clippy & Pedantic Lints (`Ferrous.Pedantic`)

**Clippy** is Rust's official static linter for catching subtle bugs, panics, and hidden allocations. `Ferrous.Pedantic` brings 47 Clippy-inspired Roslyn rules (`FE0400`–`FE0446`) to C#—covering exhaustive switches, panic-free `[NoThrow]` methods, allocation-free `[NoAlloc]` hot paths, `Span`/`Memory`/`ArrayPool`/`NativeMemory`/`GCHandle`/`[InlineArray]` memory safety, format-string arity, culture invariance, `TimeProvider` discipline, NativeAOT JSON serialization, defensive struct copies, division-by-zero, mutable hash keys, unchecked indexing/casts, and cross-method `IDisposable`/`IAsyncDisposable` leaks—plus `<FerrousPedantic>true</FerrousPedantic>` to treat them all as build errors.

*Read more: [[Pedantic Analyzers|Pedantic-Analyzers]]*
