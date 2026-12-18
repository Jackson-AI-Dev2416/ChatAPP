using System.Drawing;
using Ts3Messenger.Services;
using Xunit;

namespace Ts3Messenger.Tests;

public class SnapshotCaptureTests
{
    [Fact]
    public void GraphicsCapture_ReturnsTheRequestedRegion()
    {
        var origin = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
        Assert.True(origin.Width > 80 && origin.Height > 60);
        using var bitmap = GraphicsRegionCapture.TryCapture(origin.X, origin.Y, 80, 60);
        Assert.NotNull(bitmap);
        Assert.Equal(80, bitmap!.Width);
        Assert.Equal(60, bitmap.Height);
    }
}
