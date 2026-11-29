# Ferrous.CodeFixes

Roslyn IDE `CodeFixProvider`s for the [Ferrous](https://github.com/bradwestness/Ferrous) analyzer suite:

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

See the [Ferrous Repository](https://github.com/bradwestness/Ferrous) and [Wiki](https://github.com/bradwestness/Ferrous/wiki) for full documentation.
