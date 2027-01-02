using System.Globalization;
using System.Text.Json;

namespace Gua.QA.Cli.Analysis;

internal sealed record AnalyzeCommand(string? RunId, string? Compare, string? State, AnalysisOptions Options, bool Allow)
{
    internal const string Usage = """
        gua-qa analyze --run <id> [--compare <id>] [--config <file> | --state-directory <dir>]
        gua-qa run [<id> | --profile <id>] [--config <file>] --analyze [options]
        gua-qa run --ui-project <path> --analyze [options]
          [--media images|video] [--events input,event,state,checkpoint [--before-seconds 5] [--after-seconds 60]]
          [--fps 1-10] [--audio] [--estimate | --allow-external-ai]
          Estimate only by default. --allow-external-ai sends media to OpenAI at your expense.
          Supply GUA_QA_OPENAI_API_KEY locally. Review visible and audible data before sending.
        gua-qa analyze send|retry --config <file> --run <id> --analysis <uuid> --approval <file>
        """;

    internal static AnalyzeCommand Parse(string[] args, bool afterRun)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? run = null, compare = null, config = null, state = null;
        string media = "auto";
        string[] events = [];
        int before = 5, after = 60, fps = 1;
        for (int i = 0; i < args.Length; i++)
        {
            var flag = args[i];
            if (!seen.Add(flag)) throw new InvalidDataException();
            string Next() => ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal)
                ? args[i] : throw new InvalidDataException();
            int Number(int max) => int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) &&
                n <= max ? n : throw new InvalidDataException();
            switch (flag)
            {
                case "--run" when !afterRun: run = Next(); Settings.CheckId(run); break;
                case "--config" when !afterRun: config = Next(); break;
                case "--state-directory" when !afterRun: state = Path.GetFullPath(Next()); break;
                case "--compare": compare = Next(); Settings.CheckId(compare); break;
                case "--media": media = Next(); if (media is not ("images" or "video")) throw new InvalidDataException(); break;
                case "--events":
                    events = Next().Split(',');
                    if (events.Distinct().Count() != events.Length ||
                        events.Any(e => e is not ("input" or "event" or "state" or "checkpoint")))
                        throw new InvalidDataException();
                    break;
                case "--before-seconds": before = Number(86400); break;
                case "--after-seconds": after = Number(86400); break;
                case "--fps": fps = Number(10); break;
                case "--audio": case "--estimate": case "--allow-external-ai": break;
                default: throw new InvalidDataException();
            }
        }
        bool allow = seen.Contains("--allow-external-ai");
        if (!afterRun && run == null || run != null && run == compare || config != null && state != null ||
            fps == 0 || before + after == 0 || allow && seen.Contains("--estimate") ||
            events.Length == 0 && (seen.Contains("--before-seconds") || seen.Contains("--after-seconds")))
            throw new InvalidDataException();
        if (config != null) state = Settings.Read(config).StateDirectory;
        if (!afterRun) state ??= Path.GetFullPath("artifacts/gua-qa");
        return new(run, compare, state, new(events, before, after, fps, seen.Contains("--audio"), media), allow);
    }

    internal static async Task<int> ExecuteAsync(string[] args, string? key, CancellationToken token)
    {
        if (args is ["-h" or "--help"]) { Console.WriteLine(Usage); return 0; }
        if (args is ["send" or "retry", "--config", var path, "--run", var run, "--analysis", var analysis,
            "--approval", var approval])
            return await AnalysisDelivery.ExecuteAsync(path, run, analysis, approval, args[0] == "retry", key, token);
        AnalyzeCommand command;
        try { command = Parse(args, false); }
        catch (Exception) { Console.Error.WriteLine(Usage); return 2; }
        return await command.AnalyzeAsync(command.State!, command.RunId!, key, token);
    }

    internal async Task<int> AnalyzeAsync(string state, string runId, string? key, CancellationToken token)
    {
        try
        {
            if (Gua.Reporting.Cloud.ReviewedAnalysis.ContainsLikelySecret(runId) ||
                Compare != null && Gua.Reporting.Cloud.ReviewedAnalysis.ContainsLikelySecret(Compare) ||
                key != null && (runId.Contains(key, StringComparison.Ordinal) || Compare?.Contains(key, StringComparison.Ordinal) == true))
                throw new InvalidDataException();
            Console.Error.WriteLine(Allow
                ? "External AI enabled. Sending selected media to OpenAI incurs charges on your account. Cancel with Ctrl+C."
                : "Estimate only. No media sent. --allow-external-ai sends selected media to OpenAI at your expense.");
            var (result, hash) = await AnalysisJob.RunAsync(state, runId, Compare, Options, Allow, key, token,
                preview: plan => Console.Error.WriteLine(JsonSerializer.Serialize(new { plan.Model, plan.Effort, plan.Estimate }, Settings.Json)));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                result.RunId, result.CompareRunId, result.Status, result.Reason, result.Plan, result.Target, result.Baseline,
                analysisId = hash == null ? (Guid?)null : result.AnalysisId, sha256 = hash, scenes = result.Scenes.Length,
                resultFile = hash == null ? null : $"analysis/{result.AnalysisId:D}.json",
                targetAudio = result.Scenes.Select(s => s.Target?.Audio).OfType<string>().Distinct(),
                baselineAudio = result.Scenes.Select(s => s.Baseline?.Audio).OfType<string>().Distinct()
            }, Settings.Json));
            return result.Status switch
            {
                "cancelled" => 4, "failed" => 3, "partial" when result.Reason != "incompleteCoverage" => 3, _ => 0
            };
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Could not prepare or save the local analysis. The original Run is unchanged.");
            return token.IsCancellationRequested ? 4 : 3;
        }
    }
}
