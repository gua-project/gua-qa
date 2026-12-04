using System.Diagnostics;

namespace Gua.Execution;

public interface ILocalProcessSession : IDeviceSession
{
    int ProcessId { get; }
}

public interface ILaunchedProcessSession : ILocalProcessSession
{
    Task<int> WaitForExitAsync(CancellationToken token);
}

public sealed class LocalProcessDevice(Guid deviceId, params string[] arguments) : IDeviceProvider
{
    public Guid DeviceId => deviceId;
    public IDeviceSession Open() => new Session(arguments);

    private sealed class Session(string[] arguments) : ILaunchedProcessSession
    {
        private Process? owned;
        public int ProcessId { get; private set; }
        public Task DeployAsync(VerifiedProduct product, CancellationToken token) => Task.CompletedTask;

        public Task StartAsync(StartMode mode, VerifiedProduct product, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (mode is StartMode.Attach attach)
            {
                using var existing = Process.GetProcessById(attach.ProcessId);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (existing.HasExited || !string.Equals(existing.MainModule?.FileName, product.EntryPoint, comparison))
                    throw new InvalidOperationException("Attached process does not match the verified executable.");
                ProcessId = existing.Id;
            }
            else if (mode is StartMode.Launch)
            {
                var start = new ProcessStartInfo(product.EntryPoint) { UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(product.EntryPoint)! };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                owned = Process.Start(start) ?? throw new IOException("Launch failed.");
                ProcessId = owned.Id;
            }
            else throw new NotSupportedException("Local attach requires a process identifier.");
            return Task.CompletedTask;
        }

        public async Task<int> WaitForExitAsync(CancellationToken token)
        {
            var process = owned ?? throw new InvalidOperationException("Expected a launched process.");
            await process.WaitForExitAsync(token);
            return process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            using var process = owned;
            owned = null;
            if (process != null) await ToolProcess.StopAsync(process);
        }
    }
}

internal static class ToolProcess
{
    internal static async Task StopAsync(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        await process.WaitForExitAsync();
    }

    internal static async Task RunAsync(string file, IEnumerable<string> args, CancellationToken token,
        string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        if (environment != null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        if (workingDirectory != null) start.WorkingDirectory = workingDirectory;
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Tool failed to start.");
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException) { await StopAsync(process); throw; }
        if (process.ExitCode != 0) throw new IOException($"{Path.GetFileName(file)} exited with {process.ExitCode}.");
    }
}
