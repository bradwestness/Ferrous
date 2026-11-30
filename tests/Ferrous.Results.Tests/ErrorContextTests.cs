using Xunit;

namespace Ferrous.Results.Tests;

public sealed class ErrorContextTests
{
    [Fact]
    public async Task WithContext_ChainsErrorsAndAllocatesNothingOnOkPath()
    {
        Result<int, string> ok = Result.Ok<int, string>(42);
        Result<int, ContextError> okCtx = ok.WithContext("loading config");
        Assert.True(okCtx.TryGetOk(out int val));
        Assert.Equal(42, val);

        bool factoryCalled = false;
        Result<int, ContextError> okLazy = ok.WithContext(() =>
        {
            factoryCalled = true;
            return "never";
        });
        Assert.False(factoryCalled);
        Assert.True(okLazy.IsOk);

        Result<int, ContextError> errChain = Result.Err<int, string>("file not found")
            .WithContext("reading appsettings.json")
            .WithContext(() => "bootstrapping service");

        Assert.True(errChain.TryGetErr(out ContextError? error));
        Assert.NotNull(error);
        Assert.Equal("bootstrapping service: reading appsettings.json: file not found", error!.FormatChain());
        Assert.Equal(error.FormatChain(), error.ToString());
        Assert.Equal("file not found", error.SourceError);
        Assert.Equal(["bootstrapping service", "reading appsettings.json", "file not found"], error.Chain().ToArray());

        Result<int, ContextError> asyncTaskErr = await Task.FromResult(Result.Err<int, string>("timeout"))
            .WithContextAsync("calling upstream");
        Assert.True(asyncTaskErr.TryGetErr(out ContextError? asyncErr));
        Assert.Equal("calling upstream: timeout", asyncErr!.FormatChain());

        Result<int, ContextError> asyncValTaskErr = await ValueTask.FromResult(Result.Err<int, string>("db down"))
            .WithContextAsync("querying orders");
        Assert.True(asyncValTaskErr.TryGetErr(out ContextError? valErr));
        Assert.Equal("querying orders: db down", valErr!.FormatChain());
    }
}
