# Ferrous.States

Roslyn diagnostic analyzer enforcing linear typestate protocols declared with `[Typestate]` and `[ConsumesSelf]`, pairing directly with `Ferrous.Ownership`:

- **`FE0300`** (Error): Direct construction of a non-initial `[Typestate]` outside a `[ConsumesSelf]` transition.
- **`FE0301`** (Warning): Transition method between `[Typestate]` types missing `[ConsumesSelf]`.
- **`FE0302`** (Warning): Discarded result of a `[ConsumesSelf]` typestate transition.

## Installation

```bash
dotnet add package Ferrous.States
```

## Quick Example

```csharp
using Ferrous;

[Typestate(IsInitial = true)]
public sealed class Draft
{
    [ConsumesSelf]
    public Published Publish() => new Published();
}

[Typestate]
public sealed class Published { }
```

See the [Typestate Protocol Guide](https://github.com/bradwestness/Ferrous/wiki/Typestate-Protocol) and [Ferrous Repository](https://github.com/bradwestness/Ferrous) for full documentation.
