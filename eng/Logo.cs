#:property TargetFramework=net11.0-windows10.0.26100.0
#:property UseWPF=true
#:property PublishAot=false
#:property IsAotCompatible=false

// Renders assets/Quadrant.svg into assets/Quadrant.ico (16 to 256 pixels) and assets/Quadrant.png (512 pixels):
//   dotnet run eng/Logo.cs
// WPF draws each size from the paths, so small icons stay sharp. It reads only what the logo uses: paths with a "d"
// and a fill that is a colour or a linear gradient.

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

int[] iconSizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
var assets = Path.GetFullPath(Path.Combine((string)AppContext.GetData("EntryPointFileDirectoryPath")!, "..", "assets"));

// WPF's visuals need a single-threaded apartment.
var thread = new Thread(() =>
{
    var logo = Logo.Load(Path.Combine(assets, "Quadrant.svg"));
    var icon = iconSizes.Select(size => (size, Png(logo.Render(size)))).ToList();
    File.WriteAllBytes(Path.Combine(assets, "Quadrant.ico"), Ico(icon));
    File.WriteAllBytes(Path.Combine(assets, "Quadrant.png"), Png(logo.Render(512)));
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
Console.WriteLine($"Wrote Quadrant.ico and Quadrant.png in {assets}.");

static byte[] Png(BitmapSource bitmap)
{
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var stream = new MemoryStream();
    encoder.Save(stream);
    return stream.ToArray();
}

// An icon whose images are all PNG, which Windows reads since Vista.
static byte[] Ico(List<(int Size, byte[] Png)> images)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    writer.Write((ushort)0);
    writer.Write((ushort)1);
    writer.Write((ushort)images.Count);
    var offset = 6 + 16 * images.Count;
    foreach (var (size, png) in images)
    {
        writer.Write((byte)(size >= 256 ? 0 : size));
        writer.Write((byte)(size >= 256 ? 0 : size));
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write(png.Length);
        writer.Write(offset);
        offset += png.Length;
    }

    foreach (var (_, png) in images)
        writer.Write(png);

    return stream.ToArray();
}

sealed class Logo(double viewSize, List<(Geometry Geometry, Brush Fill)> shapes)
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    public static Logo Load(string path)
    {
        var svg = XDocument.Load(path).Root!;
        var viewSize = double.Parse(((string)svg.Attribute("viewBox")!).Split(' ')[2], CultureInfo.InvariantCulture);
        var gradients = svg.Descendants(Svg + "linearGradient").ToDictionary(g => (string)g.Attribute("id")!, Gradient);
        var shapes = svg.Descendants(Svg + "path")
            .Select(p => (Geometry.Parse((string)p.Attribute("d")!), Fill((string)p.Attribute("fill")!, gradients)))
            .ToList();
        return new Logo(viewSize, shapes);
    }

    public BitmapSource Render(int size)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(size / viewSize, size / viewSize));
            foreach (var (geometry, fill) in shapes)
                context.DrawGeometry(fill, null, geometry);
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static Brush Fill(string fill, Dictionary<string, Brush> gradients) =>
        fill.StartsWith("url(#", StringComparison.Ordinal) ? gradients[fill[5..^1]] : Solid(fill);

    private static Brush Solid(string colour)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colour));
        brush.Freeze();
        return brush;
    }

    private static Brush Gradient(XElement gradient)
    {
        double At(string name) => double.Parse((string)gradient.Attribute(name)!, CultureInfo.InvariantCulture);
        var stops = gradient.Elements(Svg + "stop").Select(s => new GradientStop(
            (Color)ColorConverter.ConvertFromString((string)s.Attribute("stop-color")!), double.Parse((string)s.Attribute("offset")!, CultureInfo.InvariantCulture)));
        var brush = new LinearGradientBrush(new GradientStopCollection(stops), new Point(At("x1"), At("y1")), new Point(At("x2"), At("y2")));
        brush.Freeze();
        return brush;
    }
}
