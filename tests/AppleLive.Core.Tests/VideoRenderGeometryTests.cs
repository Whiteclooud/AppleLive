using AppleLive.Core.Domain;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class VideoRenderGeometryTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 90)]
    [InlineData(180, 180)]
    [InlineData(270, 270)]
    [InlineData(-90, 270)]
    [InlineData(450, 90)]
    [InlineData(45, 0)]
    public void NormalizeRotationDegrees_ReturnsExpectedQuadrant(long input, int expected)
    {
        Assert.Equal(expected, VideoRenderGeometry.NormalizeRotationDegrees(input));
    }

    [Fact]
    public void ComputeDrawLayout_Uniform90DegreePortraitVideo_FitsViewportHeightWithoutClipping()
    {
        // Decoded buffer is landscape 1920x1440 with 90° clockwise displaymatrix -> portrait 3:4 (450x600) in 1000x600 viewport
        var layout = VideoRenderGeometry.ComputeDrawLayout(
            viewportWidth: 1000,
            viewportHeight: 600,
            sourceWidth: 1920,
            sourceHeight: 1440,
            rotationDegrees: 90,
            fillViewport: false);

        Assert.Equal(90, layout.RotationDegrees);
        Assert.Equal(600, layout.DrawWidth, precision: 3);
        Assert.Equal(450, layout.DrawHeight, precision: 3);
        Assert.Equal(200, layout.DrawX, precision: 3);
        Assert.Equal(75, layout.DrawY, precision: 3);
    }

    [Fact]
    public void ComputeDrawLayout_UniformToFill90DegreePortraitVideo_CoversSquareTile()
    {
        // Decoded buffer 1920x1440 (disp 1440x1920) filling a 200x200 tile -> rotated display covers 200 x 266.67
        var layout = VideoRenderGeometry.ComputeDrawLayout(
            viewportWidth: 200,
            viewportHeight: 200,
            sourceWidth: 1920,
            sourceHeight: 1440,
            rotationDegrees: 90,
            fillViewport: true);

        Assert.Equal(90, layout.RotationDegrees);
        Assert.Equal(266.667, layout.DrawWidth, precision: 2);
        Assert.Equal(200, layout.DrawHeight, precision: 3);
    }
}
