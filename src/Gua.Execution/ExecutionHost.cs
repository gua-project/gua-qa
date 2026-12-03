namespace Gua.Execution;

public interface IProductProvider
{
    Task<Product> AcquireAsync(CancellationToken token);
}

public sealed record ExistingProduct(Product Product) : IProductProvider
{
    public Task<Product> AcquireAsync(CancellationToken token) => Task.FromResult(Product);
}

public interface IBuildProvider
{
    Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token);
}

public abstract record StartMode
{
    public sealed record Launch : StartMode;
    public sealed record Attach(int ProcessId) : StartMode;
    public sealed record AttachRuntime : StartMode;
}

// Each session owns resources from the instant they are acquired, including partial
// deployments. DisposeAsync must finish cleanup independently of the run token.
public interface IDeviceProvider
{
    Guid DeviceId { get; }
    IDeviceSession Open();
}

public interface IDeviceSession : IAsyncDisposable
{
    Task DeployAsync(VerifiedProduct product, CancellationToken token);
    Task StartAsync(StartMode mode, VerifiedProduct product, CancellationToken token);
}

public sealed record ExecutionContext(Guid DeviceId, VerifiedProduct Product, IDeviceSession Session);

public sealed class ExecutionHost(string reservationDirectory, string productRoot)
{
    public async Task<T> RunAsync<T>(IProductProvider source, IDeviceProvider device, StartMode mode,
        Func<ExecutionContext, CancellationToken, Task<T>> adapter, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (mode is not (StartMode.Launch or StartMode.AttachRuntime or StartMode.Attach { ProcessId: > 0 }))
            throw new ArgumentException("Invalid launch mode.", nameof(mode));
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var product = await source.AcquireAsync(token);
            var verified = await product.VerifyAsync(productRoot, token);
            token.ThrowIfCancellationRequested();
            var reservation = DeviceReservation.Acquire(reservationDirectory, device.DeviceId);
            IDeviceSession session;
            try { session = device.Open(); }
            catch { reservation.Dispose(); throw; }
            try
            {
                if (mode is StartMode.Launch)
                {
                    await session.DeployAsync(verified, token);
                    verified = await product.VerifyAsync(productRoot, token);
                }
                token.ThrowIfCancellationRequested();
                await session.StartAsync(mode, verified, token);
                token.ThrowIfCancellationRequested();
                var result = await adapter(new(device.DeviceId, verified, session), token);
                token.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                // Cleanup failure leaves the UUID reserved for host-side recovery.
                await session.DisposeAsync();
                reservation.Dispose();
            }
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested)
        {
            throw new TimeoutException("Execution deadline elapsed.", ex);
        }
    }
}

public sealed class DeviceReservation : IDisposable
{
    private string? path;
    private DeviceReservation(string path) => this.path = path;

    public static DeviceReservation Acquire(string directory, Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Device UUID required.", nameof(id));
        Directory.CreateDirectory(directory);
        string marker = Path.Combine(Path.GetFullPath(directory), id.ToString("D") + ".lock");
        using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        return new DeviceReservation(marker);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref path, null) is { } marker) File.Delete(marker);
    }
}
