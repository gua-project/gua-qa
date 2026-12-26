using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Reporting;

namespace Gua.QA.Cli.Analysis;

// Keep a verified, seekable snapshot. FFmpeg sees a fixed file name, never a manifest path or URL.
internal sealed class Movie : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("gua-qa-media-");
    private FileStream? snapshot;
    private long originUs;
    private long[] pts = [];
    internal Sample[] Frames { get; private set; } = [];
    internal long DurationUs { get; private set; }
    internal bool HasAudio { get; private set; }
    private static readonly string[] Input = ["-protocol_whitelist", "file", "-f", "mov", "-enable_drefs", "0", "-i", "source.mp4"];

    public void Dispose()
    {
        snapshot?.Dispose();
        scratch.Delete(recursive: true);
    }

    internal static async Task<Movie> OpenAsync(LocalReport report, ArtifactReference file, PlaytestTimeline? timeline,
        CancellationToken token)
    {
        if (file.RunId != report.RunId || file.Bytes is <= 0 or > 2_147_483_648L) throw new AnalysisException("invalidVideo");
        var movie = new Movie();
        try
        {
            using var input = report.OpenArtifact(file.Path);
            if (input.Length != file.Bytes) throw new AnalysisException("invalidVideo");
            var path = Path.Combine(movie.scratch.FullName, "source.mp4");
            await using (var copy = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(copy, token);
            movie.snapshot = File.OpenRead(path);
            if (movie.snapshot.Length != file.Bytes || !Convert.ToHexStringLower(await SHA256.HashDataAsync(movie.snapshot, token))
                .Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new AnalysisException("videoChanged");
            await movie.ProbeAsync(timeline, token);
            return movie;
        }
        catch { movie.Dispose(); throw; }
    }

    private static long Us(long ticks, int numerator, int denominator)
    {
        var us = ((Int128)ticks * numerator * 1_000_000 + denominator / 2) / denominator;
        if (us < 0 || us > 86_400_000_000L) throw new AnalysisException("invalidTimestamp");
        return (long)us;
    }

    private async Task ProbeAsync(PlaytestTimeline? timeline, CancellationToken token)
    {
        var bytes = await ExecuteAsync("ffprobe", ["-v", "error", "-show_entries",
            "stream=index,codec_type,width,height,time_base,start_pts,duration_ts:packet=stream_index,pts,duration",
            "-of", "json=compact=1", .. Input], 32 * 1024 * 1024, token);
        using var info = JsonDocument.Parse(bytes);
        var streams = info.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        if (streams.Where(s => s.GetProperty("codec_type").GetString() == "video").ToArray() is not [var video])
            throw new AnalysisException("invalidVideo");
        HasAudio = streams.Any(s => s.GetProperty("codec_type").GetString() == "audio");
        int width = video.GetProperty("width").GetInt32(), height = video.GetProperty("height").GetInt32();
        if (width <= 0 || height <= 0 || (long)width * height > 16_777_216 ||
            timeline != null && (timeline.Width != width || timeline.Height != height))
            throw new AnalysisException("invalidVideoDimensions");
        var timeBase = video.GetProperty("time_base").GetString()!.Split('/');
        int n = int.Parse(timeBase[0], CultureInfo.InvariantCulture), d = int.Parse(timeBase[1], CultureInfo.InvariantCulture);
        if (n <= 0 || d <= 0) throw new AnalysisException("invalidTimestamp");
        int stream = video.GetProperty("index").GetInt32();
        pts = [.. info.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => p.GetProperty("stream_index").GetInt32() == stream)
            .Select(p => p.GetProperty("pts").GetInt64()).Order()];
        if (pts.Length == 0 || pts[0] < 0 || timeline != null && pts.Length != timeline.Frames.Count)
            throw new AnalysisException("frameCountMismatch");
        originUs = Us(pts[0], n, d);
        DurationUs = Us(checked(video.GetProperty("start_pts").GetInt64() +
            video.GetProperty("duration_ts").GetInt64()), n, d) - originUs;
        Frames = new Sample[pts.Length];
        for (int i = 0; i < Frames.Length; i++)
        {
            var us = Us(pts[i], n, d);
            var frame = timeline?.Frames[i];
            if (us - originUs >= DurationUs || i > 0 && us - originUs <= Frames[i - 1].MediaUs ||
                frame != null && us != Us(frame.Pts, timeline!.TimeBaseNumerator, timeline.TimeBaseDenominator))
                throw new AnalysisException("timelineMismatch");
            Frames[i] = new(i, frame?.Pts ?? pts[i], us - originUs, frame?.RunUs);
        }
    }

    private static string Seconds(long us) => (us / 1_000_000m).ToString("0.000000", CultureInfo.InvariantCulture);

    internal async Task<MediaInput> ReadAsync(Sample[] samples, Interval part, string audio, CancellationToken token)
    {
        // Select the verified presentation timestamps, including VFR frames. No synthetic FPS conversion.
        var select = string.Join('+', samples.Select(s => FormattableString.Invariant($"eq(pts,{pts[s.Number]})")));
        var filter = $"select='{select}',scale='min(960,iw)':'min(960,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";
        string[] input = ["-v", "error", "-nostdin", "-xerror", "-copyts", "-ss",
            Seconds(Math.Max(0, part.StartUs - 1_000_000)), "-noautorotate", .. Input, "-map_metadata", "-1"];
        await ExecuteAsync("ffmpeg", [.. input, "-map", "0:v:0", "-an", "-vf", filter, "-fps_mode", "passthrough",
            "-frames:v", samples.Length.ToString(CultureInfo.InvariantCulture), "-c:v", "mjpeg", "-q:v", "3",
            "-f", "image2", "sample-%03d.jpg"], 0, token);
        List<byte[]> frames = [];
        for (int i = 1; i <= samples.Length; i++)
        {
            string path = Path.Combine(scratch.FullName, FormattableString.Invariant($"sample-{i:000}.jpg"));
            if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 2_000_000)
                throw new AnalysisException("frameUnavailable");
            frames.Add(await File.ReadAllBytesAsync(path, token));
            File.Delete(path);
        }

        byte[]? pcm = null;
        if (audio == "enabled")
        {
            try
            {
                var trim = $"atrim=start={Seconds(originUs + part.StartUs)}:end={Seconds(originUs + part.EndUs)}";
                pcm = await ExecuteAsync("ffmpeg", [.. input, "-map", "0:a:0", "-vn", "-af", trim,
                    "-ac", "1", "-ar", "16000", "-f", "s16le", "pipe:1"], 1024 * 1024, token);
                long expected = (part.EndUs - part.StartUs) * 32_000 / 1_000_000;
                if (pcm.Length == 0 || Math.Abs(pcm.Length - expected) > 1600)
                {
                    pcm = null;
                    audio = "incomplete";
                }
                else audio = "used";
            }
            catch (AnalysisException) { audio = "failed"; }
        }
        return new([.. frames], pcm, audio);
    }

    private async Task<byte[]> ExecuteAsync(string name, string[] arguments, int limit, CancellationToken token)
    {
        var exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var binary = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(dir => Path.Combine(dir, exe)).FirstOrDefault(File.Exists)
            ?? throw new AnalysisException("ffmpegMissing");
        var start = new ProcessStartInfo(binary)
        {
            UseShellExecute = false, WorkingDirectory = scratch.FullName, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        if (OperatingSystem.IsWindows()) start.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = Process.Start(start) ?? throw new AnalysisException("decoderUnavailable");
        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, deadline.Token);
            var output = process.StandardOutput.BaseStream;
            using var data = new MemoryStream();
            byte[] buffer = new byte[65536];
            int read;
            while ((read = await output.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (data.Length + read > limit) throw new AnalysisException("decoderOutputLimit");
                data.Write(buffer, 0, read);
            }
            await process.WaitForExitAsync(deadline.Token);
            await errors;
            if (process.ExitCode != 0) throw new AnalysisException("decoderFailed");
            return data.ToArray();
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }
    }
}
