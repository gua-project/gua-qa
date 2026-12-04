using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gua.Execution;

public interface IRuntimeSession : IDeviceSession
{
    WebSocket Connection { get; }
}

public sealed class IosDevice(RuntimeDevice profile, string bundleId, IRuntimeKeyStore keys) : IDeviceProvider
{
    public Guid DeviceId => profile.DeviceId;

    public IDeviceSession Open()
    {
        profile.Validate();
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Xcode on macOS is required.");
        if (!Regex.IsMatch(bundleId, @"\A[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+\z"))
            throw new ArgumentException("Invalid bundle identifier.");
        return new Session(profile, bundleId, keys);
    }

    private sealed class Session(RuntimeDevice profile, string bundleId, IRuntimeKeyStore keys) : IRuntimeSession
    {
        private int? ownedPid;
        private bool commandUnconfirmed;
        private RuntimeConnection? runtime;
        public WebSocket Connection => runtime?.Socket ?? throw new InvalidOperationException("Runtime has not connected.");
        private string Id => profile.DeviceId.ToString("D");

        public async Task DeployAsync(VerifiedProduct product, CancellationToken token)
        {
            if (!Directory.Exists(product.Path) || !product.Path.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Expected a signed app bundle.");
            string executable = Path.GetRelativePath(product.Path, product.EntryPoint);
            if (!Regex.IsMatch(executable, @"\A[A-Za-z0-9_. -]+\z"))
                throw new InvalidDataException("Expected an executable in the app bundle root.");
            await ToolProcess.RunAsync("/usr/bin/codesign", ["--verify", "--strict", "-R",
                $"=identifier \"{bundleId}\" and info[CFBundleIdentifier] = \"{bundleId}\" and info[CFBundleExecutable] = \"{executable}\"", product.Path], token);
            token.ThrowIfCancellationRequested();
            commandUnconfirmed = true;
            await ToolProcess.RunAsync("/usr/bin/xcrun", ["devicectl", "device", "install", "app", "--device", Id, product.Path], token);
            commandUnconfirmed = false;
        }

        public async Task StartAsync(StartMode mode, VerifiedProduct product, CancellationToken token)
        {
            if (mode is StartMode.Launch)
            {
                string result = Path.GetTempFileName();
                try
                {
                    token.ThrowIfCancellationRequested();
                    // Let devicectl finish and report ownership even if the run is cancelled in flight.
                    commandUnconfirmed = true;
                    await ToolProcess.RunAsync("/usr/bin/xcrun", ["devicectl", "--timeout", "30", "--json-output", result,
                        "device", "process", "launch", "--device", Id, bundleId], CancellationToken.None);
                    using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(result));
                    int pid = json.RootElement.GetProperty("result").GetProperty("process").GetProperty("processIdentifier").GetInt32();
                    if (pid <= 0) throw new InvalidDataException("Missing launched process identifier.");
                    ownedPid = pid;
                    commandUnconfirmed = false;
                }
                finally { File.Delete(result); }
            }
            else if (mode is not StartMode.AttachRuntime)
                throw new NotSupportedException("iOS attach uses the registered runtime endpoint.");
            runtime = await RuntimeConnection.ConnectAsync(profile, keys, mode is StartMode.Launch, token);
        }

        public async ValueTask DisposeAsync()
        {
            runtime?.Dispose();
            if (commandUnconfirmed) throw new IOException("Device command outcome unknown. Inspect the reserved device.");
            if (ownedPid is int pid)
            {
                await ToolProcess.RunAsync("/usr/bin/xcrun", ["devicectl", "--timeout", "15", "device", "process", "terminate",
                    "--device", Id, "--pid", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)], CancellationToken.None);
                ownedPid = null;
            }
        }
    }
}
