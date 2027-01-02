using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Open.Nat;

namespace SLSKDONET.Services.Network;

/// <summary>The router, as far as opening a port goes.</summary>
internal interface IRouter
{
    /// <summary>Opens the port, or renews it when it is already ours.</summary>
    Task OpenAsync(int port, TimeSpan lease, CancellationToken ct);
    Task CloseAsync(int port, CancellationToken ct);
}

/// <summary>A router that answers UPnP.</summary>
internal sealed class UpnpRouter : IRouter
{
    private const string Description = "ORBIT Soulseek listener";

    public async Task OpenAsync(int port, TimeSpan lease, CancellationToken ct)
    {
        var device = await DiscoverAsync(ct).ConfigureAwait(false);
        await device.CreatePortMapAsync(new Mapping(Protocol.Tcp, port, port, (int)lease.TotalSeconds, Description)).ConfigureAwait(false);
    }

    public async Task CloseAsync(int port, CancellationToken ct)
    {
        var device = await DiscoverAsync(ct).ConfigureAwait(false);
        await device.DeletePortMapAsync(new Mapping(Protocol.Tcp, port, port, Description)).ConfigureAwait(false);
    }

    private static async Task<NatDevice> DiscoverAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        return await new NatDiscoverer().DiscoverDeviceAsync(PortMapper.Upnp, limit).ConfigureAwait(false);
    }
}

/// <summary>
/// Keeps ORBIT's port open on the router. A router closes it again after the lease, so it is renewed well before that:
/// a lease rather than a permanent opening, so nothing stays open for long after ORBIT is gone.
/// </summary>
internal sealed class RouterPortKeeper(IRouter router, SoulseekReachability status, ILogger logger) : IDisposable
{
    internal TimeSpan Lease { get; init; } = TimeSpan.FromHours(1);
    internal TimeSpan RenewEvery { get; init; } = TimeSpan.FromMinutes(20);
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task _work = Task.CompletedTask;

    // Only touched by the work above, which runs one after the other.
    private int? _open;

    /// <summary>Opens the port now and keeps it open; another port opened earlier is closed.</summary>
    public void Start(int port)
    {
        lock (_gate)
        {
            _stop?.Cancel();
            _stop = new CancellationTokenSource();
            _work = KeepOpenAsync(port, _work, _stop.Token);
        }
    }

    /// <summary>Stops renewing and closes the port.</summary>
    public Task StopAsync()
    {
        lock (_gate)
        {
            _stop?.Cancel();
            return _work = CloseAsync(_work);
        }
    }

    private async Task KeepOpenAsync(int port, Task previous, CancellationToken ct)
    {
        await previous.ConfigureAwait(false);
        if (_open is { } other && other != port) await CloseOpenAsync().ConfigureAwait(false);

        var openUntil = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var wait = RetryAfter;
            try
            {
                if (_open != port) status.SetRouter(RouterPortState.Asking);
                await router.OpenAsync(port, Lease, ct).ConfigureAwait(false);
                _open = port;
                openUntil = DateTime.UtcNow + Lease;
                wait = RenewEvery;
                status.SetRouter(RouterPortState.Open);
                logger.LogInformation("Router port {Port} is open for {Lease}", port, Lease);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogInformation(ex, "Router port {Port} could not be opened; next try in {Wait}", port, RetryAfter);
                // One failed renewal changes nothing yet: the lease outlasts a few tries.
                if (DateTime.UtcNow >= openUntil)
                {
                    _open = null;
                    status.SetRouter(ex is NatDeviceNotFoundException or OperationCanceledException or TimeoutException
                        ? RouterPortState.NoRouter : RouterPortState.Refused);
                }
            }

            try { await Task.Delay(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task CloseAsync(Task previous)
    {
        await previous.ConfigureAwait(false);
        await CloseOpenAsync().ConfigureAwait(false);
        status.SetRouter(RouterPortState.Off);
    }

    private async Task CloseOpenAsync()
    {
        if (_open is not { } port) return;
        _open = null;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await router.CloseAsync(port, limit.Token).ConfigureAwait(false);
            logger.LogInformation("Router port {Port} closed", port);
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Router port {Port} could not be closed; the router does it when the lease ends", port);
        }
    }

    public void Dispose()
    {
        lock (_gate) _stop?.Cancel();
    }
}
