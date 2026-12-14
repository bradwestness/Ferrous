using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Faultline;
using Faultline.AspNetCore;
using Faultline.Network;
using Faultline.Testing;
using Ferrous.AspNetCore;
using Ferrous.Concurrency;
using Ferrous.Http;
using Ferrous.Results;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class AspNetCoreKestrelSimTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed record OrderDto(int Id, string Item, int Quantity);

    [Fact]
    public void FerrousAspNetCore_OverFaultlineTransport_MapsResultOptionProblemDetailsAndPartitions()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                SimHost apiHost = sim.AddHost("orders-api");
                SimHost clientHost = sim.AddHost("orders-client");

                using var store = new AsyncMutex<Dictionary<int, OrderDto>>(new Dictionary<int, OrderDto>
                {
                    [1] = new OrderDto(1, "bolt", 5),
                });

                using ServiceProvider provider = BuildTransportServices(apiHost);
                IConnectionListenerFactory factory = provider.GetRequiredService<IConnectionListenerFactory>();
                await using IConnectionListener listener = await factory.BindAsync(
                    new IPEndPoint(IPAddress.Loopback, 8080),
                    CancellationToken.None);

                using var serverCts = new CancellationTokenSource();
                Task serverLoop = RunOrdersServerAsync(sim, apiHost, listener, provider, store, serverCts.Token);

                try
                {
                    Task clientTask = sim.Engine.StartHostTask(clientHost, async () =>
                    {
                        using var handler = new SimHttpMessageHandler(sim);
                        using var http = new HttpClient(handler)
                        {
                            BaseAddress = new Uri("http://orders-api:8080"),
                            Timeout = TimeSpan.FromSeconds(5),
                        };

                        // 1. Option.Some -> 200 OK JSON via FerrousResultEndpointFilter
                        Result<OrderDto, HttpError> found = await http.GetResultAsync<OrderDto>("/orders/1");
                        Assert.True(found.TryGetOk(out OrderDto? order));
                        Assert.Equal("bolt", order!.Item);
                        Assert.Equal(5, order.Quantity);

                        // 2. Option.None -> 404 Not Found via FerrousResultEndpointFilter
                        Result<OrderDto, HttpError> missing = await http.GetResultAsync<OrderDto>("/orders/999");
                        Assert.True(missing.TryGetErr(out HttpError missingErr));
                        Assert.True(missingErr.TryGetHttpStatus(out int missingCode, out _, out _));
                        Assert.Equal(StatusCodes.Status404NotFound, missingCode);

                        // 3. Result.Err -> 422 RFC 7807 ProblemDetails via FerrousResultEndpointFilter
                        Result<OrderDto, HttpError> invalid = await http.PostResultAsync<OrderDto, OrderDto>(
                            "/orders",
                            new OrderDto(2, "", 0));
                        Assert.True(invalid.TryGetErr(out HttpError invalidErr));
                        Assert.True(invalidErr.TryGetHttpStatus(out int invalidCode, out _, out string? problemBody));
                        Assert.Equal(StatusCodes.Status422UnprocessableEntity, invalidCode);
                        Assert.Contains("quantity must be positive", problemBody, StringComparison.OrdinalIgnoreCase);

                        // 4. Concurrent valid POSTs serialized through AsyncMutex<T>
                        Task<Result<OrderDto, HttpError>>[] posts = Enumerable.Range(10, 4)
                            .Select(id => sim.Engine.StartHostTask(clientHost, () =>
                                http.PostResultAsync<OrderDto, OrderDto>(
                                    "/orders",
                                    new OrderDto(id, $"part-{id}", id))))
                            .ToArray();

                        Result<OrderDto, HttpError>[] postResults = await Task.WhenAll(posts);
                        foreach (Result<OrderDto, HttpError> r in postResults)
                        {
                            Assert.True(r.IsOk);
                        }

                        // 5. Network partition -> NetworkError or Timeout, then heal -> 200 OK
                        sim.Network.Partition("orders-client", "orders-api");
                        Result<OrderDto, HttpError> partitioned = await http.GetResultAsync<OrderDto>("/orders/10");
                        Assert.True(partitioned.TryGetErr(out HttpError netErr));
                        Assert.True(netErr.IsNetworkError || netErr.IsTimeout);

                        sim.Network.HealAll();
                        Result<OrderDto, HttpError> healed = await http.GetResultAsync<OrderDto>("/orders/10");
                        Assert.True(healed.TryGetOk(out OrderDto? healedOrder));
                        Assert.Equal("part-10", healedOrder!.Item);
                    });

                    await clientTask;

                    using AsyncMutexGuard<Dictionary<int, OrderDto>> verifyGuard = await store.LockAsync();
                    Assert.Equal(5, verifyGuard.Value.Count);
                }
                finally
                {
                    await serverCts.CancelAsync();
                    await listener.UnbindAsync(CancellationToken.None);
                    await serverLoop;
                }
            });
    }

    [Fact]
    public void FerrousAspNetCore_OverFaultlineTransport_SweepCancellation_NeverLeaksServerMutex()
    {
        AsyncMutex<Dictionary<int, OrderDto>>? sharedStore = null;

        SimFaultSweepResult result = SimRunner.SweepCancellation(
            async (sim, ct) =>
            {
                SimHost apiHost = sim.AddHost("cancel-api");
                SimHost clientHost = sim.AddHost("cancel-client");
                sharedStore = new AsyncMutex<Dictionary<int, OrderDto>>(new Dictionary<int, OrderDto>
                {
                    [1] = new OrderDto(1, "gear", 3),
                });

                using ServiceProvider provider = BuildTransportServices(apiHost);
                IConnectionListenerFactory factory = provider.GetRequiredService<IConnectionListenerFactory>();
                await using IConnectionListener listener = await factory.BindAsync(
                    new IPEndPoint(IPAddress.Loopback, 8080),
                    CancellationToken.None);

                using var serverCts = new CancellationTokenSource();
                Task serverLoop = RunOrdersServerAsync(sim, apiHost, listener, provider, sharedStore, serverCts.Token);

                try
                {
                    Task clientTask = sim.Engine.StartHostTask(clientHost, async () =>
                    {
                        using var handler = new SimHttpMessageHandler(sim);
                        using var http = new HttpClient(handler)
                        {
                            BaseAddress = new Uri("http://cancel-api:8080"),
                            Timeout = TimeSpan.FromSeconds(5),
                        };

                        Result<OrderDto, HttpError> first = await http.GetResultAsync<OrderDto>("/orders/1", cancellationToken: ct);
                        Assert.True(first.TryGetOk(out OrderDto? dto));
                        Assert.Equal("gear", dto!.Item);

                        Result<OrderDto, HttpError> posted = await http.PostResultAsync<OrderDto, OrderDto>(
                            "/orders",
                            new OrderDto(2, "spring", 4),
                            cancellationToken: ct);
                        Assert.True(posted.IsOk);
                    });

                    await clientTask;
                }
                finally
                {
                    await serverCts.CancelAsync();
                    await listener.UnbindAsync(CancellationToken.None);
                    await serverLoop;
                }
            },
            _ =>
            {
                Assert.NotNull(sharedStore);
                Assert.True(sharedStore!.TryLock(out AsyncMutexGuard<Dictionary<int, OrderDto>> probe), "Server AsyncMutex permit leaked after SweepCancellation!");
                probe.Dispose();
                sharedStore.Dispose();
            },
            seed: 31);

        Assert.True(result.TestedPoints >= 2);
    }

    [Fact]
    public void FerrousAspNetCore_OverFaultlineTransport_BitForBitDeterministicReplay()
    {
        string trace = SimRunner.AssertDeterministic(
            seed: 5150UL,
            async sim =>
            {
                SimHost apiHost = sim.AddHost("det-api");
                SimHost clientHost = sim.AddHost("det-client");
                using var store = new AsyncMutex<Dictionary<int, OrderDto>>(new Dictionary<int, OrderDto>
                {
                    [1] = new OrderDto(1, "rivet", 9),
                });

                using ServiceProvider provider = BuildTransportServices(apiHost);
                IConnectionListenerFactory factory = provider.GetRequiredService<IConnectionListenerFactory>();
                await using IConnectionListener listener = await factory.BindAsync(
                    new IPEndPoint(IPAddress.Loopback, 8080),
                    CancellationToken.None);

                using var serverCts = new CancellationTokenSource();
                Task serverLoop = RunOrdersServerAsync(sim, apiHost, listener, provider, store, serverCts.Token);
                var log = new List<string>();

                try
                {
                    Task clientTask = sim.Engine.StartHostTask(clientHost, async () =>
                    {
                        using var handler = new SimHttpMessageHandler(sim);
                        using var http = new HttpClient(handler)
                        {
                            BaseAddress = new Uri("http://det-api:8080"),
                            Timeout = TimeSpan.FromSeconds(5),
                        };

                        Task[] workers = Enumerable.Range(1, 3).Select(id => sim.Engine.StartHostTask(clientHost, async () =>
                        {
                            Result<OrderDto, HttpError> post = await http.PostResultAsync<OrderDto, OrderDto>(
                                "/orders",
                                new OrderDto(id + 10, $"item-{id}", id));
                            log.Add(post.Match(
                                onOk: o => $"post:{o.Id}:{o.Item}",
                                onErr: e => $"post-err:{e}"));

                            Result<OrderDto, HttpError> get = await http.GetResultAsync<OrderDto>($"/orders/{id + 10}");
                            log.Add(get.Match(
                                onOk: o => $"get:{o.Id}:{o.Quantity}",
                                onErr: e => $"get-err:{e}"));
                        })).ToArray();

                        await Task.WhenAll(workers);
                    });

                    await clientTask;
                    return string.Join("|", log);
                }
                finally
                {
                    await serverCts.CancelAsync();
                    await listener.UnbindAsync(CancellationToken.None);
                    await serverLoop;
                }
            },
            runs: 4);

        Assert.NotEmpty(trace);
    }

    private static ServiceProvider BuildTransportServices(SimHost apiHost)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddProblemDetails();
        services.AddFaultlineTransport(apiHost);
        return services.BuildServiceProvider();
    }

    private static Task RunOrdersServerAsync(
        SimWorld sim,
        SimHost apiHost,
        IConnectionListener listener,
        IServiceProvider services,
        AsyncMutex<Dictionary<int, OrderDto>> store,
        CancellationToken ct)
    {
        var filter = new FerrousResultEndpointFilter(StatusCodes.Status422UnprocessableEntity);
        var activeHandlers = new List<Task>();

        return sim.Engine.StartHostTask(apiHost, async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                ConnectionContext? conn = await listener.AcceptAsync(ct);
                if (conn is null)
                {
                    break;
                }

                activeHandlers.Add(sim.Engine.StartHostTask(apiHost, async () =>
                {
                    await using (conn)
                    {
                        await HandleConnectionAsync(sim, conn, services, filter, store, ct);
                    }
                }));
            }

            if (activeHandlers.Count > 0)
            {
                await Task.WhenAll(activeHandlers);
            }
        });
    }

    private static async Task HandleConnectionAsync(
        SimWorld sim,
        ConnectionContext conn,
        IServiceProvider services,
        FerrousResultEndpointFilter filter,
        AsyncMutex<Dictionary<int, OrderDto>> store,
        CancellationToken ct)
    {
        try
        {
            (string method, string path, byte[] body)? request = await ReadHttpRequestAsync(conn, ct);
            if (request is null)
            {
                return;
            }

            var httpContext = new DefaultHttpContext
            {
                RequestServices = services,
            };
            httpContext.Request.Method = request.Value.method;
            httpContext.Request.Path = request.Value.path;
            httpContext.Request.Body = new MemoryStream(request.Value.body);
            using var responseStream = new MemoryStream();
            httpContext.Response.Body = responseStream;

            var filterContext = new DefaultEndpointFilterInvocationContext(httpContext);
            object? endpointOutcome = await filter.InvokeAsync(
                filterContext,
                async _ => await DispatchEndpointAsync(sim, request.Value.method, request.Value.path, request.Value.body, store, ct));

            if (endpointOutcome is IResult httpResult)
            {
                await httpResult.ExecuteAsync(httpContext);
            }

            byte[] responseBytes = responseStream.ToArray();
            string contentType = string.IsNullOrEmpty(httpContext.Response.ContentType)
                ? "application/json"
                : httpContext.Response.ContentType;
            int statusCode = httpContext.Response.StatusCode;
            string header = string.Create(
                CultureInfo.InvariantCulture,
                $"HTTP/1.1 {statusCode} {GetReasonPhrase(statusCode)}\r\nContent-Type: {contentType}\r\nContent-Length: {responseBytes.Length}\r\nConnection: close\r\n\r\n");

            await conn.Transport.Output.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
            if (responseBytes.Length > 0)
            {
                await conn.Transport.Output.WriteAsync(responseBytes, ct);
            }

            _ = await conn.Transport.Output.FlushAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown or client cancellation.
        }
        catch (IOException)
        {
            // Client closed connection early under partition/cancellation.
        }
    }

    private static async ValueTask<object?> DispatchEndpointAsync(
        SimWorld sim,
        string method,
        string path,
        byte[] body,
        AsyncMutex<Dictionary<int, OrderDto>> store,
        CancellationToken ct)
    {
        if (method.Equals("GET", StringComparison.OrdinalIgnoreCase)
            && path.StartsWith("/orders/", StringComparison.Ordinal)
            && int.TryParse(path.AsSpan("/orders/".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            await sim.DelayAsync(TimeSpan.FromMilliseconds(1), ct);
            using AsyncMutexGuard<Dictionary<int, OrderDto>> guard = await store.LockAsync(ct);
            return guard.Value.TryGetValue(id, out OrderDto? dto)
                ? Option.Some(dto)
                : Option.None<OrderDto>();
        }

        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase)
            && path.Equals("/orders", StringComparison.Ordinal))
        {
            OrderDto? payload = JsonSerializer.Deserialize<OrderDto>(body, WebJson);
            if (payload is null || payload.Quantity <= 0 || string.IsNullOrWhiteSpace(payload.Item))
            {
                return Result.Err<OrderDto, string>("Order quantity must be positive and item must be non-empty.");
            }

            await sim.DelayAsync(TimeSpan.FromMilliseconds(1), ct);
            using AsyncMutexGuard<Dictionary<int, OrderDto>> guard = await store.LockAsync(ct);
            guard.Value[payload.Id] = payload;
            return Result.Ok<OrderDto, string>(payload);
        }

        return TypedResults.NotFound();
    }

    private static async Task<(string Method, string Path, byte[] Body)?> ReadHttpRequestAsync(
        ConnectionContext conn,
        CancellationToken ct)
    {
        using var accumulated = new MemoryStream();
        int headerEnd = -1;
        int contentLength = 0;

        while (true)
        {
            System.IO.Pipelines.ReadResult readResult = await conn.Transport.Input.ReadAsync(ct);
            ReadOnlySequence<byte> buffer = readResult.Buffer;
            if (!buffer.IsEmpty)
            {
                byte[] chunk = buffer.ToArray();
                accumulated.Write(chunk, 0, chunk.Length);
            }

            conn.Transport.Input.AdvanceTo(buffer.End);

            byte[] data = accumulated.ToArray();
            if (headerEnd < 0)
            {
                ReadOnlySpan<byte> delimiter = "\r\n\r\n"u8;
                int idx = data.AsSpan().IndexOf(delimiter);
                if (idx >= 0)
                {
                    headerEnd = idx + 4;
                    string headerText = Encoding.ASCII.GetString(data, 0, idx);
                    foreach (string line in headerText.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = int.TryParse(
                                line.AsSpan("Content-Length:".Length).Trim(),
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out contentLength);
                        }
                    }
                }
            }

            if (headerEnd >= 0 && data.Length >= headerEnd + contentLength)
            {
                string headerBlock = Encoding.ASCII.GetString(data, 0, headerEnd - 4);
                string requestLine = headerBlock.Split("\r\n")[0];
                string[] parts = requestLine.Split(' ');
                if (parts.Length < 2)
                {
                    return null;
                }

                byte[] body = contentLength > 0
                    ? data.AsSpan(headerEnd, contentLength).ToArray()
                    : [];
                return (parts[0], parts[1], body);
            }

            if (readResult.IsCompleted)
            {
                return null;
            }
        }
    }

    private static string GetReasonPhrase(int statusCode) => statusCode switch
    {
        StatusCodes.Status200OK => "OK",
        StatusCodes.Status400BadRequest => "Bad Request",
        StatusCodes.Status404NotFound => "Not Found",
        StatusCodes.Status422UnprocessableEntity => "Unprocessable Entity",
        _ => "Status",
    };
}
