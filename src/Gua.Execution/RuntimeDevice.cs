using System.Net.WebSockets;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Gua.Execution;

public sealed record RuntimeDevice(Guid DeviceId, string Endpoint, bool TrustedIsolatedLan, string ExpectedBuild,
    string RuntimeKeyReference)
{
    internal Uri Validate()
    {
        if (DeviceId == Guid.Empty || !Regex.IsMatch(ExpectedBuild, @"\A[A-Za-z0-9_-]{1,80}\z") ||
            !Regex.IsMatch(RuntimeKeyReference, @"\A[A-Za-z0-9._/-]{1,256}\z") ||
            !Regex.IsMatch(Endpoint, @"\Awss?://(?:[A-Za-z0-9.-]+|\[[0-9A-Fa-f:]+\]):[0-9]+/?\z") ||
            !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || uri.Port < 1 ||
            (uri.Scheme == "ws" && !TrustedIsolatedLan))
            throw new ArgumentException("Invalid runtime device profile.");
        return uri;
    }
}

// Resolve exclusively from the host's runtime-key store. The caller clears the returned buffer.
public interface IRuntimeKeyStore
{
    Task<byte[]> ReadAsync(string reference, CancellationToken token);
}

public sealed class RuntimeConnection : IDisposable
{
    private readonly HttpMessageInvoker http;
    public ClientWebSocket Socket { get; }

    private RuntimeConnection(HttpMessageInvoker http, ClientWebSocket socket) => (this.http, Socket) = (http, socket);

    public void Dispose()
    {
        Socket.Dispose();
        http.Dispose();
    }

    public static Task<RuntimeConnection> ConnectAsync(RuntimeDevice device, IRuntimeKeyStore keys, CancellationToken token)
        => ConnectAsync(device, keys, false, token);

    internal static async Task<RuntimeConnection> ConnectAsync(RuntimeDevice device, IRuntimeKeyStore keys, bool waitForLaunch, CancellationToken token)
    {
        var uri = device.Validate();
        var http = new HttpMessageInvoker(new SocketsHttpHandler
            { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var socket = new ClientWebSocket();
        try
        {
            while (true)
            {
                try { await socket.ConnectAsync(uri, http, ct); break; }
                catch (WebSocketException ex) when (waitForLaunch && ListenerUnavailable(ex))
                {
                    socket.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                    socket = new ClientWebSocket();
                }
            }
            byte[] key = await keys.ReadAsync(device.RuntimeKeyReference, ct);
            try
            {
                if (key.Length != 64 || key.Any(b => !(b is >= 48 and <= 57 or >= 97 and <= 102)))
                    throw new InvalidDataException("Invalid runtime key.");
                await socket.SendAsync(key.AsMemory(), WebSocketMessageType.Text, true, ct);
            }
            finally { CryptographicOperations.ZeroMemory(key); }

            using var ack = await ReceiveAsync(socket, 1024, ct);
            if (!ack.RootElement.GetProperty("type").ValueEquals("authenticated"))
                throw new InvalidDataException("Runtime authentication failed.");
            await socket.SendAsync("""{"id":1,"type":"get_ui_tree"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
            while (true)
            {
                using var message = await ReceiveAsync(socket, 1024 * 1024, ct);
                var reply = message.RootElement;
                if (!reply.TryGetProperty("id", out var id) && reply.GetProperty("type").ValueEquals("snapshot")) continue;
                if (id.GetInt32() != 1 || !reply.GetProperty("ok").GetBoolean())
                    throw new InvalidDataException("Runtime build query failed.");
                var markers = reply.GetProperty("result").GetProperty("nodes").EnumerateArray()
                    .Select(node => node.GetProperty("id").GetString())
                    .Where(name => name?.StartsWith("playtest-build.", StringComparison.Ordinal) == true);
                if (!markers.SequenceEqual(["playtest-build." + device.ExpectedBuild]))
                    throw new InvalidDataException("Unexpected runtime build.");
                return new RuntimeConnection(http, socket);
            }
        }
        catch { socket.Dispose(); http.Dispose(); throw; }
    }

    // USB forwarding can accept TCP and then close it before the game opens its own listener.
    private static bool ListenerUnavailable(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
            if (cause is SocketException { SocketErrorCode: SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.ConnectionAborted }
                or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
                or EndOfStreamException)
                return true;
        return false;
    }

    private static async Task<JsonDocument> ReceiveAsync(WebSocket socket, int limit, CancellationToken token)
    {
        using var data = new MemoryStream();
        var buffer = new byte[Math.Min(8192, limit)];
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (frame.MessageType != WebSocketMessageType.Text || frame.Count + data.Length > limit)
                throw new InvalidDataException("Invalid runtime frame.");
            data.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        data.Position = 0;
        return await JsonDocument.ParseAsync(data, new() { AllowDuplicateProperties = false }, token);
    }
}

public sealed class DeviceRegistry(string directory, IRuntimeKeyStore keys)
{
    private string ProfilePath(string name)
    {
        if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9_-]{0,47}\z") || Guid.TryParse(name, out _))
            throw new ArgumentException("Invalid device name.", nameof(name));
        return Path.Combine(directory, name + ".json");
    }

    public RuntimeDevice Load(string name)
    {
        var profile = JsonSerializer.Deserialize<RuntimeDevice>(File.ReadAllBytes(ProfilePath(name)))
            ?? throw new InvalidDataException("Invalid device profile.");
        profile.Validate();
        return profile;
    }

    public async Task RegisterAsync(string name, RuntimeDevice profile, bool update, CancellationToken token)
    {
        var path = ProfilePath(name);
        Directory.CreateDirectory(directory);
        using var owner = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (File.Exists(path) != update || (update && Load(name).DeviceId != profile.DeviceId))
            throw new InvalidOperationException("Device registration conflict.");
        using var connection = await RuntimeConnection.ConnectAsync(profile, keys, token);
        string stage = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(stage, JsonSerializer.SerializeToUtf8Bytes(profile), token);
            token.ThrowIfCancellationRequested();
            File.Move(stage, path, update);
        }
        finally { File.Delete(stage); }
    }
}
