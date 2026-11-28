using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services;
using SLSKDONET.Services.IO;
using Xunit;

namespace SLSKDONET.Tests.Services;

/// <summary>
/// SafeWriteService is registered under its interface and its own type, so the DI container can
/// dispose it twice at shutdown; the second call threw ObjectDisposedException (found while
/// test-driving the Workstation with the real service container, 2026-11-28).
/// </summary>
public sealed class SafeWriteServiceDisposeTests
{
    private static SafeWriteService Create() =>
        new(NullLogger<SafeWriteService>.Instance, new CrashRecoveryJournal(NullLogger<CrashRecoveryJournal>.Instance));

    [Fact]
    public void DisposingTwice_DoesNotThrow()
    {
        var service = Create();
        service.Dispose();
        service.Dispose();
    }

    [Fact]
    public async Task DisposeAsyncThenDispose_DoesNotThrow()
    {
        var service = Create();
        await service.DisposeAsync();
        service.Dispose();
    }
}
