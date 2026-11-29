# Typestate Protocol (`Ferrous.States`)

`Ferrous.States` pairs with `Ferrous.Ownership` to enforce linear state machines at compile time using `[Typestate]` and `[ConsumesSelf]`.

## Diagnostics

| ID | Severity | Description |
| :--- | :---: | :--- |
| **`FE0300`** | Error | Direct construction of a non-initial `[Typestate]` outside a `[ConsumesSelf]` transition. |
| **`FE0301`** | Warning | Instance transition method between `[Typestate]` types missing `[ConsumesSelf]`. |
| **`FE0302`** | Warning | Resulting typestate from a `[ConsumesSelf]` transition was discarded. |

## Example

```csharp
using Ferrous;

[Typestate(IsInitial = true)]
public sealed class Draft
{
    public string Body { get; set; } = "";

    [ConsumesSelf]
    public Published Publish() => new Published();
}

[Typestate]
public sealed class Published
{
    [ConsumesSelf]
    public Archived Archive() => new Archived();
}

[Typestate]
public sealed class Archived { }

// Valid linear flow:
var draft = new Draft();
var published = draft.Publish();
var archived = published.Archive();

// Invalid — caught at compile time with Rust-style hints:
_ = draft.Body;
// error FE0200: use of moved value 'draft': value moved into 'Publish()' at line 25;
//   help: reassign 'draft' before reusing it, or avoid consuming it

_ = new Published();
// error FE0300: cannot construct non-initial typestate 'Published' directly;
//   help: transition from an initial state via a [ConsumesSelf] method,
//   or mark 'Published' with [Typestate(IsInitial = true)] if it is an entry state
```
