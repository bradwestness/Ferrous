using System.Net;
using System.Text;
using Faultline;
using Faultline.Network;
using Faultline.Testing;
using Ferrous.Http;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Simulation.Tests;

public sealed class InstantAndHttpSimTests
{
    private sealed record PingPayload(string Status, int Seq);

    [Fact]
    public void Instant_RewrittenStopwatchAndSimClockDrift_MonotonicAndExact()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(20),
            async sim =>
            {
                TimeSpan measuredFast = TimeSpan.Zero;
                TimeSpan measuredSlow = TimeSpan.Zero;

                sim.AddHost("neutral-clock", async _ =>
                {
                    Instant startRewritten = Instant.Now();
                    await sim.DelayAsync(TimeSpan.FromMinutes(5));
                    Instant endRewritten = Instant.Now();

                    Assert.Equal(TimeSpan.FromMinutes(5), startRewritten.Elapsed());
                    Assert.Equal(TimeSpan.FromMinutes(5), endRewritten - startRewritten);
                    Assert.Equal(Option<TimeSpan>.None, startRewritten.CheckedDurationSince(endRewritten));
                    Assert.Equal(TimeSpan.Zero, startRewritten.SaturatingDurationSince(endRewritten));
                });

                sim.AddHost("fast-clock", async host =>
                {
                    Instant startRewritten = Instant.Now();
                    Instant startProvider = Instant.Now(host.Clock);

                    await sim.DelayAsync(TimeSpan.FromMinutes(5));

                    Instant endRewritten = Instant.Now();
                    Instant endProvider = Instant.Now(host.Clock);

                    // Instant.Now() delegates to TimeProvider.System, which Faultline.Rewriter redirects
                    // to the current host's SimClock—so it observes the host's +1000 ppm clock drift too.
                    Assert.Equal(endProvider - startProvider, endRewritten - startRewritten);
                    measuredFast = endProvider - startProvider;
                    Assert.True(measuredFast > TimeSpan.FromMinutes(5));
                }, clockOffset: TimeSpan.FromSeconds(10), clockDriftPpm: +1000);

                sim.AddHost("slow-clock", async host =>
                {
                    Instant startProvider = Instant.Now(host.Clock);
                    await sim.DelayAsync(TimeSpan.FromMinutes(5));
                    Instant endProvider = Instant.Now(host.Clock);

                    measuredSlow = endProvider - startProvider;
                    Assert.True(measuredSlow < TimeSpan.FromMinutes(5));
                }, clockOffset: TimeSpan.FromSeconds(-10), clockDriftPpm: -1000);

                await sim.DelayAsync(TimeSpan.FromMinutes(6));

                Assert.True(measuredFast > measuredSlow);
            });
    }

    [Fact]
    public void FerrousHttp_SimNetwork_PartitionsCrashesAndTimeouts_ReturnTypedHttpErrors()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(25),
            async sim =>
            {
                int seq = 0;
                SimHost api = sim.AddHost("api", async host =>
                {
                    using SimListener listener = host.Listen(80);
                    while (!host.ShutdownToken.IsCancellationRequested)
                    {
                        SimStream conn;
                        try
                        {
                            conn = await listener.AcceptAsync(host.ShutdownToken);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }

                        _ = sim.Engine.StartHostTask(host, async () =>
                        {
                            using (conn)
                            {
                                byte[] buf = new byte[1024];
                                int read = await conn.ReadAsync(buf, host.ShutdownToken);
                                if (read == 0)
                                {
                                    return;
                                }

                                string req = Encoding.ASCII.GetString(buf, 0, read);
                                string body;
                                string status;
                                if (req.Contains("/bad-json", StringComparison.Ordinal))
                                {
                                    status = "200 OK";
                                    body = "{not-valid-json";
                                }
                                else if (req.Contains("/error", StringComparison.Ordinal))
                                {
                                    status = "503 Service Unavailable";
                                    body = "overloaded";
                                }
                                else
                                {
                                    int current = Interlocked.Increment(ref seq);
                                    status = "200 OK";
                                    body = $"{{\"status\":\"ok\",\"seq\":{current}}}";
                                }

                                byte[] payload = Encoding.UTF8.GetBytes(
                                    $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                                await conn.WriteAsync(payload, host.ShutdownToken);
                            }
                        });
                    }
                });

                int okCount = 0;
                int networkErrCount = 0;
                int statusErrCount = 0;
                int deserErrCount = 0;
                int timeoutErrCount = 0;

                sim.AddHost("caller", async _ =>
                {
                    using var client = new HttpClient(new SimHttpMessageHandler(sim))
                    {
                        Timeout = TimeSpan.FromMilliseconds(250),
                    };

                    // 1. Healthy JSON GET
                    Result<PingPayload, HttpError> okRes = await client.GetResultAsync<PingPayload>("http://api/ok");
                    Assert.True(okRes.IsOk);
                    okCount++;

                    // 2. Non-2xx status
                    Result<string, HttpError> errRes = await client.GetStringResultAsync("http://api/error");
                    Assert.True(errRes.TryGetErr(out HttpError statusErr));
                    Assert.True(statusErr.IsHttpStatus);
                    statusErrCount++;

                    // 3. Invalid JSON body
                    Result<PingPayload, HttpError> badJsonRes = await client.GetResultAsync<PingPayload>("http://api/bad-json");
                    Assert.True(badJsonRes.TryGetErr(out HttpError deserErr));
                    Assert.True(deserErr.IsDeserializationError);
                    deserErrCount++;

                    // 4. Network partition -> Timeout or NetworkError (never unhandled exception!)
                    sim.Network.Partition("caller", "api");
                    Result<string, HttpError> partRes = await client.GetStringResultAsync("http://api/ok");
                    Assert.True(partRes.TryGetErr(out HttpError partErr));
                    if (partErr.IsTimeout)
                    {
                        timeoutErrCount++;
                    }
                    else
                    {
                        Assert.True(partErr.IsNetworkError);
                        networkErrCount++;
                    }

                    sim.Network.HealAll();

                    // 5. Host crash (TCP RST / refused) -> NetworkError
                    api.Crash();
                    Result<string, HttpError> crashRes = await client.GetStringResultAsync("http://api/ok");
                    Assert.True(crashRes.TryGetErr(out HttpError crashErr));
                    Assert.True(crashErr.IsNetworkError);
                    networkErrCount++;
                });

                await sim.DelayAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(1, okCount);
                Assert.Equal(1, statusErrCount);
                Assert.Equal(1, deserErrCount);
                Assert.True(networkErrCount >= 1);
                Assert.True(timeoutErrCount + networkErrCount >= 2);
            });
    }

    [Fact]
    public void FerrousHttp_MidBodyResetAndTimeout_ReturnsTypedHttpErrorAndDisposesResponse()
    {
        SimRunner.Explore(
            seedCount: SimConfig.Seeds(15),
            async sim =>
            {
                bool disposedOn200 = false;
                bool disposedOn500 = false;

                using var client = new HttpClient(new FaultingBodyHandler(
                    () => new TrackedFaultingContent(
                        new HttpRequestException("TCP RST mid-body"),
                        () => disposedOn200 = true),
                    () => new TrackedFaultingContent(
                        new IOException("Connection reset while reading error body"),
                        () => disposedOn500 = true)));

                // Mid-body network reset on 200 OK must return HttpError.NetworkError, NOT throw!
                Result<string, HttpError> res200 = await client.GetStringResultAsync("http://faulty/ok");
                Assert.True(res200.TryGetErr(out HttpError err200));
                Assert.True(err200.IsNetworkError);
                Assert.True(disposedOn200);

                // Mid-body reset on 500 response must return HttpError.NetworkError AND dispose the response!
                Result<string, HttpError> res500 = await client.GetStringResultAsync("http://faulty/fail");
                Assert.True(res500.TryGetErr(out HttpError err500));
                Assert.True(err500.IsNetworkError);
                Assert.True(disposedOn500);

                // Mid-body JSON read reset must return HttpError.NetworkError, NOT throw!
                Result<PingPayload, HttpError> jsonRes = await client.GetResultAsync<PingPayload>("http://faulty/ok");
                Assert.True(jsonRes.TryGetErr(out HttpError jsonErr));
                Assert.True(jsonErr.IsNetworkError);

                // Mid-body timeout must return HttpError.Timeout, NOT throw!
                using var timeoutClient = new HttpClient(new FaultingBodyHandler(
                    () => new TrackedFaultingContent(new TaskCanceledException("body read timed out"), static () => { }),
                    () => new TrackedFaultingContent(new TaskCanceledException("error body timed out"), static () => { })));
                Result<string, HttpError> timeoutRes = await timeoutClient.GetStringResultAsync("http://faulty/ok");
                Assert.True(timeoutRes.TryGetErr(out HttpError timeoutErr));
                Assert.True(timeoutErr.IsTimeout);

                await sim.Engine.YieldAsync();
            });
    }

    private sealed class FaultingBodyHandler(
        Func<HttpContent> okContentFactory,
        Func<HttpContent> failContentFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool isFail = request.RequestUri?.AbsolutePath.Contains("fail", StringComparison.Ordinal) == true;
            var response = new HttpResponseMessage(isFail ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
            {
                Content = isFail ? failContentFactory() : okContentFactory(),
            };
            return Task.FromResult(response);
        }
    }

    private sealed class TrackedFaultingContent(Exception fault, Action onDispose) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.FromException(fault);

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromException<Stream>(fault);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                onDispose();
            }

            base.Dispose(disposing);
        }
    }
}
