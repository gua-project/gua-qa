using Gua.QA.Cli;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class UiAssemblyResultTests
{
    [Theory]
    [InlineData("Completed", 0, 0, 0, 1)]
    [InlineData("Failed", 1, 2, 0, 1)]
    [InlineData("Failed", 0, 1, 1, 1)]
    [InlineData("Completed", 1, 1, 7, 7)]
    [InlineData("Completed", 2, 2, 0, 0)]
    public async Task CombinesProcessExitAndTrxOutcome(string outcome, int passed, int executed, int exit, int expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var report = new LocalReport(root.FullName, "ui1");
            File.WriteAllText(Path.Combine(report.DirectoryPath, "ui.trx"), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
                  <ResultSummary outcome="{outcome}"><Counters passed="{passed}" executed="{executed}"/></ResultSummary>
                </TestRun>
                """);
            var result = await UiTestAssembly.ReadResultAsync(report, exit, CancellationToken.None);
            Assert.Equal(expected, result.Exit);
            Assert.Equal("ui-test-results", Assert.Single(result.Artifacts).Kind);
        }
        finally { root.Delete(true); }
    }
}
