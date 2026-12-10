namespace AppleLive.Core.Domain;

public readonly record struct VideoDrawLayout(
    double DrawX,
    double DrawY,
    double DrawWidth,
    double DrawHeight,
    int RotationDegrees);

/// <summary>
/// Computes draw rectangles and normalized clockwise rotation angles for libmpv software frames
/// whose QuickTime displaymatrix rotation is reported separately from decoded frame dimensions.
/// </summary>
public static class VideoRenderGeometry
{
    public static int NormalizeRotationDegrees(long rawDegrees)
    {
        var mod = (int)((rawDegrees % 360 + 360) % 360);
        return mod is 0 or 90 or 180 or 270 ? mod : 0;
    }

    public static VideoDrawLayout ComputeDrawLayout(
        double viewportWidth,
        double viewportHeight,
        double sourceWidth,
        double sourceHeight,
        int rotationDegrees,
        bool fillViewport)
    {
        var rot = NormalizeRotationDegrees(rotationDegrees);
        var swap = rot is 90 or 270;
        var dispW = swap ? sourceHeight : sourceWidth;
        var dispH = swap ? sourceWidth : sourceHeight;

        var scale = fillViewport
            ? Math.Max(viewportWidth / dispW, viewportHeight / dispH)
            : Math.Min(viewportWidth / dispW, viewportHeight / dispH);

        var drawW = sourceWidth * scale;
        var drawH = sourceHeight * scale;
        var drawX = (viewportWidth - drawW) / 2.0;
        var drawY = (viewportHeight - drawH) / 2.0;
        return new VideoDrawLayout(drawX, drawY, drawW, drawH, rot);
    }
}
