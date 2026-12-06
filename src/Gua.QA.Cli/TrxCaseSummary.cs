using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal static class TrxCaseSummary
{
    private static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    internal static UiCaseSummary? Read(Stream input, CancellationToken token)
    {
        // Large diagnostic output stays available in the local TRX.
        if (input.Length > 64 * 1024 * 1024) return null;
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        XElement root;
        try { root = XElement.Load(reader); }
        catch (XmlException) { return null; }
        if (root.Name != Ns + "TestRun" || root.Element(Ns + "Results") is not {} results ||
            root.Element(Ns + "ResultSummary")?.Element(Ns + "Counters") is not {} counters) return null;

        int passed = 0, failed = 0, skipped = 0;
        var failures = new List<UiCaseFailure>();
        foreach (var item in results.Descendants(Ns + "UnitTestResult"))
        {
            token.ThrowIfCancellationRequested();
            if (item.Element(Ns + "InnerResults")?.HasElements == true) continue;
            switch ((string?)item.Attribute("outcome"))
            {
                case "Passed": passed++; break;
                case "NotExecuted":
                case "Skipped": skipped++; break;
                case "Failed":
                case "Error":
                case "Timeout":
                case "Aborted":
                    failed++;
                    if (failures.Count < 256)
                    {
                        // Theory display names can contain argument values. Share only the name.
                        var name = ((string?)item.Attribute("testName") ?? "").Split('(', 2)[0].Trim();
                        if (name.Length == 0) return null;
                        name = new string(name.Take(512).Select(c => char.IsControl(c) ? ' ' : c).ToArray());
                        var stack = item.Element(Ns + "Output")?.Element(Ns + "ErrorInfo")?.Element(Ns + "StackTrace");
                        failures.Add(new(name, Location(stack?.Value)));
                    }
                    break;
                default: return null;
            }
        }
        if (passed + failed + skipped == 0 ||
            (int.TryParse((string?)counters.Attribute("total"), out int total) && total != passed + failed + skipped))
            return null;
        return new(passed, failed, skipped, failures);
    }

    private static UiFailureLocation? Location(string? stack)
    {
        if (stack == null) return null;
        foreach (var frame in stack.Split('\n'))
        {
            // .NET stack frame or VSTest's file(line,column): at Method format.
            var match = Regex.Match(frame.Trim(), @"\s+in\s+(?<file>.+):line\s+(?<line>\d+)$");
            if (!match.Success)
                match = Regex.Match(frame.Trim(), @"^(?<file>.+?)\((?<line>\d+)(?:,\d+)?\):\s");
            if (!match.Success || !int.TryParse(match.Groups["line"].Value, out var line) || line < 1) continue;
            var file = match.Groups["file"].Value.Replace('\\', '/').Split('/')[^1];
            if (file.Length is > 0 and <= 255 && !file.Contains(':') && !file.Any(char.IsControl))
                return new(file, line);
        }
        return null;
    }
}
