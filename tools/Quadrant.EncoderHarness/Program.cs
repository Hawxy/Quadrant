using DirectN;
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
            default:
                Console.Error.WriteLine($"Unknown command '{command}'. Commands: probe");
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
            {
                Console.WriteLine(adapter);
                D3D12Device.Created created;
                try
                {
                    created = D3D12Device.Create(adapter);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  D3D12 device: unavailable ({ex.Message})");
                    Console.WriteLine();
                    continue;
                }

                using var device = created.Device;
                Console.WriteLine($"  D3D12 runtime: {(created.UsesAgilitySdk ? $"Agility SDK {Constants.D3D12_SDK_VERSION}" : "OS inbox")}");
                if (device.Object is not ID3D12VideoDevice video)
                {
                    Console.WriteLine("  Video device: not supported");
                    Console.WriteLine();
                    continue;
                }

                var caps = Av1EncoderCapabilities.Probe(video);
                anyAv1 |= caps.MainProfileSupported;
                Print(caps);
                Console.WriteLine();
            }
        }

        return anyAv1 ? 0 : 2;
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
        Console.WriteLine($"  Rate control: {Join(caps.SupportedRateControlModes, "D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_")}");
        Console.WriteLine($"  Row intra refresh: {caps.RowIntraRefresh}");
        Console.WriteLine($"  Subregion layouts: {Join(caps.SupportedSubregionModes, "D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_")}");
        Console.WriteLine($"  Max temporal layers: {caps.MaxTemporalLayers}");
        Console.WriteLine($"  Supported tools: {Flags(caps.SupportedFeatures, "D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_")}");
        Console.WriteLine($"  Required tools: {Flags(caps.RequiredFeatures, "D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_")}");
        Console.WriteLine($"  Post-encode values: {Flags(caps.PostEncodeValues, "D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAG_")}");
    }

    private static string Level(D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS level)
    {
        var index = (int)level.Level;
        var tier = level.Tier == D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_HIGH ? "High" : "Main";
        return $"{2 + index / 4}.{index % 4} {tier}";
    }

    private static string Join<T>(IReadOnlyList<T> values, string prefix)
        where T : struct, Enum
    {
        if (values.Count == 0)
            return "none";

        var names = new string[values.Count];
        for (var i = 0; i < values.Count; i++)
            names[i] = values[i].ToString().Replace(prefix, "", StringComparison.Ordinal);

        return string.Join(", ", names);
    }

    private static string Flags<T>(T value, string prefix)
        where T : struct, Enum
    {
        var bits = Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        if (bits == 0)
            return "none";

        var names = new List<string>();
        foreach (var flag in Enum.GetValues<T>())
        {
            var flagBits = Convert.ToUInt64(flag, System.Globalization.CultureInfo.InvariantCulture);
            if (flagBits != 0 && (bits & flagBits) == flagBits)
                names.Add(flag.ToString().Replace(prefix, "", StringComparison.Ordinal));
        }

        return string.Join(", ", names);
    }
}
