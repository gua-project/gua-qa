using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace Gua.Reporting.Tests;

public sealed class LocalReportTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();

    private static ReportEnvelope Envelope(params ArtifactReference[] artifacts) =>
        new("run1", "visual", new("desktop", Guid.NewGuid(), "Linux", new string('a', 64)),
            new string('b', 40), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1),
            "passed", 0, artifacts, "job1", "attempt1");

    [Fact]
    public async Task TransferFailureAndResubmissionPreserveTheSavedResult()
    {
        var store = new LocalReport(root.FullName, "run1");
        byte[] detail = "private visual result"u8.ToArray();
        File.WriteAllBytes(Path.Combine(store.DirectoryPath, "visual.txt"), detail);
        var artifact = new ArtifactReference("run1", "comparison", "visual.txt", detail.Length,
            Convert.ToHexString(SHA256.HashData(detail)));
        await store.SaveAsync(Envelope(artifact));
        var path = Path.Combine(store.DirectoryPath, "envelope.json");
        string saved = File.ReadAllText(path);
        Assert.DoesNotContain("private visual result", saved);
        using var json = JsonDocument.Parse(saved);
        Assert.Equal("passed", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("job1", json.RootElement.GetProperty("jobId").GetString());
        Assert.Equal("visual.txt", json.RootElement.GetProperty("artifacts")[0].GetProperty("path").GetString());
        var reopened = new LocalReport(root.FullName, "run1");
        foreach (var status in new[] { TransferStatus.Pending, TransferStatus.Failed, TransferStatus.Submitted })
        {
            await reopened.SaveTransferAsync(status);
            using var transfer = JsonDocument.Parse(File.ReadAllText(Path.Combine(store.DirectoryPath, "transfer.json")));
            Assert.Equal(status.ToString(), transfer.RootElement.GetProperty("status").GetString());
            Assert.Equal(saved, File.ReadAllText(path));
        }
        await Assert.ThrowsAsync<IOException>(() => reopened.SaveAsync(Envelope()));
    }

    [Theory]
    [InlineData("../outside", "run1", 0)]
    [InlineData("/outside", "run1", 0)]
    [InlineData("file", "another", 0)]
    [InlineData("file", "run1", 1)]
    [InlineData("file", "run1", 0)]
    public async Task InvalidReferencesLeaveNoEnvelope(string path, string run, long bytes)
    {
        var store = new LocalReport(root.FullName, "run1");
        File.WriteAllBytes(Path.Combine(store.DirectoryPath, "file"), []);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.SaveAsync(Envelope(new ArtifactReference(run, "trace", path, bytes, new string('0', 64)))));
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "envelope.json")));
    }

    [Fact]
    public async Task LinkedArtifactDirectoryIsRejected()
    {
        var store = new LocalReport(root.FullName, "run1");
        string link = Path.Combine(store.DirectoryPath, "link");
        if (OperatingSystem.IsWindows())
        {
            var start = new System.Diagnostics.ProcessStartInfo("pwsh") { UseShellExecute = false };
            start.Environment["REPORT_LINK"] = link;
            start.Environment["REPORT_TARGET"] = root.FullName;
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add("New-Item -ItemType Junction -Path $env:REPORT_LINK -Target $env:REPORT_TARGET -ErrorAction Stop");
            using var process = System.Diagnostics.Process.Start(start)!;
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, root.FullName);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(Envelope(
                new ArtifactReference("run1", "trace", "link/outside", 0, ""))));
        }
        finally { Directory.Delete(link); }
    }

    public void Dispose() => root.Delete(true);
}
