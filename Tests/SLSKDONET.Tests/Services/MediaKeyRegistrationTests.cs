using System.Collections.Generic;
using SLSKDONET.Services.Platform;
using Xunit;

namespace SLSKDONET.Tests.Services;

public class MediaKeyRegistrationTests
{
    private const uint Next = 0xB0;
    private const int AlreadyRegistered = 1409;

    [Fact]
    public void KeyHeldByAnotherApp_IsReported_AndTakenOverLater()
    {
        var heldByOther = true;
        var calls = new List<uint>();
        var keys = new WindowsGlobalMediaKeyHook.MediaKeyRegistration((_, vk) =>
        {
            calls.Add(vk);
            return vk == Next && heldByOther ? AlreadyRegistered : 0;
        });

        keys.TryRegisterMissing();
        Assert.Equal(new[] { "Next" }, keys.Missing);

        heldByOther = false;
        calls.Clear();
        keys.TryRegisterMissing();

        Assert.Empty(keys.Missing);
        Assert.Equal(new[] { Next }, calls); // the keys ORBIT already has are left alone
        Assert.Equal(4, keys.TakeRegistered().Count);
    }
}
