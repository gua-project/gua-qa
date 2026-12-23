namespace Gua.Reporting;

public sealed record VisualTarget(string Id, string State, int Width, int Height);

public sealed record VisualCapture(string Id, string State, int FrameWidth, int FrameHeight,
    VisualCrop? Crop = null, string? Failure = null);

public sealed record VisualImages(ArtifactReference Actual, ArtifactReference? Expected = null, ArtifactReference? Diff = null);

// Half-open rectangle in physical pixels from the top left of the captured frame.
public sealed record VisualCrop(int X, int Y, int Width, int Height)
{
    public void Validate(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || X < 0 || Y < 0 || Width <= 0 || Height <= 0 ||
            Width > frameWidth - X || Height > frameHeight - Y ||
            Width == frameWidth && Height == frameHeight)
            throw new InvalidDataException("Expected a proper subregion of the screenshot.");
    }
}

public sealed record VisualComponent(VisualTarget Target, int FrameWidth, int FrameHeight,
    string Environment, string BaselineName, VisualCrop? Crop = null, string? Failure = null);

// Logical UI coordinates may be scaled and letterboxed inside the captured image.
public sealed record VisualViewport(int LogicalWidth, int LogicalHeight, int X, int Y, int Width, int Height)
{
    public void Validate(int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || LogicalWidth <= 0 || LogicalHeight <= 0 || Width <= 0 || Height <= 0 ||
            X < 0 || Y < 0 || Width > frameWidth - X || Height > frameHeight - Y)
            throw new InvalidDataException("Invalid render viewport.");
    }
}
