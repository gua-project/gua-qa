using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gua.QA.Cli;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public async Task OnlyStoresAfterApprovalAndNeverPrintsCredential()
    {
        using var handler = new Cloud();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.org/") };
        var output = new StringWriter();
        byte[]? saved = null;
        Task Run() => RunnerRegistration.RegisterAsync(client, "pc", () => saved != null,
            bytes => saved = bytes.ToArray(), output, TimeSpan.Zero, CancellationToken.None);
        await Run();
        Assert.NotNull(saved);
        Assert.Equal(4, handler.Calls);
        Assert.Equal(handler.Digest, System.Buffers.Text.Base64Url.EncodeToString(
            System.Security.Cryptography.SHA256.HashData(saved)));
        Assert.Contains("runnerId", output.ToString());
        Assert.DoesNotContain("grc_", output.ToString());
        Assert.DoesNotContain(handler.Digest, output.ToString());
        await Assert.ThrowsAsync<IOException>(Run);
        Assert.Equal(4, handler.Calls);
    }

    private sealed class Cloud : HttpMessageHandler
    {
        public int Calls;
        public string Digest = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (++Calls == 1)
            {
                var data = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                Digest = data.GetProperty("digest").GetString()!;
                return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = Guid.NewGuid() }) };
            }
            Assert.Equal(Digest, request.Headers.Authorization!.Parameter);
            if (Calls == 2) return new(HttpStatusCode.ServiceUnavailable);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { approved = Calls == 4 }) };
        }
    }
}
