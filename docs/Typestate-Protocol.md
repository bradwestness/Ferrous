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

// Invalid — caught at compile time:
_ = draft.Body;      // error FE0200 (Ferrous.Ownership): `draft` was consumed
_ = new Published(); // error FE0300 (Ferrous.States): non-initial state
```
