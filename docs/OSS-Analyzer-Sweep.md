# Zero-Touch External OSS Analyzer Sweep

Ferrous's concurrency, ownership, memory-safety, and pedantic analyzers (`FE02xx`, `FE04xx`, `FE05xx`) work on **plain, unannotated C#**—no Ferrous attributes or package references required.

To validate stability (`0 AD0001` crashes) and precision across real-world .NET codebases, Ferrous runs out-of-tree, zero-touch sweeps (`dotnet fe check <Project.csproj> --warn-only --sarif out.sarif`) against external open-source repositories without modifying their `.csproj` files.

> **Want to harden your own repo with Ferrous?** See the step-by-step [[Maintainer Hardening Guide|Maintainer-Hardening-Guide]] (and [[CLI Tool|CLI-Tool]] for all `dotnet fe check` / `audit` flags). *(For `dotnet/aspnetcore` Kestrel on `release/11.0`, run `dotnet msbuild eng/tools/GenerateFiles/GenerateFiles.csproj /t:GenerateDirectoryBuildFiles` first.)*

---

## Upstream Bugs Found & Contributed

| Repository | Rule(s) | Bug Found | Tracking | Status |
|---|---|---|---|---|
| **Microsoft Garnet** | `FE0502` | `VectorManager.RunCleanupTaskAsync` acquired `cleanupGate.WaitAsync()` before a `continue` outside `try/finally`, permanently leaking the semaphore and deadlocking `PauseCleanupAsync()`. | [Issue #2455](https://github.com/microsoft/garnet/issues/2455) · [PR #2456](https://github.com/microsoft/garnet/pull/2456) | **Merged** |
| **Npgsql** | `FE0443` | 8 `LoggerExtensions.Log*(..., Id)` calls passed `ConnectorId` with 0 template placeholders, silently dropping it from formatted messages and structured state. | [PR #6784](https://github.com/npgsql/npgsql/pull/6784) | Open |
| **FusionCache** | `FE0434` | `StripedAsyncKeyedMemoryLocker.Dispose()` was an empty no-op that never disposed `_locker` (4,049 `SemaphoreSlim` stripes). | [Issue #678](https://github.com/ZiggyCreatures/FusionCache/issues/678) · [PR #679](https://github.com/ZiggyCreatures/FusionCache/pull/679) | **Merged** |
| **FusionCache** | `FE0434` | `MemoryDistributedLocker` implemented `public void Dispose()` without declaring `: IDisposable`, preventing `using` and DI container disposal. | [Issue #680](https://github.com/ZiggyCreatures/FusionCache/issues/680) · [PR #681](https://github.com/ZiggyCreatures/FusionCache/pull/681) | **Merged** |
| **FusionCache** | `FE0506` | `ChaosSerializer.SerializeAsync` / `DeserializeAsync` called `MaybeChaosAsync()` without forwarding `CancellationToken`. | [Issue #682](https://github.com/ZiggyCreatures/FusionCache/issues/682) · [PR #683](https://github.com/ZiggyCreatures/FusionCache/pull/683) | **Merged** |
| **Azure Cosmos DB SDK** | `FE0506` | `CosmosHttpClientCore.SendHttpHelperAsync` retry backoff `await Task.Delay(delayForNextRequest)` dropped `CancellationToken`. | [Issue #6293](https://github.com/Azure/azure-cosmos-dotnet-v3/issues/6293) · [PR #6298](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6298) | Open |
| **Azure Cosmos DB SDK** | `FE0506`, `FE0419` | `ReadManyQueryHelper.ReadManyTaskHelperAsync` dropped `CancellationToken` on both `semaphore.WaitAsync()` calls and leaked the local `SemaphoreSlim`. | [Issue #6294](https://github.com/Azure/azure-cosmos-dotnet-v3/issues/6294) · [PR #6299](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6299) | Open |
| **Azure Cosmos DB SDK** | `FE0507` | `ThinClientStoreClient.PrepareRequestForProxyAsync` blocked synchronously on `base.PrepareRequestMessageAsync(...).Result` inside an `async ValueTask<HttpRequestMessage>` method. | [Issue #6296](https://github.com/Azure/azure-cosmos-dotnet-v3/issues/6296) · [PR #6301](https://github.com/Azure/azure-cosmos-dotnet-v3/pull/6301) | Open |
| **Confluent Kafka SDK** | `FE0442` | `SafeKafkaHandle.Produce` & `marshalHeaders` allocated pinned `GCHandle`s outside `try/finally` and left `headers_new` unfreed on error paths, permanently pinning payload arrays on bad headers. | [Issue #2696](https://github.com/confluentinc/confluent-kafka-dotnet/issues/2696) · [PR #2697](https://github.com/confluentinc/confluent-kafka-dotnet/pull/2697) | Open |
| **Confluent Kafka SDK** | `FE0419` | `RestService.SendRequest` overwrote retriable `HttpResponseMessage` instances across retries without calling `Dispose()` (also fixed `maxRetries == 0` NRE and post-final-attempt backoff). | [Issue #2698](https://github.com/confluentinc/confluent-kafka-dotnet/issues/2698) · [PR #2699](https://github.com/confluentinc/confluent-kafka-dotnet/pull/2699) | **Merged** |
| **Azure Service Bus SDK** | `FE0436` | `CreateTopicOptions.Equals(object)` cast `obj as TopicProperties` instead of `CreateTopicOptions`, recursing infinitely into itself (`StackOverflowException` on any `Equals(object)` call). | [Issue #65564](https://github.com/Azure/azure-sdk-for-net/issues/65564) · [PR #65565](https://github.com/Azure/azure-sdk-for-net/pull/65565) | Open |
| **Microsoft.Azure.StackExchangeRedis** | `FE0500` | `TokenManager.ReauthenticateConnectionsAsync` mutated `bool allServersReauthenticated` unsafely across concurrent `Task.Run` tasks (alongside the lost-start heartbeat timer race). | [Issue #103](https://github.com/Azure/Microsoft.Azure.StackExchangeRedis/issues/103) · [PR #104](https://github.com/Azure/Microsoft.Azure.StackExchangeRedis/pull/104) → [PR #111](https://github.com/Azure/Microsoft.Azure.StackExchangeRedis/pull/111) | **Merged** |
| **StackExchange.Redis** | `FE0505`, `FE0419` | `PhysicalConnection.OnBridgeHeartbeat()` invoked `Shutdown()` while holding `lock (_writtenAwaitingResponse)` (lock-order cycle with `QuitAllServers()`'s `lock (servers)`), and `TaskExtensions.TimeoutAfter` leaked its `CancellationTokenSource` on every call. | [Issue #3453](https://github.com/seredis/StackExchange.Redis/issues/3453) · [PR #3454](https://github.com/seredis/StackExchange.Redis/pull/3454) | **Merged** |
| **Microsoft.Data.SqlClient** | `FE0419` | `SqlConnectionFactory.TryGetConnection` leaked `CancellationTokenSource` when `ConnectionTimeout * 1000` overflowed `int` (> 2,147,483 s) in `CancelAfter` (and armed `CancelAfter` after scheduling completion). | [Issue #5240](https://github.com/dotnet/SqlClient/issues/5240) · [PR #5241](https://github.com/dotnet/SqlClient/pull/5241) | Open |
| **Microsoft.Data.SqlClient** | `FE0506` | `SslOverTdsStream.WriteAsync` dropped `CancellationToken` on `_stream.FlushAsync()`. | [Issue #5242](https://github.com/dotnet/SqlClient/issues/5242) · [PR #5243](https://github.com/dotnet/SqlClient/pull/5243) | Open |
| **Microsoft.Data.SqlClient** | `FE0419` | `SniCommon.ValidateSslServerCertificate` and `VirtualSecureModeEnclaveProviderBase` allocated undisposed `X509Chain` instances (and `SniCommon` had a duplicate `{0}` SNI trace format placeholder). | [Issue #5248](https://github.com/dotnet/SqlClient/issues/5248) · [PR #5249](https://github.com/dotnet/SqlClient/pull/5249) | **Merged** |

---

## 21-Repository Corpus Results

All 21 repositories below built cleanly with **0 `AD0001` analyzer crashes** across `netstandard2.0`, `net8.0`, `net9.0`, `net10.0`, and `net11.0`:
| Repository | Project(s) Swept | TFM | Total `FE*` | `AD0001` |
|---|---|---|---:|---:|
| **Polly** (`App-vNext/Polly`) | `Polly.Core` | `net10.0` | 50 | 0 |
| **Markdig** (`xoofx/markdig`) | `Markdig` | `net10.0` | 288 | 0 |
| **Microsoft Garnet** (`microsoft/garnet`) | `Garnet.server` | `net10.0` | 2,041 | 0 |
| **Npgsql** (`npgsql/npgsql`) | `Npgsql` | `net10.0` | 769 | 0 |
| **Microsoft Orleans** (`dotnet/orleans`) | `Orleans.Runtime` | `net11.0` | 399 | 0 |
| **Quartz.NET** (`quartznet/quartznet`) | `Quartz` | `net11.0` | 725 | 0 |
| **Akka.NET** (`akkadotnet/akka.net`) | `Akka` | `net10.0` | 363 | 0 |
| **MassTransit** (`MassTransit/MassTransit`) | `MassTransit` | `net10.0` | 665 | 0 |
| **YARP** (`dotnet/yarp`) | `Yarp.ReverseProxy` | `net10.0` | 148 | 0 |
| **EF Core** (`dotnet/efcore`) | `EFCore` (`release/11.0`) | `net11.0` | 2,181 | 0 |
| **Kestrel** (`dotnet/aspnetcore`) | `Kestrel.Core` + `Transport.Sockets` | `net11.0` | 610 | 0 |
| **gRPC for .NET** (`grpc/grpc-dotnet`) | `Grpc.Net.Client` | `net10.0` | 102 | 0 |
| **RabbitMQ.Client** (`rabbitmq/rabbitmq-dotnet-client`) | `RabbitMQ.Client` | `net8.0` | 314 | 0 |
| **LiteDB** (`mbdavid/LiteDB`) | `LiteDB` | `netstandard2.0` | 469 | 0 |
| **Azure Cosmos DB SDK** (`Azure/azure-cosmos-dotnet-v3`) | `Microsoft.Azure.Cosmos` + `Direct` (`3.65.0`) | `netstandard2.0` | 1,484 | 0 |
| **FusionCache** (`ZiggyCreatures/FusionCache`) | All 15 `src/` projects | `netstandard2.0`–`net10.0` | 249 | 0 |
| **Confluent Kafka SDK** (`confluentinc/confluent-kafka-dotnet`) | All 13 `src/` projects | `netstandard2.0`–`net10.0` | 971 | 0 |
| **Azure Service Bus SDK** (`Azure/azure-sdk-for-net`) | `Azure.Messaging.ServiceBus` (`7.22.0-beta.1`) | `netstandard2.0`–`net10.0` | 278 | 0 |
| **StackExchange.Redis** (`StackExchange/StackExchange.Redis`) | `StackExchange.Redis` + `RESPite` | `net10.0` | 837 | 0 |
| **Microsoft.Azure.StackExchangeRedis** (`Azure/Microsoft.Azure.StackExchangeRedis`) | `Microsoft.Azure.StackExchangeRedis` | `net10.0` | 61 | 0 |
| **Microsoft.Data.SqlClient** (`dotnet/SqlClient`) | `SqlClient` + `Extensions.Azure` + `AKV` | `net10.0` | 1,545 | 0 |

**Targeted annotation probes (`FE0205`, `FE0413`/`FE0422`):** Re-swept 8 repos (~6,900 diagnostics, `0 AD0001`) with `[MustUse]` on 9 `Npgsql`/`Garnet` disposable guard structs (`0` FPs) and `[NoAlloc]` on 12 `Npgsql` open-generic `PoolingAsyncValueTaskMethodBuilder<>` methods and 20 `Markdig` `StringSlice` methods (`0` FPs after exempting cold `throw`, `[Conditional]`, `[DoesNotReturn]`, and self-recursive `FE0422` chains).

---

## Analyzer Improvements & Hardening Driven by Sweeps

Every false positive and detection gap discovered across the 21-repo corpus was fixed and locked down with exact-span regression tests:

| Rule | Pattern / Capability | Source Repo(s) | Shipped In |
|---|---|---|---|
| `FE0436` | Early-return/throw base-case guards before tail recursion; `nameof(Property)` (`INameOfOperation`) | Polly, Markdig, Orleans | `v3.3.1` |
| `FE0439` | Immediately sliced pooled views (`arr.AsMemory()[..len]`, `.Slice(...)`) | Garnet | `v3.3.1` |
| `FE0507` | `task.Preserve().GetAwaiter().GetResult()`; early-return `IsCompletedSuccessfully` guards | Polly, Quartz.NET | `v3.3.1` |
| `FE0507` | `foreach` tuple-deconstruction reset; `out var vt` loop reassignment; `else` branch guard | YARP, Kestrel | `v3.3.2` |
| `FE0204` | Concrete `Dictionary<K, V>.Remove(...)` in `foreach` + multi-stmt mutate-then-`break` | EF Core, Orleans, Kestrel | `v3.3.2` |
| `FE0502` | Lock released in `try/finally` (`ControlFlowBranch.FinallyRegions`) before subsequent `await` | Azure Cosmos DB SDK | `v3.4.0` |
| `FE0204` | Field-backed collection mutated on a different receiver instance (`this._x` vs `cloned._x`) | Azure Cosmos DB SDK | `v3.4.0` |
| `FE0434` | `SemaphoreSlim` without `AvailableWaitHandle` + `Dispose()` helper-method delegation | Azure Cosmos DB SDK | `v3.4.0` |
| `FE0408` | Awaited `Task.WhenAny(...)` / `Task.WhenAny(...).ConfigureAwait(...)` winning-task discard | FusionCache | `v3.4.3` |
| `FE0439` | 0-arg `ArrayPool` `.AsSpan()` consumed exclusively by `MemoryMarshal.GetReference(...)` | FusionCache | `v3.4.3` |
| `FE0504` | `using` + `return` inside an `async` lambda nested in a non-`async` outer method | Azure Cosmos DB SDK | `v3.8.0` |
| `FE0202` | Reference-type receiver also passed as `out` parameter (`x.TryGetValue(k, out x)`) | Azure Cosmos DB SDK | `v3.8.0` |
| `FE0442` | Pointer ownership transfer via `out`/`ref`; `GCHandle.ToIntPtr(gch)` native-callback transfer | Azure Cosmos DB SDK, Confluent Kafka SDK | `v3.8.0` |
| `FE0419` | Branch-sensitive `ConcurrentDictionary.TryAdd`; `HttpClient` `HttpResponseMessage` retry-loop overwrite leaks + `?.Dispose()` / `if (x != null)` CFG null-branch tracking | Azure Cosmos DB SDK, Confluent Kafka SDK | `v3.8.0` |
| `FE0419` | Interprocedural field/property/field-backed-collection ownership transfer (`Add`/`TryAdd`/`AddOrUpdate`/`GetOrAdd`/`Enqueue`/`Push`/indexer) | Azure Service Bus SDK | `v3.8.1` |
| `FE0419` | `ControlFlowBranch.FinallyRegions` disposal subtraction along CFG exit edges + ownership transfer via local aliases of external property/field-backed collections | Npgsql | `v3.8.2` |
| `FE0505` | Freshly allocated local receiver filtering (skips cross-instance edges from `this` locks into `new T()` instance locks while preserving same-instance and static cycles) | Npgsql | `v3.8.2` |
| `FE0442` | `GCHandle` ownership transfer into `new System.Buffers.MemoryHandle(...)` (preserving use-after-free detection on freed handles) | StackExchange.Redis (`RESPite`) | `v3.8.3` |
| `FE0439` | Write-only buffer resets (`Array.AsSpan().Clear()` / `.Fill(...)`, `Array.AsMemory().Span.Clear()`) on rented `ArrayPool<T>` arrays | Microsoft.Data.SqlClient | `v3.8.4` |
| `FE0408` | `Interlocked.Exchange` / `Interlocked.CompareExchange` discarding a previous `Task` / `Task<T>` reference during atomic slot swaps | Microsoft.Data.SqlClient | `v3.8.4` |
| `Ferrous.Tool` | Normalized relative `.csproj` / `.sln` target paths via `Path.GetFullPath(...)` before invoking `dotnet build` from the project directory | Microsoft.Data.SqlClient | `v3.8.4` |
| `FE0434` | Exempted timerless, unlinked `CancellationTokenSource` fields (keeping timer-ctor, `CancelAfter`, `CreateLinkedTokenSource`, and `WaitHandle` detection) and followed explicit `IDisposable.Dispose` / `IAsyncDisposable.DisposeAsync` implementations | StackExchange.Redis | `v3.8.5` |
