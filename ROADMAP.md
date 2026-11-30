# Ferrous Roadmap

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap. For everything already shipped (through `v1.5.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (2.0 — Deeper Static Analysis & Refined Types)

- **Cross-Method / Inter-Procedural Summaries:**
  - Propagate ownership, borrow, `[NoThrow]`, and `[NoAlloc]` contracts across internal helper methods and `try`/`finally` boundaries with minimal annotations.
- **Bounds-Aware Indexing Safety (`clippy::indexing_slicing`):**
  - Flag unchecked `arr[i]` / `list[i]` / `span[i]` indexing inside `[NoThrow]` / strict scopes while recognizing proven loop and length guards.
- **Refined Value Primitives (`NonZero<T>`, `NonEmptyString`, `Bounded<T>`):**
  - Zero-allocation `readonly struct` wrappers with smart constructors returning `Option<T>` / `Result<T, TError>`.
- **Next-Gen C# Union Evolution:**
  - Track evolving .NET / C# union proposals and keep `Ferrous.Unions` and `Ferrous.Results` aligned with zero-boxing native compiler protocols.
