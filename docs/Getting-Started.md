# Getting Started

## Installation

Install the **`Ferrous`** metapackage to pull in the entire suite (runtime primitives + upcoming source generators and analyzers):

```bash
dotnet add package Ferrous
```

Or install individual packages a la carte:

```bash
dotnet add package Ferrous.Guard
dotnet add package Ferrous.Results
```

## Target Frameworks

- Runtime packages target `net10.0` and `net11.0`, are **NativeAOT-compatible** and **trimmable**, and carry zero third-party dependencies.
- `Ferrous.Core` additionally targets `netstandard2.0` so Roslyn generators and analyzers can share attribute contracts directly.
