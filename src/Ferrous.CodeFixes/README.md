# Ferrous.CodeFixes

Roslyn IDE `CodeFixProvider`s for the [Ferrous](https://ferrous.westness.cc/) analyzer suite:

- **`FE0001` (`MustUseCodeFixProvider`)**: Inserts an explicit `_ = ...` discard for ignored `[MustUse]` values.
- **`FE0301` (`TypestateCodeFixProvider`)**: Adds `[ConsumesSelf]` to typestate transition methods.

## Installation

```bash
dotnet add package Ferrous.CodeFixes
```

Or install everything at once via the `Ferrous` metapackage:

```bash
dotnet add package Ferrous
```

See the [ferrous.westness.cc](https://ferrous.westness.cc/) and [Wiki](https://github.com/bradwestness/Ferrous/wiki) for full documentation.
