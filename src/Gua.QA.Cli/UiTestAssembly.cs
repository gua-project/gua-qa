using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal static class UiTestAssembly
{
    private const string ResultName = "ui.trx";
    private const string TrxNamespace = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    internal static ProcessStartInfo StartInfo(string assembly, string directory)
    {
        var start = new ProcessStartInfo("dotnet");
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add("--ResultsDirectory:" + directory);
        start.ArgumentList.Add("--Logger:trx;LogFileName=" + ResultName);
        return start;
    }

    internal static async Task<(int Exit, IReadOnlyList<ArtifactReference> Artifacts, UiCaseSummary? Cases)> ReadResultAsync(
        LocalReport report, int exit, CancellationToken token, Gua.Execution.CheckoutSources? sources = null)
    {
        var result = new FileInfo(Path.Combine(report.DirectoryPath, ResultName));
        if (!result.Exists) return (exit == 0 ? 1 : exit, [], null);
        if (result.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(report.DirectoryPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked UI result path.");

        using var input = result.OpenRead();
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token));
        var artifact = new ArtifactReference(report.RunId, "ui-test-results", ResultName, input.Length, hash);
        input.Position = 0;
        var cases = TrxCaseSummary.Read(input, token, sources);
        if (exit != 0) return (exit, [artifact], cases);
        input.Position = 0;
        // VSTest can return zero when the assembly has no runnable tests.
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        try
        {
            if (reader.MoveToContent() == XmlNodeType.Element && reader.LocalName == "TestRun" &&
                reader.NamespaceURI == TrxNamespace && reader.ReadToDescendant("ResultSummary", TrxNamespace) &&
                reader.Depth == 1 && reader.GetAttribute("outcome") is "Completed" or "Passed" &&
                reader.ReadToDescendant("Counters", TrxNamespace) && reader.Depth == 2 &&
                long.TryParse(reader.GetAttribute("passed"), out var passed) && passed > 0 &&
                long.TryParse(reader.GetAttribute("executed"), out var executed) && executed == passed)
            {
                while (reader.Read()) token.ThrowIfCancellationRequested();
                return (0, [artifact], cases);
            }
        }
        catch (XmlException) { /* Preserve the malformed TRX with a failed result. */ }
        return (1, [artifact], cases);
    }
}
