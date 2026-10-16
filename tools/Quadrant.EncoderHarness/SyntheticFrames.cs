namespace Quadrant.EncoderHarness;

/// <summary>
/// Generates NV12 test content: a static gradient, scrolling text-like stripes and a moving box, like a desktop
/// with one active window. Stress content adds a patch of fresh noise every frame, which no encoder can predict.
/// </summary>
internal static class SyntheticFrames
{
    public static (byte[] Luma, byte[] Chroma) Generate(int width, int height, int index, bool stress)
    {
        var luma = new byte[width * height];
        var chroma = new byte[width * height / 2];
        var random = new Random(index);

        var boxSize = height / 6;
        var boxX = (index * 7) % Math.Max(1, width - boxSize);
        var boxY = (int)((Math.Sin(index * 0.05) + 1) * 0.5 * (height - boxSize));
        var stripeTop = height / 3;
        var stripeBottom = stripeTop + (height / 4);
        var noiseLeft = width * 3 / 4;
        var noiseBottom = height / 4;

        for (var y = 0; y < height; y++)
        {
            var row = luma.AsSpan(y * width, width);
            for (var x = 0; x < width; x++)
            {
                int value;
                if (x >= boxX && x < boxX + boxSize && y >= boxY && y < boxY + boxSize)
                    value = 235;
                else if (y >= stripeTop && y < stripeBottom)
                    value = ((x + (index * 4)) / 3 % 4 == 0) && (y / 12 % 2 == 0) ? 40 : 200;
                else if (stress && x >= noiseLeft && y < noiseBottom)
                    value = random.Next(16, 236);
                else
                    value = 16 + ((x + y) * 200 / (width + height));

                row[x] = (byte)value;
            }
        }

        for (var y = 0; y < height / 2; y++)
        {
            var row = chroma.AsSpan(y * width, width);
            for (var x = 0; x < width; x += 2)
            {
                row[x] = (byte)(128 + (40 * x / width) - 20);
                row[x + 1] = (byte)(128 + (40 * y * 2 / height) - 20);
            }
        }

        return (luma, chroma);
    }
}
