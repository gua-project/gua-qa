using System.Diagnostics;
using System.Text;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class CloudAuthCommandTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoreReadsPipedCredentialAndPreservesItOnInvalidInput(bool specifyOrigin)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return;
        string origin = specifyOrigin ? "https://cloud.example" : "https://cloud.gua.orizika.com/";
        string project = Guid.NewGuid().ToString("N");
        var endpoint = new RunnerEndpoint(origin, project);
        var vault = RunnerCredentialStore.ForCurrentUser();

        async Task<int> Store(string input)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                ArgumentList = { "cloud-auth", "store", "--project", project }
            };
            if (specifyOrigin)
            {
                start.ArgumentList.Insert(2, "--origin");
                start.ArgumentList.Insert(3, origin);
            }
            start.ArgumentList.Insert(0, Path.Combine(AppContext.BaseDirectory, "Gua.QA.Cli.dll"));
            using var cli = Process.Start(start)!;
            await cli.StandardInput.BaseStream.WriteAsync(Encoding.ASCII.GetBytes(input));
            cli.StandardInput.Close();
            await cli.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.DoesNotContain("fixture", await cli.StandardOutput.ReadToEndAsync());
            Assert.DoesNotContain("fixture", await cli.StandardError.ReadToEndAsync());
            return cli.ExitCode;
        }

        try
        {
            Assert.Equal(0, await Store("fixture-first\n"));
            Assert.Equal("fixture-first"u8.ToArray(), vault.Read(endpoint));
            string maximum = "fixture".PadRight(2560, 'x');
            Assert.Equal(0, await Store(maximum + "\r\n"));
            Assert.Equal(2, await Store(maximum + "x\r\n"));
            Assert.Equal(2, await Store("fixture\nextra\n"));
            Assert.Equal(2, await Store("\r\n"));
            Assert.Equal(Encoding.ASCII.GetBytes(maximum), vault.Read(endpoint));
        }
        finally { vault.Forget(endpoint); }
    }
}
