using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Cloud.Client;

namespace Gua.QA.Cli;

internal static class RunnerRegistration
{
    public static async Task<int> ExecuteAsync(string origin, string project, string name, CancellationToken stop)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new NotSupportedException();
            var endpoint = new RunnerEndpoint(origin, project);
            var vault = new WindowsRunnerCredentials();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri($"{origin.TrimEnd('/')}/api/v1/projects/{project}/runner/"),
                Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 4096
            };
            using var guard = new Semaphore(1, 1, "Local\\GuaQA-" + endpoint.CredentialTarget.Split('/')[^1]);
            if (!guard.WaitOne(0)) throw new IOException("Registration already running.");
            try
            {
                await RegisterAsync(http, name, () => vault.Exists(endpoint),
                    bytes => vault.Store(endpoint, bytes), Console.Out, TimeSpan.FromSeconds(5), timeout.Token);
                return 0;
            }
            finally { guard.Release(); }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Registration expired or cancelled. Check Cloud before retrying.");
            return 4;
        }
        catch (Exception e) when (e is ArgumentException or IOException or HttpRequestException or
            JsonException or InvalidOperationException or NotSupportedException or CryptographicException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Registration failed. Check Windows, existing credentials and Cloud approval before retrying.");
            return 3;
        }
    }

    internal static async Task RegisterAsync(HttpClient http, string name, Func<bool> exists,
        Action<byte[]> store, TextWriter output, TimeSpan interval, CancellationToken token)
    {
        if (exists()) throw new IOException("Credential already exists.");
        byte[] secret = new byte[47];
        "grc_"u8.CopyTo(secret);
        try
        {
            System.Buffers.Text.Base64Url.EncodeToUtf8(RandomNumberGenerator.GetBytes(32), secret.AsSpan(4));
            string digest = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(secret));
            using var response = await http.PostAsJsonAsync("registrations", new { name, digest }, token);
            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<Receipt>(token);
            if (receipt == null || receipt.Id == Guid.Empty) throw new JsonException();
            output.WriteLine(JsonSerializer.Serialize(new { registrationId = receipt.Id }));
            output.Flush();
            while (true)
            {
                await Task.Delay(interval, token);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"registrations/{receipt.Id}");
                request.Headers.Authorization = new("Bearer", digest);
                try
                {
                    using var status = await http.SendAsync(request, token);
                    if ((int)status.StatusCode >= 500 || (int)status.StatusCode == 429) continue;
                    status.EnsureSuccessStatusCode();
                    if ((await status.Content.ReadFromJsonAsync<Status>(token))?.Approved == true) break;
                }
                catch (HttpRequestException e) when (e.StatusCode == null) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            }
            token.ThrowIfCancellationRequested();
            if (exists()) throw new IOException("Credential already exists.");
            store(secret);
            output.WriteLine(JsonSerializer.Serialize(new { runnerId = receipt.Id }));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private sealed record Receipt(Guid Id);
    private sealed record Status(bool Approved);
}
