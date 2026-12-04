using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Ferrous.Http;
using Ferrous.Results;
using Xunit;

namespace Ferrous.Http.Tests;

public sealed record ItemPayload(int Id, string Name);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ItemPayload))]
internal sealed partial class TestHttpJsonContext : JsonSerializerContext;

public sealed class FerrousHttpTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public async Task GetPostPutDeleteAndStringReturnOkOnSuccess()
    {
        using var handler = new StubHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            if (req.RequestUri?.AbsolutePath == "/text")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("hello-world", Encoding.UTF8, "text/plain"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":7,\"name\":\"Kind of Blue\"}", Encoding.UTF8, "application/json"),
            });
        });

        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test") };

        Result<ItemPayload, HttpError> getAot = await client.GetResultAsync("/items/7", TestHttpJsonContext.Default.ItemPayload);
        Assert.Equal(new ItemPayload(7, "Kind of Blue"), getAot.Unwrap());

        Result<ItemPayload, HttpError> getRefl = await client.GetResultAsync<ItemPayload>("/items/7");
        Assert.Equal(7, getRefl.Unwrap().Id);

        Result<ItemPayload, HttpError> postAot = await client.PostResultAsync(
            "/items",
            new ItemPayload(7, "Kind of Blue"),
            TestHttpJsonContext.Default.ItemPayload,
            TestHttpJsonContext.Default.ItemPayload);
        Assert.Equal("Kind of Blue", postAot.Unwrap().Name);

        Result<ItemPayload, HttpError> postRefl = await client.PostResultAsync<ItemPayload, ItemPayload>("/items", new ItemPayload(7, "Kind of Blue"));
        Assert.Equal(7, postRefl.Unwrap().Id);

        Result<ItemPayload, HttpError> putRefl = await client.PutResultAsync<ItemPayload, ItemPayload>("/items/7", new ItemPayload(7, "Kind of Blue"));
        Assert.Equal(7, putRefl.Unwrap().Id);

        Result<int, HttpError> del = await client.DeleteResultAsync("/items/7");
        Assert.Equal(204, del.Unwrap());

        Result<string, HttpError> text = await client.GetStringResultAsync("/text");
        Assert.Equal("hello-world", text.Unwrap());
    }

    [Fact]
    public async Task MapsHttpStatusNetworkTimeoutAndDeserializationErrors()
    {
        using var statusHandler = new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                ReasonPhrase = "Not Found",
                Content = new StringContent("missing"),
            }));
        using var statusClient = new HttpClient(statusHandler) { BaseAddress = new Uri("https://example.test") };

        Result<ItemPayload, HttpError> notFound = await statusClient.GetResultAsync("/missing", TestHttpJsonContext.Default.ItemPayload);
        Assert.True(notFound.IsErr);
        Assert.Contains("404", notFound.UnwrapErr().FormatError(), StringComparison.Ordinal);

        Result<string, HttpError> strErr = await statusClient.GetStringResultAsync("/missing");
        Assert.True(strErr.IsErr);

        Result<int, HttpError> delErr = await statusClient.DeleteResultAsync("/missing");
        Assert.True(delErr.IsErr);

        using var badJsonHandler = new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not valid json", Encoding.UTF8, "application/json"),
            }));
        using var badJsonClient = new HttpClient(badJsonHandler) { BaseAddress = new Uri("https://example.test") };

        Result<ItemPayload, HttpError> badAot = await badJsonClient.GetResultAsync("/bad", TestHttpJsonContext.Default.ItemPayload);
        Assert.Contains("deserialize", badAot.UnwrapErr().FormatError(), StringComparison.OrdinalIgnoreCase);

        Result<ItemPayload, HttpError> badRefl = await badJsonClient.GetResultAsync<ItemPayload>("/bad");
        Assert.Contains("deserialize", badRefl.UnwrapErr().FormatError(), StringComparison.OrdinalIgnoreCase);

        using var netHandler = new StubHandler((_, _) => throw new HttpRequestException("connection refused"));
        using var netClient = new HttpClient(netHandler) { BaseAddress = new Uri("https://example.test") };

        Result<ItemPayload, HttpError> netErr = await netClient.GetResultAsync("/down", TestHttpJsonContext.Default.ItemPayload);
        Assert.Contains("connection refused", netErr.UnwrapErr().FormatError(), StringComparison.Ordinal);

        using var timeoutHandler = new StubHandler((_, _) => throw new TaskCanceledException("timed out"));
        using var timeoutClient = new HttpClient(timeoutHandler) { BaseAddress = new Uri("https://example.test") };

        Result<ItemPayload, HttpError> timeoutErr = await timeoutClient.GetResultAsync("/slow", TestHttpJsonContext.Default.ItemPayload);
        Assert.Contains("timed out", timeoutErr.UnwrapErr().FormatError(), StringComparison.Ordinal);

        using var nullHandler = new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("null", Encoding.UTF8, "application/json"),
            }));
        using var nullClient = new HttpClient(nullHandler) { BaseAddress = new Uri("https://example.test") };
        Assert.True((await nullClient.GetResultAsync("/null", TestHttpJsonContext.Default.ItemPayload)).IsErr);
        Assert.True((await nullClient.GetResultAsync<ItemPayload>("/null")).IsErr);

        // Exercise HttpError union Match / Switch / equality
        HttpError e1 = HttpError.NetworkError("down");
        HttpError e2 = HttpError.NetworkError("down");
        HttpError e3 = HttpError.Timeout("slow");
        HttpError e4 = HttpError.HttpStatus(500, "Err", "boom");
        HttpError e5 = HttpError.DeserializationError("bad");

        Assert.Equal(e1, e2);
        Assert.NotEqual(e1, e3);
        Assert.True(e1 == e2);
        Assert.True(e1 != e3);
        Assert.Equal(e1.GetHashCode(), e2.GetHashCode());
        Assert.True(e1.Equals((object)e2));
        Assert.NotEmpty(e1.ToString());
        Assert.NotEmpty(e3.ToString());
        Assert.NotEmpty(e4.ToString());
        Assert.NotEmpty(e5.ToString());

        foreach (HttpError e in new[] { e1, e3, e4, e5 })
        {
            string label = e.Match(
                onNetworkError: _ => "net",
                onTimeout: _ => "timeout",
                onHttpStatus: (_, _, _) => "status",
                onDeserializationError: _ => "deser");
            Assert.NotEmpty(label);

            int hit = 0;
            e.Match(
                onNetworkError: _ => hit = 1,
                onTimeout: _ => hit = 2,
                onHttpStatus: (_, _, _) => hit = 3,
                onDeserializationError: _ => hit = 4);
            Assert.True(hit > 0);
        }

        Assert.True(e1.IsNetworkError && e1.TryGetNetworkError(out _));
        Assert.True(e3.IsTimeout && e3.TryGetTimeout(out _));
        Assert.True(e4.IsHttpStatus && e4.TryGetHttpStatus(out _, out _, out _));
        Assert.True(e5.IsDeserializationError && e5.TryGetDeserializationError(out _));
        Assert.False(e1.TryGetTimeout(out _));
        Assert.False(e1.TryGetHttpStatus(out _, out _, out _));
        Assert.False(e1.TryGetDeserializationError(out _));
        Assert.False(e3.TryGetNetworkError(out _));
        Assert.True(e3.Equals(HttpError.Timeout("slow")));
        Assert.True(e4.Equals(HttpError.HttpStatus(500, "Err", "boom")));
        Assert.True(e5.Equals(HttpError.DeserializationError("bad")));
        Assert.Equal(e3.GetHashCode(), HttpError.Timeout("slow").GetHashCode());
        Assert.Equal(e4.GetHashCode(), HttpError.HttpStatus(500, "Err", "boom").GetHashCode());
        Assert.Equal(e5.GetHashCode(), HttpError.DeserializationError("bad").GetHashCode());
        Assert.Equal(HttpError.Kind.NetworkError, e1.Tag);
        Assert.True((await statusClient.GetResultAsync<ItemPayload>("/missing")).IsErr);
    }

    [Fact]
    public async Task MidBodyIoException_ReturnsNetworkError()
    {
        using var client = new HttpClient(new StubHandler((_, _) => throw new IOException("connection reset")))
        {
            BaseAddress = new Uri("https://example.test"),
        };

        Result<string, HttpError> res = await client.GetStringResultAsync("/reset");
        Assert.True(res.TryGetErr(out HttpError err));
        Assert.True(err.TryGetNetworkError(out string? msg));
        Assert.Contains("connection reset", msg, StringComparison.Ordinal);

        // Exercise generated HttpError default-tag & negative equality branches
        HttpError uninitialized = default;
        Assert.False(err.Equals("not-an-error"));
        Assert.False(err.Equals(HttpError.NetworkError("different")));
        Assert.True(uninitialized.Equals(default));
        Assert.Equal(uninitialized.GetHashCode(), default(HttpError).GetHashCode());
        Assert.NotEmpty(uninitialized.ToString());
        Assert.Throws<InvalidOperationException>(() => _ = uninitialized.Match(
            onNetworkError: static _ => 0,
            onTimeout: static _ => 0,
            onHttpStatus: static (_, _, _) => 0,
            onDeserializationError: static _ => 0));
        Assert.Throws<InvalidOperationException>(() => uninitialized.Match(
            onNetworkError: static _ => { },
            onTimeout: static _ => { },
            onHttpStatus: static (_, _, _) => { },
            onDeserializationError: static _ => { }));
    }

    [Fact]
    public async Task UnsupportedContentExceptionsOn2xxAndErrorResponses_ReturnTypedHttpErrors()
    {
        using var notSupported200 = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ThrowingReadContent(() => new NotSupportedException("unsupported media type")),
            })))
        {
            BaseAddress = new Uri("https://example.test"),
        };

        Result<string, HttpError> res200 = await notSupported200.GetStringResultAsync("/unsupported");
        Assert.True(res200.TryGetErr(out HttpError err200));
        Assert.True(err200.IsDeserializationError);

        using var badCharset200 = new HttpClient(new StubHandler((_, _) =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes("{\"id\":1,\"name\":\"a\"}"));
            content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=bogus-encoding");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }))
        {
            BaseAddress = new Uri("https://example.test"),
        };

        Result<string, HttpError> resInv = await badCharset200.GetStringResultAsync("/bad-charset");
        Assert.True(resInv.TryGetErr(out HttpError errInv));
        Assert.True(errInv.IsDeserializationError);

        using var badCharset500 = new HttpClient(new StubHandler((_, _) =>
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes("backend exploded"));
            content.Headers.TryAddWithoutValidation("Content-Type", "text/plain; charset=bogus-encoding");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = content });
        }))
        {
            BaseAddress = new Uri("https://example.test"),
        };

        Result<string, HttpError> res500 = await badCharset500.GetStringResultAsync("/err-charset");
        Assert.True(res500.TryGetErr(out HttpError err500));
        Assert.True(err500.TryGetHttpStatus(out int statusCode, out _, out string? errBody));
        Assert.Equal(502, statusCode);
        Assert.Equal(string.Empty, errBody);
    }

    private sealed class ThrowingReadContent(Func<Exception> exceptionFactory) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.FromException(exceptionFactory());

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromException<Stream>(exceptionFactory());

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
