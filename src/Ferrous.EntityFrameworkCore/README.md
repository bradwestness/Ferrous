# Ferrous.EntityFrameworkCore

Entity Framework Core integrations for [Ferrous](https://github.com/bradwestness/Ferrous).

## Features

- **`UseFerrousConventions()`** — registers EF Core `ValueConverter`s for `NonEmptyString` and `NonZero<T>` across all common numeric types in `DbContext.ConfigureConventions`.
- **`NewtypeValueConverter<TNewtype, TUnderlying>`** & **`.HasNewtypeConversion(...)`** — reflection-free value conversion for `[Newtype]` structs.
- **`FirstOrOptionAsync`**, **`FirstOrErrAsync`**, **`SingleOrOptionAsync`**, **`SingleOrErrAsync`** — `Option<T>` and `Result<T, TError>` async query helpers that eliminate `null` returns and `InvalidOperationException` throws.
