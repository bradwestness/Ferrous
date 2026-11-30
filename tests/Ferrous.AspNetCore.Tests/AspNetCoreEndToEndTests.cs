using System.Net;
using System.Text.Json;
using Ferrous.AspNetCore;
using Ferrous.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferrous.AspNetCore.Tests;

[Newtype(typeof(Guid))]
public readonly partial struct OrderGuid;

[Newtype(typeof(long))]
public readonly partial struct BigId;

[Newtype(typeof(float))]
public readonly partial struct Rating;

[Newtype(typeof(double))]
public readonly partial struct Price;

[Newtype(typeof(bool))]
public readonly partial struct ActiveFlag;

[Newtype(typeof(string))]
public readonly partial struct Slug;

[DiscriminatedUnion]
public readonly partial struct SampleUnion
{
    public static partial SampleUnion Empty();
    public static partial SampleUnion Number(int value);
}

public sealed record TrackDto(
    TrackId Id,
    OrderGuid OrderId,
    BigId Big,
    Rating Score,
    Price Cost,
    ActiveFlag Active,
    Slug Key,
    NonEmptyString Title,
    NonZero<int> DurationSeconds,
    SampleUnion Tag);

public sealed class AspNetCoreEndToEndTests
{
    [Fact]
    public async Task TestServerMinimalApiEndToEndWithFerrousResultsAndOpenApi()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOpenApi(options => options.AddFerrousOpenApi());

        await using WebApplication app = builder.Build();
        app.MapOpenApi();

        var api = app.MapGroup("/api").WithFerrousResults(StatusCodes.Status422UnprocessableEntity);

        api.MapGet("/tracks/{id}", (TrackId id) =>
        {
            return id.Value > 0
                ? Option.Some<object>(new { Id = id.Value, Name = $"Track-{id.Value}" })
                : Option.None<object>();
        });

        api.MapGet("/orders/{id}", (int id) =>
        {
            return id > 0
                ? Result.Ok<object, ContextError>(new { OrderId = id })
                : Result.Err<object, string>("invalid order id").WithContext("order lookup failed");
        });

        app.MapPost("/dto", (TrackDto dto) => TypedResults.Ok(dto));

        await app.StartAsync();
        using HttpClient client = app.GetTestClient();

        // 1. Option.Some -> 200 OK + [Newtype] route binding
        using HttpResponseMessage okTrack = await client.GetAsync("/api/tracks/42");
        Assert.Equal(HttpStatusCode.OK, okTrack.StatusCode);
        string okBody = await okTrack.Content.ReadAsStringAsync();
        Assert.Contains("\"id\":42", okBody, StringComparison.OrdinalIgnoreCase);

        // 2. Option.None -> 404 Not Found
        using HttpResponseMessage missingTrack = await client.GetAsync("/api/tracks/0");
        Assert.Equal(HttpStatusCode.NotFound, missingTrack.StatusCode);

        // 3. Result.Ok -> 200 OK
        using HttpResponseMessage okOrder = await client.GetAsync("/api/orders/7");
        Assert.Equal(HttpStatusCode.OK, okOrder.StatusCode);

        // 4. Result.Err<ContextError> -> 422 ProblemDetails with errorChain
        using HttpResponseMessage errOrder = await client.GetAsync("/api/orders/-1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, errOrder.StatusCode);
        string errJson = await errOrder.Content.ReadAsStringAsync();
        using JsonDocument errDoc = JsonDocument.Parse(errJson);
        Assert.Equal("order lookup failed", errDoc.RootElement.GetProperty("title").GetString());
        Assert.Contains("invalid order id", errDoc.RootElement.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // 5. OpenAPI document unwraps TrackId (int32), OrderGuid (uuid), NonEmptyString (minLength: 1), NonZero<int> (int32)
        using HttpResponseMessage openApiResp = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApiResp.StatusCode);
        string openApiJson = await openApiResp.Content.ReadAsStringAsync();
        Assert.Contains("\"minLength\": 1", openApiJson, StringComparison.Ordinal);
        Assert.Contains("\"format\": \"uuid\"", openApiJson, StringComparison.Ordinal);
        Assert.Contains("\"format\": \"int32\"", openApiJson, StringComparison.Ordinal);

        await app.StopAsync();
    }
}
