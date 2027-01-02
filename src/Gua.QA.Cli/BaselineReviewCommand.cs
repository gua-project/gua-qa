using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Reporting;
using static Gua.QA.Cli.CliPrompts;

namespace Gua.QA.Cli;

internal static class BaselineReviewCommand
{
    private sealed record Candidate(VisualBaseline Key, ArtifactReference Image, string Checkpoint);

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken token, CliPrompts? prompts = null,
        Action<string>? open = null)
    {
        if (args is ["--help" or "-h"])
        {
            Console.WriteLine("""
                gua-qa baseline review [<profile> | --profile <id>] [--config <file>] [--run <id>] [--checkpoint <id>] [--no-open]
                Review one actual PNG from the latest completed Visual run for the selected profile.
                --no-open prints the local preview path instead of opening the browser. A terminal is required.
                """);
            return 0;
        }
        try
        {
            var options = CliOptions.Parse(args, ["--profile"], ["--profile", "--run", "--checkpoint"], ["--no-open"]);
            prompts ??= ConsoleSession();
            if (!prompts.Interactive)
                throw new InvalidDataException("Review requires a terminal. For automation use baseline approve with --reviewed-sha256.");
            string path = options.ConfigPath();
            var (settings, document) = ConfigEdit.Read(path);
            string? runId = options.Take("--run");
            var specified = runId == null ? null : await LocalRuns.Open(settings.StateDirectory, runId).ReadEnvelopeAsync(token);
            var visual = settings.Profiles.Where(p => p.Value.Test is { Type: "visual" } test &&
                (test.Baseline != null || test.Scenario != null)).ToDictionary();
            if (visual.Count == 0) throw new InvalidDataException("Configure a Visual baseline or scenario before review.");
            var choices = settings with { Profiles = visual,
                DefaultProfile = settings.DefaultProfile is { } id && visual.ContainsKey(id) ? id : null };
            string profile = await prompts.SelectProfileAsync(choices, options.Take("--profile") ?? specified?.Environment.ProfileId, token);
            var envelope = specified ?? await LocalRuns.LatestAsync(settings.StateDirectory, profile, token)
                ?? throw new InvalidDataException($"No completed Visual run found for {profile}.");
            var report = LocalRuns.Open(settings.StateDirectory, envelope.RunId);
            var target = await SelectAsync(settings, profile, report, envelope, options.Take("--checkpoint"), prompts, token);
            var cache = new LocalBaselines(settings.StateDirectory, target.Key, settings.Cloud);
            Settings.Hash(target.Image.Sha256, 64);
            byte[] bytes;
            using (var file = report.OpenArtifact(target.Image.Path))
            {
                if (file.Length != target.Image.Bytes) throw new InvalidDataException("Actual image size changed.");
                bytes = cache.ReadVerified(file, target.Image.Sha256);
            }

            string code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            Console.WriteLine($"Run {envelope.RunId}  {profile} / {target.Checkpoint}  {target.Key.Environment}  {target.Key.Width}x{target.Key.Height}");
            Console.WriteLine($"SHA-256: {target.Image.Sha256}");
            using (var preview = await BaselinePreview.CreateAsync(profile, target.Checkpoint, target.Key, target.Image, bytes, code, token))
            {
                Console.WriteLine($"Preview: {preview.FilePath}");
                if (!options.Has("--no-open"))
                {
                    try
                    {
                        if (open != null) open(preview.FilePath);
                        else Process.Start(new ProcessStartInfo(preview.FilePath) { UseShellExecute = true })?.Dispose();
                    }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException or IOException)
                    {
                        Console.Error.WriteLine("Open the preview file manually to review the actual PNG.");
                    }
                }
                string reply = await prompts.AskAsync(Text("画像を確認し、ローカル承認する場合のみプレビューの確認コードを入力してください（Enter で中止）:",
                    "After inspecting the image, enter the preview code to approve locally (Enter cancels):"), token);
                if (reply.Length == 0) return 4;
                if (reply != code) throw new InvalidDataException("Incorrect preview code. No baseline was approved.");
                await preview.VerifyAsync(token);
            }

            // The preview is a snapshot. Refuse to publish if the configuration, role,
            // metadata or underlying PNG changed while the reviewer was looking at it.
            if (!JsonNode.DeepEquals(document, ConfigEdit.Read(path).Document))
                throw new InvalidDataException("Configuration changed during review.");
            var current = await SelectAsync(settings, profile, report, await report.ReadEnvelopeAsync(token),
                target.Checkpoint, prompts, token);
            if (current != target) throw new InvalidDataException("Review target changed.");
            token.ThrowIfCancellationRequested();
            using var actual = report.OpenArtifact(target.Image.Path);
            Console.WriteLine($"Approved locally: {cache.Approve(actual, target.Image.Sha256)}");
            if (target.Key.Sha256 != null) Console.WriteLine("The profile's pinned SHA-256 still takes precedence.");
            return 0;
        }
        catch (OperationCanceledException) { return 4; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or JsonException or InvalidOperationException
            or FormatException or KeyNotFoundException)
        {
            Console.Error.WriteLine(e.Message); return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or Win32Exception)
        {
            Console.Error.WriteLine(e.Message); return 3;
        }
    }

    private static async Task<Candidate> SelectAsync(Settings settings, string profile, LocalReport report,
        ReportEnvelope envelope, string? checkpoint, CliPrompts prompts, CancellationToken token)
    {
        if (envelope.Environment.ProfileId != profile || envelope.TestType != "visual" || envelope.RunId != report.RunId)
            throw new InvalidDataException("Run does not match the visual profile.");
        var test = settings.Profiles[profile].Test;
        if (test.Scenario is { } scenario)
        {
            var available = envelope.VisualCheckpoints?.Where(p => p.Reason is "matched" or "pixel_difference" or "baseline_missing" or "dimension_mismatch")
                .Where(p => p.Artifacts.Any(a => a is { Kind: "image" } && Path.GetFileName(a.Path) == "actual.png"))
                .ToArray() ?? [];
            if (available.Length == 0) throw new InvalidDataException("No captured checkpoint in this run.");
            foreach (var item in available) Settings.CheckId(item.Id);
            if (checkpoint == null)
            {
                int index = available.Length == 1 ? 0 : await prompts.ChooseAsync(Text("確認する画面", "Select a checkpoint"),
                    available.Select(p => $"{p.Id} ({p.Reason})").ToArray(), token);
                checkpoint = available[index].Id;
            }
            if (!available.Any(p => p.Id == checkpoint)) throw new InvalidDataException("No actual image for this checkpoint.");
            var (key, actual) = VisualScenarioReport.ReviewTarget(envelope, scenario, checkpoint);
            return new(key, actual, checkpoint);
        }

        var single = test.Baseline!;
        if (checkpoint != null && checkpoint != single.Name) throw new InvalidDataException("Unknown single-screen baseline.");
        if (envelope.VisualCheckpoints is { } points)
        {
            if (points is not [var point] || point.Id != single.Name || point.Environment != single.Environment ||
                point.Width != single.Width || point.Height != single.Height || point.BaselineBranch != single.BaselineBranch ||
                point.Component != null || single.BaselineBranch == null)
                throw new InvalidDataException("Run does not match the configured baseline.");
        }
        else if (single.BaselineBranch != null) throw new InvalidDataException("Run has no baseline branch.");

        // Ordinary single-screen runs carry the comparison key in comparison.json.
        ArtifactReference Find(string kind, string filename)
        {
            var files = envelope.Artifacts.Where(a => a.RunId == report.RunId && a.Kind == kind &&
                Path.GetFileName(a.Path) == filename).Take(2).ToArray();
            if (files is not [var file] || envelope.VisualCheckpoints is [var point] && !point.Artifacts.Contains(file))
                throw new InvalidDataException($"Expected one verified {filename}.");
            return file;
        }
        var image = Find("image", "actual.png");
        var comparison = Find("comparison", "comparison.json");
        using var record = JsonDocument.Parse(await report.ReadVerifiedAsync(comparison, 65536, token),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (record.RootElement.GetProperty("name").GetString() != "test-" + single.Name ||
            record.RootElement.GetProperty("variant").GetString() != "env-" + single.Environment)
            throw new InvalidDataException("Comparison does not match the baseline name and environment.");
        return new(single, image, single.Name);
    }
}
