# Ferrous.AspNetCore

ASP.NET Core Minimal API integrations for [Ferrous](https://github.com/bradwestness/Ferrous).

## Features

- **`Result<T, TError>.ToHttpResult(...)`** and **`ToProblemResult(...)`** — maps `Ok` to `200 OK` and `Err` to RFC 7807 `ProblemDetails` (preserving `ContextError` causal chains in `errorChain`).
- **`Option<T>.ToHttpResult(...)`** — maps `Some` to `200 OK` and `None` to `404 Not Found`.
- **`FerrousResultEndpointFilter`** / **`.WithFerrousResults()`** — automatically unwraps `Result<T, TError>` and `Option<T>` returned from Minimal API handlers without boilerplate.
- **Zero-dependency & NativeAOT-compatible** — uses `FrameworkReference` to `Microsoft.AspNetCore.App` and non-generic `IResultValue`/`IOptionValue` interfaces with zero reflection.
