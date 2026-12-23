using System.Globalization;
using System.Net;
using System.Text;
using Gua.Reporting;

namespace Gua.QA.Cli;

// Static index of the adapter's verified files. It has no network, upload,
// approval or image processing code and is never an artifact in the envelope.
internal static class VisualReview
{
    private static string Text(string ja, string en) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja" ? ja : en;

    private static string Escape(string value) => WebUtility.HtmlEncode(value);

    private static string Reason(string code) => code switch
    {
        "matched" => Text("一致", "Matched"),
        "pixel_difference" => Text("画素差分あり", "Pixels differ"),
        "dimension_mismatch" => Text("寸法の違い", "Dimensions differ"),
        "baseline_missing" => Text("基準画像なし", "No baseline"),
        "unreachable" => Text("画面に到達できません", "Screen not reached"),
        "capture_failed" => Text("撮影失敗", "Capture failed"),
        "not_run" => Text("未実行", "Not run"),
        "target_missing" => Text("対象なし", "Target not found"),
        "target_ambiguous" => Text("複数の対象が一致", "Multiple targets matched"),
        "target_hidden" => Text("対象が非表示", "Target hidden"),
        "target_out_of_bounds" => Text("描画範囲外", "Outside the viewport"),
        "target_state_mismatch" => Text("状態が一致しません", "Unexpected state"),
        "target_size_mismatch" => Text("寸法が一致しません", "Unexpected dimensions"),
        "target_unstable" => Text("描画が安定しませんでした", "Target did not stabilize"),
        _ => code
    };

    internal static async Task<string> WriteAsync(string directory, ReportEnvelope envelope, CancellationToken token)
    {
        var points = envelope.VisualCheckpoints!;
        var html = new StringBuilder($$"""
            <!doctype html>
            <html lang="{{Text("ja", "en")}}"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src 'self' file:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <title>Gua QA · {{Escape(envelope.Environment.ProfileId)}} · {{Escape(envelope.RunId)}}</title>
            <style>
            * { box-sizing:border-box }
            body { margin:auto; padding:28px 4vw; max-width:1480px; background:#f5f6fa; color:#202644; font:15px/1.55 system-ui,sans-serif; overflow-wrap:anywhere }
            header, article, nav { background:white; border:1px solid #dfe3ee; border-radius:14px; padding:20px }
            header, h2, .meta, nav a { display:flex; align-items:center; gap:10px; flex-wrap:wrap }
            header { justify-content:space-between; margin-bottom:20px; padding:22px 26px }
            h1, h2, figure, p { margin:0 }
            h1 { font-size:24px; letter-spacing:-.5px }
            h2 { font-size:19px }
            small, .meta, summary, figcaption { color:#53617b; font-size:13px }
            small { font-weight:700; letter-spacing:.04em }
            code { font:13px/1.4 ui-monospace,monospace; user-select:all }
            main { display:grid; grid-template-columns:minmax(170px,18%) minmax(0,1fr); gap:20px; align-items:start }
            nav { position:sticky; top:12px; padding:10px; max-height:90vh; overflow:auto }
            a { color:#463ca7; text-decoration:none }
            nav a { flex-wrap:nowrap; padding:8px; border-radius:7px; font-weight:600 }
            a:hover, a:focus-visible { background:#eeedff }
            nav a:before { content:""; width:9px; height:9px; flex:none; border-radius:50%; background:var(--ink) }
            .failed { --ink:#ad3d25; --tint:#fff0eb }
            .passed { --ink:#127455; --tint:#e2f6ef }
            .skipped { --ink:#69708a; --tint:#f0f1f6 }
            article { scroll-margin:16px; margin-bottom:16px }
            article:target { border-color:#6456d4; box-shadow:0 0 0 2px #dcd9ff }
            h2 span { font-size:13px; padding:3px 10px; color:var(--ink); background:var(--tint); border-radius:16px }
            .meta { margin-top:6px }
            .images { display:grid; gap:14px; grid-template-columns:repeat(3,minmax(0,1fr)); margin-top:16px }
            figcaption { margin-bottom:6px; font-weight:600 }
            figure a { display:grid; place-items:center; background:#192039; padding:8px; aspect-ratio:16/9; border-radius:8px }
            figure a:hover, figure a:focus-visible { background:#192039; outline:3px solid #7465e5 }
            .wide a { aspect-ratio:3 }
            img { width:100%; height:100%; object-fit:contain; min-height:0 }
            summary { cursor:pointer; margin-top:7px }
            @media (max-width:820px) {
              main, .images { grid-template-columns:1fr }
              nav { position:static; display:flex; flex-wrap:wrap; max-height:none }
            }
            </style>
            <header><div><small>Gua QA · {{Escape(envelope.Environment.ProfileId)}}</small>
            <h1>{{Text("Visual レビュー", "Visual review")}}</h1><code>Run {{Escape(envelope.RunId)}}</code></div>
            <div><b>{{points.Count(p => p.Status == "passed")}} / {{points.Count}} {{Text("一致", "matched")}}</b>
            <p>{{Text("画像を選ぶと原寸で開きます。", "Select an image to open the original PNG.")}}</p></div></header>
            <main><nav>
            """);
        foreach (var point in points)
            html.AppendLine($"""<a class="{Escape(point.Status)}" href="#check-{Escape(point.Id)}" title="{Escape(Reason(point.Component?.Failure ?? point.Reason))}">{Escape(point.Id)}</a>""");
        html.AppendLine("</nav><section>");
        foreach (var point in points)
        {
            var component = point.Component;
            var reason = component?.Failure ?? point.Reason;
            var label = component == null ? Text("全画面", "Full screen") :
                $"{component.Target.Id} · {component.Target.State}";
            html.AppendLine($"""
                <article class="{Escape(point.Status)}" id="check-{Escape(point.Id)}">
                <h2>{Escape(point.Id)} <span title="{Escape(reason)}">{Escape(Reason(reason))}</span></h2>
                <div class="meta"><b>{Escape(label)}</b> · {point.Width} × {point.Height} px · {Escape(point.Environment)}
                """);
            if (component?.Crop is {} crop)
                html.Append($" · {Text("切り出し", "Crop")} ({crop.X}, {crop.Y}) / {component.FrameWidth} × {component.FrameHeight}");
            if (point.Reason == "pixel_difference")
                html.Append($" · <b>{point.DifferentPixels:N0} {Text("画素の差分", "different pixels")}</b>");
            html.AppendLine("</div>");
            if (point.Images is {} images)
            {
                html.AppendLine(point.Width >= 3L * point.Height ? """<div class="images wide">""" : """<div class="images">""");
                Image("expected", Text("基準画像", "Expected"), images.Expected);
                Image("actual", Text("実測画像", "Actual"), images.Actual);
                Image("diff", Text("差分画像", "Diff"), images.Diff);
                html.AppendLine("</div>");
            }
            html.AppendLine("</article>");

            void Image(string role, string name, ArtifactReference? file)
            {
                if (file == null) return;
                // All references were verified by LocalReport.SaveAsync. Escape URL
                // segments separately so a literal #, % or ? cannot change the path.
                var path = string.Join("/", file.Path.Split('/').Select(Uri.EscapeDataString));
                html.AppendLine($"""
                    <figure><figcaption>{name}</figcaption>
                    <a href="./{path}"><img src="./{path}" alt="{Escape(point.Id)} · {role}"></a>
                    <details><summary>SHA-256</summary><code>{Escape(file.Sha256)}</code></details></figure>
                    """);
            }
        }
        html.AppendLine("</section></main></html>");
        var output = Path.Combine(directory, "visual-review.html");
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(Encoding.UTF8.GetBytes(html.ToString()), token);
        return output;
    }
}
