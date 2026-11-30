# Ferrous.Http

Exception-free outbound `HttpClient` extensions for [Ferrous](https://ferrous.westness.cc/).

## Features

- **`HttpError`** — zero-boxing `[DiscriminatedUnion]` covering `NetworkError`, `Timeout`, `HttpStatus`, and `DeserializationError` with `[ErrorMessage]` formatting.
- **`GetResultAsync<T>`**, **`PostResultAsync<TReq, TRes>`**, **`PutResultAsync<TReq, TRes>`**, **`DeleteResultAsync`**, and **`GetStringResultAsync`** — zero third-party dependencies, with NativeAOT-safe `JsonTypeInfo<T>` overloads.
