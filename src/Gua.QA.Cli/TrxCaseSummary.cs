using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Gua.Reporting;

namespace Gua.QA.Cli;

internal static class TrxCaseSummary
{
    private static readonly XNamespace Ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    internal static UiCaseSummary? Read(Stream input, CancellationToken token, Gua.Execution.CheckoutSources? sources = null)
    {
        // Large diagnostic output stays available in the local TRX.
        if (input.Length > 64 * 1024 * 1024) return null;
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        XElement root;
        try { root = XElement.Load(reader); }
        catch (XmlException) { return null; }
        if (root.Name != Ns + "TestRun" || root.Element(Ns + "Results") is not {} results ||
            root.Element(Ns + "ResultSummary")?.Element(Ns + "Counters") is not {} counters) return null;

        var definitions = (root.Element(Ns + "TestDefinitions")?.Elements(Ns + "UnitTest") ?? [])
            .Where(test => !string.IsNullOrWhiteSpace((string?)test.Attribute("id")))
            .ToLookup(test => (string)test.Attribute("id")!, StringComparer.OrdinalIgnoreCase);

        int passed = 0, failed = 0, skipped = 0;
        var failures = new List<UiCaseFailure>();
        var items = new Dictionary<string, UiItemResult>(StringComparer.Ordinal);
        foreach (var item in results.Descendants(Ns + "UnitTestResult"))
        {
            token.ThrowIfCancellationRequested();
            if (item.Element(Ns + "InnerResults")?.HasElements == true) continue;
            var matches = definitions[(string?)item.Attribute("testId") ?? ""].Take(2).ToArray();
            var method = matches.Length == 1 ? matches[0].Element(Ns + "TestMethod") : null;
            var name = MethodIdentity(method);
            var outcome = (string?)item.Attribute("outcome");
            switch (outcome)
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
                        var stack = item.Element(Ns + "Output")?.Element(Ns + "ErrorInfo")?.Element(Ns + "StackTrace");
                        failures.Add(new(name ?? "テスト名未取得", Location(stack?.Value, sources)));
                    }
                    break;
                default: return null;
            }
            if (name != null && (items.ContainsKey(name) || items.Count < 1024))
            {
                var current = items.GetValueOrDefault(name) ?? new(name, 0, 0, 0);
                items[name] = outcome switch
                {
                    "Passed" => current with { Passed = current.Passed + 1 },
                    "Skipped" or "NotExecuted" => current with { Skipped = current.Skipped + 1 },
                    _ => current with { Failed = current.Failed + 1 }
                };
            }
        }
        if (passed + failed + skipped == 0 ||
            (int.TryParse((string?)counters.Attribute("total"), out int total) && total != passed + failed + skipped))
            return null;
        return new(passed, failed, skipped, failures, items.Values.ToArray());
    }

    private static string? MethodIdentity(XElement? method)
    {
        var type = (string?)method?.Attribute("className");
        var member = (string?)method?.Attribute("name");
        if (string.IsNullOrEmpty(type) || string.IsNullOrEmpty(member) || type.Length + member.Length + 1 > 512)
            return null;
        const string identifier = @"[\p{L}_][\p{L}\p{M}\p{Nd}_]*";
        if (!Regex.IsMatch(type, $@"\A{identifier}(?:[.+]{identifier})*\z") ||
            !Regex.IsMatch(member, $@"\A{identifier}\z")) return null;
        return $"{type}.{member}";
    }

    private static UiFailureLocation? Location(string? stack, Gua.Execution.CheckoutSources? sources)
    {
        if (stack == null) return null;
        foreach (var frame in stack.Split('\n'))
        {
            // .NET stack frame or VSTest's file(line,column): at Method format.
            var match = Regex.Match(frame.Trim(), @"\s+in\s+(?<file>.+):line\s+(?<line>\d+)$");
            if (!match.Success)
                match = Regex.Match(frame.Trim(), @"^(?<file>.+?)\((?<line>\d+)(?:,\d+)?\):\s");
            if (!match.Success || !int.TryParse(match.Groups["line"].Value, out var line) || line < 1) continue;
            var path = match.Groups["file"].Value;
            var file = path.Replace('\\', '/').Split('/')[^1];
            if (file.Length is > 0 and <= 255 && file is not ("." or "..") && !file.Contains(':') && !file.Any(char.IsControl))
                return new(file, line) { RepositoryRelativePath = sources?.Resolve(path) };
        }
        return null;
    }
}
