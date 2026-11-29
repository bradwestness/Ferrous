# Results & Options (`Ferrous.Results`)

`Result<T, TError>` and `Option<T>` are `readonly struct` value types designed for allocation-free, explicit error and absence handling.

## `Result<T, TError>`

```csharp
using Ferrous.Results;

Result<int, string> ParsePort(string input) =>
    int.TryParse(input, out int port) && port is > 0 and <= 65535
        ? Result.Ok<int, string>(port)
        : Result.Err<int, string>($"Invalid port: {input}");

string status = ParsePort("8080")
    .Map(p => p + 1)
    .Match(
        onOk: p => $"Listening on {p}",
        onErr: err => $"Failed: {err}");
```

### Default-Initialization Safety

Unlike naive structs where `default(Result<T, TError>)` silently behaves as `Ok(default)` or `Err(default)`, `Result<T, TError>` tracks an explicit `Uninitialized` state (`0`) and throws `InvalidOperationException` if operated on without constructing via `Ok` or `Err`.

## `Option<T>`

```csharp
using Ferrous.Results;

Option<string> env = Option.FromNullable(Environment.GetEnvironmentVariable("APP_ENV"));
string name = env
    .Filter(static s => !string.IsNullOrWhiteSpace(s))
    .UnwrapOr("development");
```
