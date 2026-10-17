using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.Codec.Tests;

/// <summary>The first hardware adapter with a D3D12 device and a moving test pattern uploaded as NV12 textures.</summary>
internal sealed class TestGpu : IDisposable
{
    public const uint Width = 1280;
    public const uint Height = 720;
    public const int FrameCount = 48;

    private readonly List<GpuAdapter> _adapters;
    private readonly IComObject<ID3D12Device> _device;
    private readonly IComObject<ID3D12Resource>[] _textures = new IComObject<ID3D12Resource>[FrameCount];

    private TestGpu(List<GpuAdapter> adapters, IComObject<ID3D12Device> device)
    {
        _adapters = adapters;
        _device = device;
        using var uploader = new Nv12Uploader(device.Object, Width, Height);
        var luma = new byte[Width * Height];
        var chroma = new byte[Width * Height / 2];
        for (var i = 0; i < FrameCount; i++)
        {
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                    luma[(y * Width) + x] = LumaAt(i, x, y);
            }

            chroma.AsSpan().Fill(128);
            _textures[i] = uploader.CreateTexture(luma, chroma);
            Inputs[i] = ComInterop.InterfacePointer(_textures[i]);
        }
    }

    public nint[] Inputs { get; } = new nint[FrameCount];

    public GpuAdapter Adapter => _adapters[0];

    /// <summary>A diagonal gradient that moves 4 pixels a frame; the chroma plane is flat.</summary>
    public static byte LumaAt(int frame, int x, int y) => (byte)(x + y + (4 * frame));

    public static TestGpu Open()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        Skip.When(adapters.Count == 0, "No hardware adapter.");
        var device = D3D12Device.Create(adapters[0]).Device;
        var gpu = new TestGpu(adapters, device);
        try
        {
            gpu.CreateEncoder(depth: 1).Dispose();
        }
        catch (NotSupportedException e)
        {
            gpu.Dispose();
            Skip.Test($"No D3D12 AV1 encoder: {e.Message}");
        }

        return gpu;
    }

    /// <summary>
    /// Scattered dark dots on a light background, placed afresh in every frame, so no frame predicts well from another.
    /// The caller disposes the textures.
    /// </summary>
    public IComObject<ID3D12Resource>[] CreateDetailedInputs(int count)
    {
        using var uploader = new Nv12Uploader(_device.Object, Width, Height);
        var luma = new byte[Width * Height];
        var chroma = new byte[Width * Height / 2];
        chroma.AsSpan().Fill(128);
        var textures = new IComObject<ID3D12Resource>[count];
        for (var i = 0; i < count; i++)
        {
            for (var y = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++)
                {
                    var hash = (((uint)x * 2654435761u) ^ ((uint)y * 2246822519u) ^ ((uint)i * 3266489917u)) * 668265263u;
                    luma[(y * Width) + x] = (hash >> 27) == 0 ? (byte)40 : (byte)230;
                }
            }

            textures[i] = uploader.CreateTexture(luma, chroma);
        }

        return textures;
    }

    public D3D12Av1Encoder CreateEncoder(int depth, int referenceFrames = 4, Av1RateControl rateControl = Av1RateControl.DriverCbr, long bitrateBps = 8_000_000) => new(_device.Object, new Av1EncoderOptions
    {
        Width = Width,
        Height = Height,
        BitrateBps = bitrateBps,
        PipelineDepth = depth,
        ReferenceFrames = referenceFrames,
        RateControl = rateControl,
    });

    /// <summary>Encodes every input, either one at a time or keeping the pipeline full; the first frames are key frames.</summary>
    public List<byte[]> EncodeAll(int depth, bool pipelined, int keyFrames = 1)
    {
        using var encoder = CreateEncoder(depth);
        var output = new List<byte[]>();
        for (var i = 0; i < FrameCount; i++)
        {
            if (!pipelined)
            {
                encoder.Encode(Inputs[i], forceKeyFrame: i < keyFrames);
                output.Add(encoder.EncodedData.ToArray());
                continue;
            }

            if (encoder.FramesInFlight == encoder.PipelineDepth)
            {
                encoder.Collect();
                output.Add(encoder.EncodedData.ToArray());
            }

            encoder.Submit(Inputs[i], forceKeyFrame: i < keyFrames);
        }

        while (encoder.FramesInFlight > 0)
        {
            encoder.Collect();
            output.Add(encoder.EncodedData.ToArray());
        }

        return output;
    }

    public void Dispose()
    {
        foreach (var texture in _textures)
            texture?.Dispose();

        _device.Dispose();
        foreach (var adapter in _adapters)
            adapter.Dispose();
    }
}
