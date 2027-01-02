using System.Net;
using System.Security.Cryptography;
using Gua.Reporting;
using static Gua.QA.Cli.CliPrompts;

namespace Gua.QA.Cli;

// A private, self-contained snapshot: no adapter-supplied HTML, remote requests,
// scripts, approval links or mutable image paths. Only the terminal can approve.
internal sealed class BaselinePreview : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("gua-qa-review-");
    private byte[] digest = [];
    internal string FilePath => Path.Combine(directory.FullName, "review.html");

    internal static async Task<BaselinePreview> CreateAsync(string profile, string checkpoint, VisualBaseline key,
        ArtifactReference image, byte[] png, string code, CancellationToken token)
    {
        var preview = new BaselinePreview();
        try
        {
            await using var file = new FileStream(preview.FilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            await using var writer = new StreamWriter(file, leaveOpen: true);
            static string Esc(string s) => WebUtility.HtmlEncode(s);
            await writer.WriteAsync($$"""
                <!doctype html>
                <html lang="{{Text("ja", "en")}}"><meta charset="utf-8">
                <meta name="viewport" content="width=device-width,initial-scale=1">
                <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
                <title>Gua QA · {{Esc(profile)}} / {{Esc(checkpoint)}}</title>
                <style>
                *{box-sizing:border-box}
                body{background:#f5f6fa;color:#202644;font:16px/1.5 system-ui,sans-serif;margin:0 auto;padding:24px 4vw;max-width:1600px;overflow-wrap:anywhere}
                header,footer{display:flex;align-items:center;justify-content:space-between;gap:16px;flex-wrap:wrap}
                header p,footer p{margin:0}
                h1{font-size:24px;margin:0}
                small{font-weight:650;color:#5242b1}
                figure{background:#192039;overflow:auto;max-height:70vh;border-radius:12px;padding:16px;margin:18px 0}
                img{display:block;margin:auto;max-width:100%;cursor:zoom-in}
                input:checked+label img{max-width:none;cursor:zoom-out}
                input{position:absolute;opacity:0}
                input:focus-visible+label img{outline:3px solid #9ad9ff}
                footer{border:1px solid #dfe3ee;padding:16px 22px;border-radius:12px;background:white}
                strong{letter-spacing:.12em;font:700 26px ui-monospace,monospace;color:#4335a0}
                code{font-size:13px;color:#53617b;user-select:all}
                </style>
                <header><div><small>Gua QA · {{Text("実測画像", "Actual image")}}</small>
                <h1>{{Esc(profile)}} / {{Esc(checkpoint)}}</h1></div>
                <p>{{Esc(key.Environment)}} · {{key.Width}} × {{key.Height}} px · {{Esc(key.BaselineBranch ?? "local")}}</p></header>
                <p>{{Text("画像をクリックすると原寸と縮小表示を切り替えます。", "Click the image to switch between fit and actual size.")}}</p>
                <figure><input type="checkbox" id="size"><label for="size"><img alt="{{Text("実測画像を表示できません。承認しないでください。", "Image unavailable. Do not approve.")}}" src="data:image/png;base64,
                """);
            const int chunk = 3 * 16384;
            for (int i = 0; i < png.Length; i += chunk)
            {
                token.ThrowIfCancellationRequested();
                await writer.WriteAsync(Convert.ToBase64String(png, i, Math.Min(chunk, png.Length - i)));
            }
            await writer.WriteAsync($$"""
                "></label></figure>
                <footer><div><small>{{Text("ローカル承認", "Local approval")}}</small>
                <p>{{Text("この画像を基準にする場合のみ、端末に確認コードを入力してください。",
                    "Enter the code in the terminal only if this image should become the baseline.")}}</p></div>
                <strong>{{code}}</strong></footer>
                <p>Run <code>{{Esc(image.RunId)}}</code><br>Baseline <code>{{Esc(key.Name)}}</code><br>
                SHA-256 <code>{{Esc(image.Sha256)}}</code></p></html>
                """);
            await writer.FlushAsync(token);
            file.Position = 0;
            preview.digest = await SHA256.HashDataAsync(file, token);
            return preview;
        }
        catch { preview.Dispose(); throw; }
    }

    internal async Task VerifyAsync(CancellationToken token)
    {
        using var file = File.OpenRead(FilePath);
        var current = await SHA256.HashDataAsync(file, token);
        if (!digest.SequenceEqual(current))
            throw new InvalidDataException("Preview changed during review.");
    }

    public void Dispose()
    {
        File.Delete(FilePath);
        directory.Delete();
    }
}
