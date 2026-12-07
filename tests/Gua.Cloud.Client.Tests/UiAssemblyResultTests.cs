using Gua.QA.Cli;
using Gua.Reporting;
using Xunit;

namespace Gua.Cloud.Client.Tests;

public sealed class UiAssemblyResultTests
{
    [Fact]
    public void ProjectsFailedAndSkippedLeafCasesWithoutSharingArgumentsOrAbsolutePaths()
    {
        const string xml = """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult testId="save" testName="Title" outcome="Passed"/>
                <UnitTestResult testName="Settings" outcome="Failed"><InnerResults>
                  <UnitTestResult testId="save" testName="Save_private" outcome="Failed"><Output><ErrorInfo>
                    <StackTrace>   at Settings.Save() in C:\Users\private\MenuTests.cs:line 42</StackTrace>
                  </ErrorInfo></Output></UnitTestResult>
                  <UnitTestResult testId="unknown" testName="Cancel_private" outcome="Failed"/>
                </InnerResults></UnitTestResult>
                <UnitTestResult testId="save" testName="Optional" outcome="NotExecuted"/>
              </Results><TestDefinitions>
                <UnitTest id="save" name="Save_private"><TestMethod className="Settings" name="Save"/></UnitTest>
              </TestDefinitions><ResultSummary outcome="Failed"><Counters total="4"/></ResultSummary>
            </TestRun>
            """;
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var summary = Assert.IsType<UiCaseSummary>(TrxCaseSummary.Read(input, default));
        Assert.Equal((1, 2, 1), (summary.Passed, summary.Failed, summary.Skipped));
        Assert.Equal(new UiItemResult("Settings.Save", 1, 1, 1), Assert.Single(summary.Items!));
        Assert.Collection(summary.Failures,
            failure => Assert.Equal(new UiCaseFailure("Settings.Save", new("MenuTests.cs", 42)), failure),
            failure => Assert.Equal(new UiCaseFailure("テスト名未取得", null), failure));
    }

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
