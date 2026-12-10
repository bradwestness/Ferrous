# Zero-Touch External OSS Analyzer Sweep

Ferrous's concurrency, ownership, memory-safety, and pedantic analyzers (`FE02xx`, `FE04xx`, `FE05xx`) work out of the box on **plain, unannotated C#**—no Ferrous attributes or package references required.

To validate analyzer stability (zero `AD0001` crashes) and precision (eliminating real-world false positives) across production .NET codebases, Ferrous uses an **out-of-tree, zero-touch MSBuild analyzer injection sweep** against high-profile open-source .NET repositories.

---

## How the Zero-Touch Sweep Works

External repositories are shallow-cloned into a temporary directory (`/tmp/ferrous-oss-sweep/`) so `Ferrous` never vendors external code, and target `.csproj` files are never modified.

### Quick Way: One-Command `dotnet fe check`

You can now run a zero-touch sweep on any `.csproj` or `.sln` in a single command using **`Ferrous.Tool`**:

```bash
dotnet tool install -g Ferrous.Tool
dotnet fe check /tmp/ferrous-oss-sweep/repo/src/Project.csproj --warn-only --sarif /tmp/ferrous-oss-sweep/out.sarif
```

`dotnet fe check` bundles all Ferrous Roslyn analyzers and injects them into `dotnet build` automatically via `CustomAfterMicrosoftCommonTargets` without modifying any project files. Use `--warn-only` on multi-project repos that set `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` so every project builds to completion and `--sarif` merges all per-project/per-TFM runs into a single SARIF 2.1.0 file (or pass `--pedantic` in CI to escalate `FE*` warnings to build errors).

### Manual Warning-Only Sweep (For Multi-Project Repos with `TreatWarningsAsErrors=true`)

### 1. Build Ferrous Analyzers Once

```bash
dotnet build Ferrous.slnx -c Release
```

### 2. Create a Warning-Only GlobalConfig + MSBuild Injection Targets

Create `/tmp/ferrous-oss-sweep/ferrous-sweep.globalconfig` (lowering `<FerrousPedantic>true</FerrousPedantic>` rules from `error` to `warning` so target builds complete and emit full SARIF reports):

```ini
is_global = true
global_level = 100
# Copy all dotnet_diagnostic.FE*.severity entries from
# src/Ferrous.Pedantic/buildTransitive/Ferrous.Pedantic.globalconfig with `= warning`
```

Create `/tmp/ferrous-oss-sweep/inject-ferrous.targets`:

```xml
<Project>
  <PropertyGroup>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    <MSBuildTreatWarningsAsErrors>false</MSBuildTreatWarningsAsErrors>
    <!-- Avoids SHA-1 StrongName OpenSSL errors on strict Linux crypto policies while preserving InternalsVisibleTo keys -->
    <PublicSign Condition="'$(SignAssembly)' == 'true'">true</PublicSign>
  </PropertyGroup>
  <ItemGroup>
    <Analyzer Include="/path/to/Ferrous/src/Ferrous.Annotations/bin/Release/netstandard2.0/Ferrous.Annotations.dll" />
    <Analyzer Include="/path/to/Ferrous/src/Ferrous.Concurrency.Analyzers/bin/Release/netstandard2.0/Ferrous.Concurrency.Analyzers.dll" />
    <Analyzer Include="/path/to/Ferrous/src/Ferrous.Ownership/bin/Release/netstandard2.0/Ferrous.Ownership.dll" />
    <Analyzer Include="/path/to/Ferrous/src/Ferrous.Pedantic/bin/Release/netstandard2.0/Ferrous.Pedantic.dll" />
    <Analyzer Include="/path/to/Ferrous/src/Ferrous.States/bin/Release/netstandard2.0/Ferrous.States.dll" />
    <GlobalAnalyzerConfigFiles Include="/tmp/ferrous-oss-sweep/ferrous-sweep.globalconfig" />
  </ItemGroup>
</Project>
```

### 3. Build Target Projects with SARIF Output

```bash
git clone --depth 1 https://github.com/microsoft/garnet.git /tmp/ferrous-oss-sweep/garnet

dotnet build /tmp/ferrous-oss-sweep/garnet/libs/server/Garnet.server.csproj \
  -f net10.0 -c Release \
  -p:CustomAfterMicrosoftCommonTargets=/tmp/ferrous-oss-sweep/inject-ferrous.targets \
  -p:ErrorLog=/tmp/ferrous-oss-sweep/garnet.sarif,version=2.1 \
  -v:quiet
```

> **Note for `dotnet/aspnetcore` (Kestrel):** Run `dotnet msbuild eng/tools/GenerateFiles/GenerateFiles.csproj /t:GenerateDirectoryBuildFiles` first on the `release/11.0` branch to materialize `artifacts/bin/GenerateFiles/Directory.Build.*` before building `Kestrel.Core` or `Kestrel.Transport.Sockets`.

### 4. Triage & Clean Up

Parse the `.sarif` reports by `ruleId`, inspect high-signal concurrency/memory/ownership diagnostics (`FE0204`, `FE0436`, `FE0439`–`FE0443`, `FE0502`–`FE0508`), convert any false positives into exact-span regression tests in `tests/`, and delete `/tmp/ferrous-oss-sweep/`.

---

## 16-Repository Corpus Results

All 16 repositories below were swept with **0 `AD0001` crashes** in any Ferrous analyzer across `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, and `net11.0`:

| Repository | Project Swept | TFM | Total `FE*` | Ferrous `AD0001` | Key Outcome |
| --- | --- | --- | ---: | ---: | --- |
| **Polly** (`App-vNext/Polly`) | `Polly.Core` | `net10.0` | 50 | 0 | Hardened `FE0436` (early-return base case) & `FE0507` (`.Preserve()`) |
| **Markdig** (`xoofx/markdig`) | `Markdig` | `net10.0` | 288 | 0 | Confirmed `FE0436` early-return base case pattern |
| **Microsoft Garnet** (`microsoft/garnet`) | `Garnet.server` | `net10.0` | 2,041 | 0 | **Real bug found (`FE0502`) & merged upstream**: PR [#2456](https://github.com/microsoft/garnet/pull/2456) (**merged**); hardened `FE0439` range slicing |
| **Npgsql** (`npgsql/npgsql`) | `Npgsql` | `net10.0` | 769 | 0 | **Real bugs found (`FE0443`)**: PR [#6784](https://github.com/npgsql/npgsql/pull/6784) (8 dropped `ConnectorId` log args) |
| **Microsoft Orleans** (`dotnet/orleans`) | `Orleans.Runtime` | `net11.0` | 399 | 0 | Hardened `FE0436` (`nameof(Property)` / `INameOfOperation`) & `FE0204` (`Dictionary.Remove`) |
| **Quartz.NET** (`quartznet/quartznet`) | `Quartz` | `net11.0` | 725 | 0 | Hardened `FE0507` (`if (!vt.IsCompletedSuccessfully) return;`) |
| **Akka.NET** (`akkadotnet/akka.net`) | `Akka` | `net10.0` | 363 | 0 | Verified zero crashes on heavy actor/socket state machines |
| **MassTransit** (`MassTransit/MassTransit`) | `MassTransit` | `net10.0` | 665 | 0 | Verified clean CFG analysis across async middleware & sagas |
| **YARP** (`dotnet/yarp`) | `Yarp.ReverseProxy` | `net10.0` | 148 | 0 | Hardened `FE0507` (`foreach (var (i, task) in list)` deconstruction reset) |
| **EF Core** (`dotnet/efcore`) | `EFCore` (`release/11.0`) | `net11.0` | 2,181 | 0 | Confirmed `FE0204` (`Dictionary.Remove` during `foreach`) |
| **Kestrel** (`dotnet/aspnetcore`) | `Kestrel.Core` + `Transport.Sockets` | `net11.0` | 610 | 0 | Hardened `FE0507` (`out var` in loops, `else` branch guard) & `FE0204` (multi-stmt `break`) |
| **gRPC for .NET** (`grpc/grpc-dotnet`) | `Grpc.Net.Client` | `net10.0` | 102 | 0 | 0 new false positives on hardened rules |
| **RabbitMQ.Client** (`rabbitmq/rabbitmq-dotnet-client`) | `RabbitMQ.Client` | `net8.0` | 314 | 0 | 0 new false positives on hardened rules |
| **LiteDB** (`mbdavid/LiteDB`) | `LiteDB` | `netstandard2.0` | 469 | 0 | 0 new false positives on hardened rules |
| **Azure Cosmos DB .NET SDK** (`Azure/azure-cosmos-dotnet-v3`) | `Microsoft.Azure.Cosmos` + `Direct` (`3.65.0`) | `netstandard2.0` | 1,484 | 0 | **3 real bugs found & PRs submitted** ([#6298](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6298) `FE0506`, [#6299](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6299) `FE0506`/`FE0419`, [#6301](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6301) `FE0507`); hardened `FE0502`, `FE0204`, `FE0434`, `FE0504`, `FE0202`, `FE0442`, `FE0419` + `--warn-only` |
| **FusionCache** (`ZiggyCreatures/FusionCache`) | All 15 `src/` projects | `netstandard2.0`–`net10.0` | 249 | 0 | **3 real bugs found & PRs merged**: [#679](https://github.com/ZiggyCreatures/FusionCache/pull/679) (`FE0434`, **merged**), [#681](https://github.com/ZiggyCreatures/FusionCache/pull/681) (`FE0434`, **merged**), [#683](https://github.com/ZiggyCreatures/FusionCache/pull/683) (`FE0506`, **merged**); hardened `FE0408` (`await Task.WhenAny`) & `FE0439` (`MemoryMarshal.GetReference`) |
| **Confluent Kafka .NET SDK** (`confluentinc/confluent-kafka-dotnet`) | All 13 `src/` projects | `netstandard2.0`–`net10.0` | 971 | 0 | **Real bugs found (`FE0442` pinned `GCHandle` leaks in `SafeKafkaHandle.cs`, `FE0419` `HttpResponseMessage` retry leak in `RestService.cs`)**; expanded `FE0419` to track `HttpClient` responses + overwrite-without-dispose + `?.Dispose()` CFG captures; hardened `FE0442` for `GCHandle.ToIntPtr` ownership transfer (26 → 3, 100% real) |

### Re-Sweep After `FE0205` & Expanded `[NoAlloc]` (`FE0413`/`FE0422`)
Re-swept `Polly.Core`, `Markdig`, `Npgsql`, `Garnet.server`, `FusionCache`, `LiteDB`, `Faultline`, and `FerrousMusicStore` with **0 Ferrous `AD0001` crashes** across all ~6,900 diagnostics, plus targeted annotation probes (`[NoAlloc]` on 12 `Npgsql` `PoolingAsyncValueTaskMethodBuilder<>` methods and 20 `Markdig` `StringSlice` methods; `[MustUse]` on 9 `Npgsql`/`Garnet` disposable guard structs):
- **0 false positives** on `FE0205` across all 9 real-world disposable guard structs (`NestedWriteScope`, `NestedReadScope`, `UserAction`, `TransactionGuard`, `VectorSetLock`, `PreparedVectorData`, `FlushGuard`, `ReadRangeIndexLock`, `ExclusiveRangeIndexLock`).
- **0 false positives** on all 12 `Npgsql` open-generic `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]` methods and all 20 `Markdig` `StringSlice` methods.
- **Hardened `FE0413`/`FE0422` from real `Npgsql` probe findings:** exempted cold `throw` expressions, `[Conditional]` calls (`Debug.Assert`), and `[DoesNotReturn]` throw helpers from `[NoAlloc]` (while preserving `FE0421` `[NoThrow]` tracking), and deduplicated direct self-recursive `FE0422` chains (eliminating 9/9 noise hits on `NpgsqlConnector.ReadMessageLong` while keeping all 13 true hot-path allocations).

---

## Upstream Bugs Found & Contributed

1. **Microsoft Garnet — SemaphoreSlim Leak & Deadlock (`FE0502`) — Merged**
   * **Issue / PR:** [microsoft/garnet#2455](https://github.com/microsoft/garnet/issues/2455) · [microsoft/garnet#2456](https://github.com/microsoft/garnet/pull/2456) (**Merged** upstream)
   * **Finding:** In `VectorManager.RunCleanupTaskAsync()`, `cleanupGate.WaitAsync()` was acquired before `if (!cleanupTaskChannel.TryRead(out _)) continue;`, which sat outside `try { ... } finally { _ = cleanupGate.Release(); }`. Taking the `continue` path permanently leaked `cleanupGate` and deadlocked subsequent `PauseCleanupAsync()` calls.
   * **Verification:** Added a deterministic NUnit regression test (`CleanupTask_ReleasesCleanupGateWhenTryReadReturnsFalse`) verified to deadlock without the fix and pass in ~300 ms with the fix.

2. **Npgsql — 8 Silently Dropped `ConnectorId` Structured-Log Arguments (`FE0443`)**
   * **PR:** [npgsql/npgsql#6784](https://github.com/npgsql/npgsql/pull/6784)
   * **Finding:** Eight `LoggerExtensions.Log*(..., Id)` calls in `NpgsqlConnector.cs` and `NpgsqlDataReader.cs` passed `Id` / `Connector.Id` with 0 template placeholders, boxing `Id` into `object[]` and silently discarding it from both formatted messages and structured log state.
   * **Fix:** Converted all 8 call sites to `[LoggerMessage]` methods in `LogMessages.cs` with `int ConnectorId` + regression test in `LoggingTests.cs`.

3. **FusionCache — 3 Disposal & Cancellation Bugs (`FE0434`, `FE0506`) — All Merged**
   * **`StripedAsyncKeyedMemoryLocker.Dispose()` no-op (`FE0434`) — Merged:** [ZiggyCreatures/FusionCache#678](https://github.com/ZiggyCreatures/FusionCache/issues/678) · [PR #679](https://github.com/ZiggyCreatures/FusionCache/pull/679) (**Merged** upstream) — `Dispose()` was empty and never disposed `_locker` (`StripedAsyncKeyedLocker<string>`, 4,049 `SemaphoreSlim` stripes by default). Added idempotent `_locker?.Dispose()` matching `AsyncKeyedMemoryLocker` + regression test.
   * **`MemoryDistributedLocker` missing `IDisposable` (`FE0434`) — Merged:** [ZiggyCreatures/FusionCache#680](https://github.com/ZiggyCreatures/FusionCache/issues/680) · [PR #681](https://github.com/ZiggyCreatures/FusionCache/pull/681) (**Merged** upstream) — Implemented `public void Dispose()` (compacting and disposing `_lockCache`) without declaring `: IDisposable`, preventing `using` statements and `ServiceProvider` automatic disposal. Added `, IDisposable` + DI disposal regression test.
   * **`ChaosSerializer` drops `CancellationToken` (`FE0506`) — Merged:** [ZiggyCreatures/FusionCache#682](https://github.com/ZiggyCreatures/FusionCache/issues/682) · [PR #683](https://github.com/ZiggyCreatures/FusionCache/pull/683) (**Merged** upstream) — `SerializeAsync` and `DeserializeAsync` called `MaybeChaosAsync()` without forwarding `token`, preventing chaos delays from honoring cancellation. Forwarded `token` + regression test.


4. **Azure Cosmos DB .NET SDK — 3 Cancellation, Resource-Leak & `ValueTask` Bugs (`FE0506`, `FE0419`, `FE0507`)**
   * **`CosmosHttpClientCore.SendHttpHelperAsync` retry backoff drops `CancellationToken` (`FE0506`):** [Azure/azure-cosmos-dotnet-v3#6293](https://github.com/Azure/azure-cosmos-dotnet-v3/issues/6293) · [PR #6298](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6298) — `await Task.Delay(delayForNextRequest)` omitted `cancellationToken`, sleeping through caller cancellation for the full retry delay.
   * **`ReadManyQueryHelper.ReadManyTaskHelperAsync` drops `CancellationToken` & leaks `SemaphoreSlim` (`FE0506`, `FE0419`):** [Azure/azure-cosmos-dotnet-v3#6294](https://github.com/Azure/azure-cosmos-dotnet-v3/issues/6294) · [PR #6299](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6299) — Both `await semaphore.WaitAsync()` calls omitted `cancellationToken` and the locally created `SemaphoreSlim` was never disposed.
   * **`ThinClientStoreClient.PrepareRequestForProxyAsync` calls `.Result` on unguarded `ValueTask<HttpRequestMessage>` (`FE0507`):** [Azure/azure-cosmos-dotnet-v3#6296](https://github.com/Azure/azure-cosmos-dotnet-v3/issues/6296) · [PR #6301](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6301) — Synchronously blocked on `base.PrepareRequestMessageAsync(request, physicalAddress).Result` inside an `async ValueTask<HttpRequestMessage>` method, deadlocking under a single-threaded `SynchronizationContext`.
---

## Ferrous Precision Improvements Surfaced

Every false positive discovered during the 16-repo sweep was fixed and locked down with regression tests:

| Rule | Pattern Surfaced | Source Repo(s) | Shipped In |
| --- | --- | --- | --- |
| `FE0436` | Early-return/throw base-case guards before tail recursion | Polly, Markdig | `v3.3.1` |
| `FE0436` | `nameof(Property)` inside property accessor (`INameOfOperation`) | Orleans | `v3.3.1` |
| `FE0439` | Immediately sliced pooled views (`arr.AsMemory()[..len]`, `.Slice(...)`) | Garnet | `v3.3.1` |
| `FE0507` | `task.Preserve().GetAwaiter().GetResult()` | Polly | `v3.3.1` |
| `FE0507` | Early-return completion guard (`if (!vt.IsCompletedSuccessfully) return;`) | Quartz.NET | `v3.3.1` |
| `FE0507` | `foreach` tuple-deconstruction reset (`IDeconstructionAssignmentOperation`) | YARP | `v3.3.2` |
| `FE0507` | `out var vt` reassignment in loops (`RefKind.Out` + `IDeclarationExpressionOperation`) | Kestrel | `v3.3.2` |
| `FE0507` | `else` branch of `if (!vt.IsCompletedSuccessfully)` | Kestrel | `v3.3.2` |
| `FE0204` | Concrete `Dictionary<K, V>.Remove(...)` in `foreach` + multi-stmt mutate-then-`break` | EF Core, Orleans, Kestrel | `v3.3.2` |
| `FE0502` | Lock released in `try/finally` (`ControlFlowBranch.FinallyRegions`) before subsequent `await` | Azure Cosmos DB .NET SDK | `v3.4.0` |
| `FE0204` | Field-backed collection mutated on a different receiver instance (`this._x` vs `cloned._x`) | Azure Cosmos DB .NET SDK | `v3.4.0` |
| `FE0434` | `SemaphoreSlim` without `AvailableWaitHandle` + `Dispose()` helper-method delegation | Azure Cosmos DB .NET SDK | `v3.4.0` |
| `FE0408` | Awaited `Task.WhenAny(...)` / `Task.WhenAny(...).ConfigureAwait(...)` winning-task discard | FusionCache | `v3.4.3` |
| `FE0439` | 0-arg `ArrayPool` `.AsSpan()` consumed exclusively by `MemoryMarshal.GetReference(...)` | FusionCache | `v3.4.3` |
| `FE0504` | `using` + `return` inside an `async` lambda nested in a non-`async` outer method | Azure Cosmos DB .NET SDK | `v3.8.0` |
| `FE0202` | Reference-type receiver also passed as `out` parameter (`x.TryGetValue(k, out x)`) | Azure Cosmos DB .NET SDK | `v3.8.0` |
| `FE0442` | Unmanaged pointer ownership transfer via `out`/`ref` parameter (`bytes = nativeBytes`) | Azure Cosmos DB .NET SDK | `v3.8.0` |
| `FE0419` | Branch-sensitive `ConcurrentDictionary.TryAdd` loser-dispose (`if (!dict.TryAdd(k, x)) x.Dispose();`) | Azure Cosmos DB .NET SDK | `v3.8.0` |
| `FE0419` | `HttpClient` `HttpResponseMessage` retry-loop overwrite leaks + `?.Dispose()` / `if (x != null)` CFG null-branch tracking | Confluent Kafka .NET SDK | `v3.8.0` |
| `FE0442` | `GCHandle.ToIntPtr(gch)` ownership transfer to native callbacks | Confluent Kafka .NET SDK | `v3.8.0` |
