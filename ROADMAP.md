# Ferrous Roadmap

**North Star:** Bring full Rust-grade compile-time safety, zero-allocation primitives, and expressive ergonomics to .NET—**polyfilling on `.NET 10` and lighting up natively on `.NET 11+` / C# 15+** (`[Union]`, `closed` / `IsClosedTypeAttribute`, `runtime-async=on`).

`Ferrous` uses a forward-looking **Now / Next / Later** roadmap ordered by **value vs. effort**. For everything already shipped (through `v2.3.0`), see [CHANGELOG.md](CHANGELOG.md).

---

## Now (Course & Showcase)

- **"Ferrous Music Store" Hands-On Course & Companion Repo (High Value / High Effort):**
  - Dedicated `FerrousMusicStore` repository porting the classic MVC Music Store sample app to Ferrous chapter by chapter (tagged per lesson from vanilla C# through `[Newtype]`, `Result`/`Option`, `[DiscriminatedUnion]`, `[Typestate]`, `Mutex<T>`/`TaskScope`/`ScopeGuard`, `Ferrous.AspNetCore`/`Ferrous.EntityFrameworkCore`, and `<FerrousPedantic>true</FerrousPedantic>`), publishing its own case-study pages and live `dotnet fe doc` API site under [ferrous.westness.cc/music-store/](https://ferrous.westness.cc/), paired with a multi-part blog series and linked from the Ferrous README/Wiki.

## Next (Long-Horizon Platform)

- **Next-Gen C# / .NET Native Light-Up (Strategic / Ongoing):**
  - Track evolving `.NET 12` / C# 16+ `csharplang` proposals—non-defaultable value types (`#146` ↔ `[NoDefault]`), roles & extension members (`#5485`/`#5496` ↔ `[Newtype]`), inline struct union refinements, and memory/`unsafe` safety models—so `Ferrous` continues polyfilling on LTS releases and lighting up natively on newer SDKs.
