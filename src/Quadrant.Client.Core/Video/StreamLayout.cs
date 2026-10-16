namespace Quadrant.Client.Video;

/// <summary>Where a stream's picture sits in a window: as large as fits with its aspect ratio kept, centered.</summary>
public static class StreamLayout
{
    public static (int Left, int Top, int Width, int Height) Fit(int areaWidth, int areaHeight, int videoWidth, int videoHeight)
    {
        if (areaWidth <= 0 || areaHeight <= 0 || videoWidth <= 0 || videoHeight <= 0)
            return (0, 0, Math.Max(areaWidth, 0), Math.Max(areaHeight, 0));

        // Compare areaWidth / areaHeight with videoWidth / videoHeight without dividing.
        int width, height;
        if ((long)areaWidth * videoHeight > (long)areaHeight * videoWidth)
        {
            height = areaHeight;
            width = (int)((long)areaHeight * videoWidth / videoHeight);
        }
        else
        {
            width = areaWidth;
            height = (int)((long)areaWidth * videoHeight / videoWidth);
        }

        return ((areaWidth - width) / 2, (areaHeight - height) / 2, width, height);
    }

    /// <summary>The picture pixel under a point in the window's client area, clamped to the picture.</summary>
    public static (int X, int Y) ToVideo(int x, int y, int areaWidth, int areaHeight, int videoWidth, int videoHeight)
    {
        var (left, top, width, height) = Fit(areaWidth, areaHeight, videoWidth, videoHeight);
        if (width <= 0 || height <= 0)
            return (0, 0);

        var vx = (int)((long)(x - left) * videoWidth / width);
        var vy = (int)((long)(y - top) * videoHeight / height);
        return (Math.Clamp(vx, 0, videoWidth - 1), Math.Clamp(vy, 0, videoHeight - 1));
    }
}
