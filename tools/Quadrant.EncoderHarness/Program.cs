using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Gpu;

namespace Quadrant.EncoderHarness;

internal static class Program
{
    private static int Main(string[] args)
    {
        var command = args.Length > 0 ? args[0] : "probe";
        switch (command)
        {
            case "probe":
                return Probe();
            case "encode":
                return EncodeCommand.Run(args.AsSpan(1));
            default:
                Console.Error.WriteLine($"Unknown command '{command}'. Commands: probe, encode");
                return 1;
        }
    }

    private static int Probe()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        if (adapters.Count == 0)
        {
            Console.Error.WriteLine("No hardware adapters found.");
            return 1;
        }

        var anyAv1 = false;
        foreach (var adapter in adapters)
        {
            using (adapter)
                anyAv1 |= ProbeAdapter(adapter);

            Console.WriteLine();
        }

        return anyAv1 ? 0 : 2;
    }

    private static bool ProbeAdapter(GpuAdapter adapter)
    {
        Console.WriteLine(adapter);
        D3D12Device.Created created;
        try
        {
            created = D3D12Device.Create(adapter, allowInboxFallback: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  D3D12 device: unavailable ({ex.Message})");
            return false;
        }

        using var device = created.Device;
        Console.WriteLine(created.UsesAgilitySdk
            ? $"  D3D12 runtime: Agility SDK {D3D12Device.AgilitySdkVersion}"
            : $"  D3D12 runtime: OS inbox (Agility SDK {D3D12Device.AgilitySdkVersion} failed: {created.AgilityResult})");

        if (device.As<ID3D12VideoDevice>()?.Object is not { } video)
        {
            Console.WriteLine("  Video device: not supported");
            return false;
        }

        var caps = Av1EncoderCapabilities.Probe(video);
        Print(caps);
        return caps.MainProfileSupported;
    }

    private static void Print(Av1EncoderCapabilities caps)
    {
        if (!caps.CodecSupported)
        {
            Console.WriteLine("  AV1 encode: not supported");
            return;
        }

        if (!caps.MainProfileSupported)
        {
            Console.WriteLine("  AV1 encode: codec reported, Main profile not supported");
            return;
        }

        Console.WriteLine($"  AV1 Main levels: {Level(caps.MinLevel)} .. {Level(caps.MaxLevel)}");
        Console.WriteLine($"  Input formats: NV12={caps.Nv12Input} P010={caps.P010Input}");
        Console.WriteLine($"  Rate control: {Names(caps.SupportedRateControlModes)}");
        Console.WriteLine($"  Row intra refresh: {caps.RowIntraRefresh}");
        Console.WriteLine($"  Subregion layouts: {Names(caps.SupportedSubregionModes)}");
        Console.WriteLine($"  Max temporal layers: {caps.MaxTemporalLayers}");
        Console.WriteLine($"  Supported tools: {Names(caps.SupportedFeatures)}");
        Console.WriteLine($"  Required tools: {Names(caps.RequiredFeatures)}");
        Console.WriteLine($"  Post-encode values: {Names(caps.PostEncodeValues)}");
        Console.WriteLine($"  Interpolation filters: {Names(caps.Configuration.SupportedInterpolationFilters)}");
        Console.WriteLine($"  Loop restoration (Y/U/V): {Names(caps.Configuration.SupportedRestorationParams[0])} / {Names(caps.Configuration.SupportedRestorationParams[1])} / {Names(caps.Configuration.SupportedRestorationParams[2])}");
        Console.WriteLine($"  TX modes (key/inter): {Names(caps.Configuration.SupportedTxModes[0])} / {Names(caps.Configuration.SupportedTxModes[1])}");
    }

    private static string Level(D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS level)
    {
        var index = (int)level.Level;
        var tier = level.Tier == D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_HIGH ? "High" : "Main";
        return $"{2 + index / 4}.{index % 4} {tier}";
    }

    private static string Names<T>(IReadOnlyList<T> values)
        where T : struct, Enum =>
        values.Count == 0 ? "none" : string.Join(", ", values.Select(Name));

    /// <summary>Formats a [Flags] value as its member names; Enum.ToString already joins them with ", ".</summary>
    private static string Names<T>(T flags)
        where T : struct, Enum =>
        flags.Equals(default(T)) ? "none" : Name(flags);

    /// <summary>Strips the D3D12 prefix shared by every member: the type name, with FLAGS members named FLAG_*.</summary>
    private static string Name<T>(T value)
        where T : struct, Enum =>
        value.ToString().Replace(typeof(T).Name.TrimEnd('S') + "_", "", StringComparison.Ordinal);
}
