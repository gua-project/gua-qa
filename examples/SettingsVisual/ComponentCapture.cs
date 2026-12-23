using System.Diagnostics;
using System.Text.Json;
using Gua.Reporting;
using Gua.Testing.Godot;
using StbImageSharp;

namespace SettingsVisual;

internal sealed class TargetException(string reason) : Exception(reason);

internal static class ComponentCapture
{
    // The Gua 1.5 typed Godot node omits bounds. Use the same bridge's UI tree,
    // including all matches, so a duplicate ID never selects an arbitrary node.
    internal static VisualCrop Locate(string treeJson, VisualTarget target, int frameWidth, int frameHeight,
        VisualViewport? viewport)
    {
        using var doc = JsonDocument.Parse(treeJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var matches = doc.RootElement.GetProperty("nodes").EnumerateArray()
            .Where(n => n.GetProperty("id").GetString() == target.Id).Take(2).ToArray();
        if (matches.Length == 0) throw new TargetException("target_missing");
        if (matches.Length > 1) throw new TargetException("target_ambiguous");
        var node = matches[0];
        if (!node.GetProperty("visible").GetBoolean()) throw new TargetException("target_hidden");
        bool enabled = node.GetProperty("enabled").GetBoolean();
        if (!(target.State switch
        {
            "normal" => enabled,
            "disabled" => !enabled,
            "open" => target.Id == "settings-menu" && doc.RootElement.GetProperty("screen").GetString() == "settings",
            _ => false
        })) throw new TargetException("target_state_mismatch");

        var view = viewport ?? new VisualViewport(frameWidth, frameHeight, 0, 0, frameWidth, frameHeight);
        view.Validate(frameWidth, frameHeight);
        if (!node.TryGetProperty("bounds", out var bounds) || bounds.ValueKind != JsonValueKind.Object)
            throw new TargetException("target_out_of_bounds");
        double Read(string name) => bounds.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
                ? number : throw new TargetException("target_out_of_bounds");
        double x = Read("x"), y = Read("y"), w = Read("w"), h = Read("h");
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x + w > view.LogicalWidth || y + h > view.LogicalHeight)
            throw new TargetException("target_out_of_bounds");
        // Round outwards, never clip an off-screen control or include a letterbox.
        int left = (int)Math.Floor(x * view.Width / view.LogicalWidth);
        int top = (int)Math.Floor(y * view.Height / view.LogicalHeight);
        int right = (int)Math.Ceiling((x + w) * view.Width / view.LogicalWidth);
        int bottom = (int)Math.Ceiling((y + h) * view.Height / view.LogicalHeight);
        var crop = new VisualCrop(left + view.X, top + view.Y, right - left, bottom - top);
        if (crop.Width == view.Width && crop.Height == view.Height || crop.Width <= 0 || crop.Height <= 0)
            throw new TargetException("target_out_of_bounds");
        if (crop.Width != target.Width || crop.Height != target.Height)
            throw new TargetException("target_size_mismatch");
        return crop;
    }

    internal static (VisualCrop Crop, byte[] Png) Capture(GuaRemoteContext context, VisualTarget target,
        int frameWidth, int frameHeight, VisualViewport? viewport, TimeSpan timeout)
    {
        VisualCrop LocateNow() => Locate(context.GetUiTreeJson(), target, frameWidth, frameHeight, viewport);
        var watch = Stopwatch.StartNew();
        var start = context.GetContextStatus();
        var previous = LocateNow();
        byte[]? candidate = null;
        while (watch.Elapsed < timeout)
        {
            var ready = context.GetContextStatus();
            var remaining = timeout - watch.Elapsed;
            if (ready.SessionEpoch != start.SessionEpoch || remaining <= TimeSpan.Zero) break;
            GuaScreenshot frame;
            try { frame = context.CaptureScreenshot(remaining, afterFrameSequence: ready.FrameSequence); }
            catch (GuaScreenshotException e) when (e.Error is GuaScreenshotError.Timeout or GuaScreenshotError.StaleSession)
            { break; }
            if (frame.SessionEpoch != ready.SessionEpoch || frame.FrameSequence <= ready.FrameSequence) break;
            if (frame.Width != frameWidth || frame.Height != frameHeight)
                throw new TargetException("target_size_mismatch");
            var current = LocateNow();
            if (context.GetContextStatus().SessionEpoch != start.SessionEpoch) break;
            // Geometry alone can settle before the label or fade does. Compare
            // two fresh crops, ignoring all pixels outside the selected region.
            var png = current == previous ? CropPng(frame, current) : null;
            if (png != null && png.AsSpan().SequenceEqual(candidate)) return (current, png);
            candidate = png;
            previous = current;
        }
        throw new TargetException("target_unstable");
    }

    // No intermediate screenshot is written. The pixels include any overlay drawn
    // inside this rectangle, exactly as seen by the player.
    internal static byte[] CropPng(GuaScreenshot frame, VisualCrop crop)
    {
        crop.Validate(frame.Width, frame.Height);
        var source = ImageResult.FromMemory(frame.DecodePng(), ColorComponents.RedGreenBlueAlpha);
        if (source.Width != frame.Width || source.Height != frame.Height)
            throw new TargetException("target_size_mismatch");
        var pixels = new byte[checked(crop.Width * crop.Height * 4)];
        for (int row = 0; row < crop.Height; row++)
            Buffer.BlockCopy(source.Data, checked(((row + crop.Y) * source.Width + crop.X) * 4),
                pixels, row * crop.Width * 4, crop.Width * 4);
        using var output = new MemoryStream();
        new StbImageWriteSharp.ImageWriter().WritePng(pixels, crop.Width, crop.Height,
            StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, output);
        return output.ToArray();
    }
}
