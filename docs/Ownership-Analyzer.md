# Ownership Analyzer (`Ferrous.Ownership`)

`Ferrous.Ownership` runs a forward fixed-point data-flow analysis over Roslyn's `ControlFlowGraph` to enforce Rust-style affine move semantics in C#.

## Diagnostics

| ID | Severity | Description |
| :--- | :---: | :--- |
| **`FE0200`** | Error | Definite use of a moved/consumed variable (`[Consuming]` parameter or `[ConsumesSelf]` receiver). |
| **`FE0201`** | Error | Use of a possibly moved variable across conditional branches (`if`/`else`, `switch`) or loop iterations. |

## Examples

### Consuming Parameters (`[Consuming]`)

```csharp
using Ferrous;

void Send([Consuming] Buffer buf) { /* takes ownership */ }

var buf = new Buffer();
Send(buf);
_ = buf.Length;
// error FE0200: use of moved value 'buf': value moved into 'Send()' at line 6;
//   help: reassign 'buf' before reusing it, or avoid consuming it
```

`FE0200` and `FE0201` also attach the move site via Roslyn `AdditionalLocations`, letting Visual Studio, Rider, and VS Code jump directly to the line that consumed the variable.

### Conditional Moves & Loops (`FE0201`)

```csharp
var handle = new Handle();
if (shouldClose)
{
    Close(handle);
}

_ = handle.Id; // error FE0201 (possibly moved)
```

Moving an outer variable inside a loop is also caught on the back-edge (`FE0201`).

### Reassignment Revives a Variable

```csharp
var packet = new Packet();
Send(packet);
packet = new Packet(); // revived
_ = packet.Size;       // OK
```
