using Ferrous.Guard;
using Xunit;

namespace Ferrous.Guard.Tests;

public sealed class ScopeGuardTests
{
    [Fact]
    public void Defer_RunsCallbackOnScopeExit()
    {
        bool ran = false;

        {
            using ScopeGuard guard = ScopeGuard.Defer(() => ran = true);
            Assert.True(guard.IsActive);
            Assert.False(ran);
        }

        Assert.True(ran);
    }

    [Fact]
    public void Defer_DismissPreventsExecution()
    {
        bool ran = false;

        {
            using ScopeGuard guard = ScopeGuard.Defer(() => ran = true);
            guard.Dismiss();
            Assert.False(guard.IsActive);
        }

        Assert.False(ran);
    }

    [Fact]
    public void Defer_DisposeIsIdempotent()
    {
        int count = 0;
        ScopeGuard guard = ScopeGuard.Defer(() => count++);

        guard.Dispose();
        guard.Dispose();

        Assert.Equal(1, count);
        Assert.False(guard.IsActive);
    }

    [Fact]
    public void Defer_RunsOnExceptionUnwind()
    {
        bool cleanedUp = false;

        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using ScopeGuard guard = ScopeGuard.Defer(() => cleanedUp = true);
            throw new InvalidOperationException("boom");
        }));

        Assert.True(cleanedUp);
    }

    [Fact]
    public void DeferWithState_PassesStateWithoutClosure()
    {
        List<string> log = [];

        {
            using ScopeGuard<List<string>> guard = ScopeGuard.Defer(log, static l => l.Add("disposed"));
            Assert.True(guard.IsActive);
            Assert.Empty(log);
        }

        Assert.Single(log, "disposed");
    }

    [Fact]
    public void DeferWithState_DismissPreventsExecution()
    {
        List<string> log = [];

        {
            using ScopeGuard<List<string>> guard = ScopeGuard.Defer(log, static l => l.Add("disposed"));
            guard.Dismiss();
            Assert.False(guard.IsActive);
        }

        Assert.Empty(log);
    }

    [Fact]
    public void DefaultGuard_DisposeIsSafeNoOp()
    {
        ScopeGuard guard = default;
        Assert.False(guard.IsActive);
        guard.Dispose();

        ScopeGuard<int> stateful = default;
        Assert.False(stateful.IsActive);
        stateful.Dispose();
    }

    [Fact]
    public void Defer_NullCallback_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _ = ScopeGuard.Defer(null!));
        Assert.Throws<ArgumentNullException>(() => _ = ScopeGuard.Defer(42, null!));
    }
}
