using Ram.Guard;

namespace Ram.Guard.Tests;

public sealed class SingletonNamesTests
{
    [Fact]
    public void FreeNameIsAcquiredAsMutex()
    {
        string name = GuardTestData.Name();
        Assert.Equal(SingletonNameState.Free, SingletonNames.Probe(name));

        using var names = new SingletonNames(new[] { name });
        names.Refresh();

        Assert.Equal(SingletonNameState.Held, names.GetState(name));
        Assert.True(names.IsActive);
        Assert.False(names.IsBlocked);
    }

    [Fact]
    public void EventIsReportedAsRobloxAndAcquiredAfterRelease()
    {
        string name = GuardTestData.Name();
        using var names = new SingletonNames(new[] { name });
        using (var eventHandle = new EventWaitHandle(false, EventResetMode.ManualReset, name))
        {
            names.Refresh();
            Assert.Equal(SingletonNameState.HeldByRoblox, names.GetState(name));
            Assert.True(names.IsBlocked);
            Assert.Equal(SingletonNameState.HeldByRoblox, SingletonNames.Probe(name));
        }

        names.Refresh();
        Assert.Equal(SingletonNameState.Held, names.GetState(name));
        Assert.False(names.IsBlocked);
    }

    [Fact]
    public void ExistingMutexIsCompatibleAndOurHandleKeepsNameAlive()
    {
        string name = GuardTestData.Name();
        using var names = new SingletonNames(new[] { name });
        using (var otherMutex = new Mutex(false, name))
        {
            names.Refresh();
            Assert.Equal(SingletonNameState.HeldByCompatibleTool, names.GetState(name));
            Assert.True(names.IsActive);
        }

        // The compatible tool has released its handle, but our opened handle
        // must keep the object alive.
        Assert.Equal(SingletonNameState.HeldByCompatibleTool, SingletonNames.Probe(name));
    }

    [Fact]
    public void HoldingMutexPreventsCreatingEventWithSameName()
    {
        string name = GuardTestData.Name();
        using var names = new SingletonNames(new[] { name });
        names.Refresh();
        Assert.Equal(SingletonNameState.Held, names.GetState(name));

        Assert.ThrowsAny<Exception>(() =>
        {
            using var eventHandle = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        });
    }
}
