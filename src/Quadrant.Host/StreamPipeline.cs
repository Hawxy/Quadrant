using System.Diagnostics;

namespace Quadrant.Host;

public enum StreamState
{
    Created,
    Running,
    Stopped,
    Faulted,
}

/// <summary>
/// Streams one monitor: DDA capture into textures shared with D3D12, BGRA to NV12 on a compute queue, and D3D12 AV1
/// encode, with the GPU queues chained through fences. A capture thread acquires, converts and submits each new desktop
/// image; an output thread collects the encoded frames and hands them to the sink. Up to
/// <see cref="StreamSettings.PipelineDepth"/> frames are in flight. Neither thread allocates per frame. When a key
/// frame or a recovery is requested while nothing on the monitor changes, the last image is encoded again.
/// </summary>
public sealed class StreamPipeline : IDisposable
{
    private const int SlotTimeoutMilliseconds = 100;

    private readonly StreamSettings _settings;
    private readonly IStreamSink _sink;
    private readonly DdaCapture _capture;
    private readonly IComObject<ID3D12Resource>[] _targets;
    private readonly nint[] _targetPtrs;
    private readonly Nv12Converter _converter;
    private readonly D3D12Av1Encoder _encoder;
    private readonly SemaphoreSlim _free;
    private readonly SemaphoreSlim _ready = new(0);
    private readonly InFlight[] _inFlight;
    private readonly Thread _captureThread;
    private readonly Thread _outputThread;
    private volatile bool _stopping;
    private volatile bool _captureDone;
    private volatile bool _keyFrameRequested;
    private long _pendingRecovery = -1;
    private long _pendingBitrate;
    private long _submitted;
    private long _captureAllocated;
    private int _state;
    private string? _stopReason;
    private readonly uint _acquireTimeout;
    private readonly ID3D12Device _device;
    private volatile bool _deviceLost;

    /// <param name="device">A D3D12 device on <paramref name="adapter"/>, shared by every stream on that adapter.</param>
    /// <param name="output">Output index on the adapter (see <see cref="DisplayOutputs"/>).</param>
    public StreamPipeline(GpuAdapter adapter, ID3D12Device device, int output, StreamSettings settings, IStreamSink sink)
    {
        _settings = settings;
        _device = device;
        _sink = sink;

        // One texture more than the frames in flight, so the next image can be prepared while the pipeline is full.
        var ring = settings.PipelineDepth + 1;
        _targets = new IComObject<ID3D12Resource>[ring];
        _targetPtrs = new nint[ring];
        _inFlight = new InFlight[ring];
        _free = new SemaphoreSlim(settings.PipelineDepth);
        try
        {
            _capture = new DdaCapture(adapter, device, output, ring);
            FrameRate = settings.FrameRate > 0 ? settings.FrameRate : (uint)Math.Max(1, Math.Round(_capture.RefreshRate));

            // Short enough that a requested repeat of the last image goes out within a couple of frame times.
            _acquireTimeout = (uint)Math.Clamp(2000 / FrameRate, 10, 50);
            for (var i = 0; i < ring; i++)
            {
                _targets[i] = Nv12Converter.CreateTarget(device, _capture.Width, _capture.Height);
                _targetPtrs[i] = ComInterop.InterfacePointer(_targets[i]);
            }

            _converter = new Nv12Converter(device, _capture.Width, _capture.Height, _capture.Textures, _targetPtrs, ring);
            var intel = adapter.Vendor == GpuVendor.Intel;
            _encoder = new D3D12Av1Encoder(device, new Av1EncoderOptions
            {
                Width = _capture.Width,
                Height = _capture.Height,
                FrameRateNumerator = FrameRate,
                BitrateBps = settings.BitrateBps,
                VbvFrames = settings.VbvFrames,
                TileColumns = settings.TileColumns,
                TileRows = settings.TileRows,
                PipelineDepth = settings.PipelineDepth,
                ReferenceFrames = settings.ReferenceFrames,
                RateControl = settings.RateControl ?? (intel ? Av1RateControl.PerFrameQp : Av1RateControl.DriverCbr),
                QualityVsSpeed = settings.QualityVsSpeed ?? (intel || adapter.Vendor == GpuVendor.Nvidia ? 0u : null),
            });
        }
        catch
        {
            Dispose();
            throw;
        }

        _captureThread = new Thread(CaptureLoop) { Name = $"Capture {OutputName}", IsBackground = true };
        _outputThread = new Thread(OutputLoop) { Name = $"Output {OutputName}", IsBackground = true };
    }

    public string OutputName => _capture.OutputName;

    public uint Width => _capture.Width;

    public uint Height => _capture.Height;

    public double RefreshRate => _capture.RefreshRate;

    /// <summary>The frame rate the rate control budgets for.</summary>
    public uint FrameRate { get; }

    public StreamState State => (StreamState)Volatile.Read(ref _state);

    /// <summary>Why the stream stopped by itself: the frame limit, a monitor mode change or an error.</summary>
    public string? StopReason => Volatile.Read(ref _stopReason);

    /// <summary>True when the stream stopped because the monitor changed size; build a new pipeline to continue.</summary>
    public bool ModeChanged => _capture.ModeChanged;

    /// <summary>True when the stream stopped because its monitor stayed unavailable, as after it was unplugged.</summary>
    public bool OutputLost => _capture.OutputLost;

    /// <summary>True when the stream failed because the GPU device was lost; every stream on the adapter needs a new device.</summary>
    public bool DeviceLost => _deviceLost;

    /// <summary>Stopwatch timestamp since which the monitor cannot be captured, or 0 while it can.</summary>
    public long UnavailableSince => _capture.UnavailableSince;

    /// <summary>The monitor cannot be captured because a desktop this process cannot open has input (a UAC prompt or the lock screen).</summary>
    public bool SecureDesktop => _capture.SecureDesktop;

    /// <summary>Presented desktop images skipped because nothing on the monitor changed.</summary>
    public long UnchangedImages => _capture.UnchangedImages;

    /// <summary>Frames submitted to the encoder so far; frame numbers below this are encoded or in flight.</summary>
    public long FramesSubmitted => Volatile.Read(ref _submitted);

    /// <summary>Bytes the capture thread allocated in its loop, updated after each frame.</summary>
    public long CaptureThreadAllocatedBytes => Volatile.Read(ref _captureAllocated);

    public void Start()
    {
        if (Interlocked.CompareExchange(ref _state, (int)StreamState.Running, (int)StreamState.Created) != (int)StreamState.Created)
            throw new InvalidOperationException("The stream has already been started.");

        _outputThread.Start();
        _captureThread.Start();
    }

    /// <summary>Stops capturing, delivers the frames already in flight and waits for both threads.</summary>
    public void Stop()
    {
        _stopping = true;
        if (State == StreamState.Created)
            return;

        _captureThread.Join();
        _outputThread.Join();
    }

    /// <summary>Waits until the stream stops by itself; true if it did within the timeout.</summary>
    public bool WaitForExit(int timeoutMilliseconds) => State == StreamState.Created || _outputThread.Join(timeoutMilliseconds);

    /// <summary>Makes the next frame a key frame.</summary>
    public void RequestKeyFrame() => _keyFrameRequested = true;

    /// <summary>
    /// Makes the next frame predict from <paramref name="lastGoodFrame"/>, the newest frame the receiver has intact, or
    /// a key frame when that frame is no longer a reference (or is -1).
    /// </summary>
    public void RecoverFrom(long lastGoodFrame)
    {
        if (lastGoodFrame < 0)
            RequestKeyFrame();
        else
            Interlocked.Exchange(ref _pendingRecovery, lastGoodFrame);
    }

    /// <summary>Changes the CBR target from the next captured frame.</summary>
    public void SetBitrate(long bitrateBps) => Interlocked.Exchange(ref _pendingBitrate, bitrateBps);

    private void CaptureLoop()
    {
        var baseline = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            using var mmcss = MmcssScope.Enter("Capture");
            var haveSlot = false;
            for (long index = 0; !_stopping && (_settings.MaxFrames == 0 || index < _settings.MaxFrames);)
            {
                // A slot comes first, so the image acquired is the newest once the encoder has room for it, rather than
                // one that waited while later presents folded into DDA's next image.
                if (!haveSlot)
                {
                    if (!WaitForFreeSlot())
                        break;

                    haveSlot = true;
                }

                var slot = (int)(index % _inFlight.Length);
                if (!_capture.TryAcquire(_acquireTimeout, out var captured))
                {
                    if (_capture.ModeChanged || _capture.OutputLost)
                    {
                        _stopReason = _capture.ModeChanged ? $"{OutputName} changed mode." : $"{OutputName} is no longer available.";
                        break;
                    }

                    if (index == 0 || !(_keyFrameRequested || Volatile.Read(ref _pendingRecovery) >= 0))
                        continue;

                    // Nothing changed on the monitor, so encode the previous image again.
                    var now = Stopwatch.GetTimestamp();
                    var previous = _inFlight[(int)((index - 1) % _inFlight.Length)].Target;
                    _inFlight[slot] = new InFlight(index, new CapturedFrame(-1, 0, now, now, 0), 0, previous);
                    Submit(previous, index, 0, 0);
                    haveSlot = false;
                    index++;
                    continue;
                }

                var converted = _converter.Convert(captured.Slot, slot, _capture.FencePointer, captured.FenceValue);
                _capture.SetReader(captured.Slot, _converter.Queue, converted);
                _inFlight[slot] = new InFlight(index, captured, converted, _targetPtrs[slot]);
                Submit(_targetPtrs[slot], index, _converter.Queue.FencePointer, converted);
                haveSlot = false;
                index++;
                Volatile.Write(ref _captureAllocated, GC.GetAllocatedBytesForCurrentThread() - baseline);
            }

            if (!_stopping && _stopReason is null)
                _stopReason = $"{OutputName} reached its frame limit.";
        }
        catch (Exception e)
        {
            Fault(e);
        }
        finally
        {
            // An extra release with nothing in flight tells the output thread that capture has ended.
            _captureDone = true;
            _ready.Release();
        }
    }

    private void Submit(nint target, long index, nint waitFence, ulong waitValue)
    {
        var bitrate = Interlocked.Exchange(ref _pendingBitrate, 0);
        if (bitrate > 0)
            _encoder.SetBitrate(bitrate);

        var recover = Interlocked.Exchange(ref _pendingRecovery, -1);
        if (recover >= 0)
            _encoder.RecoverFrom(recover);

        var keyFrame = index == 0 || _keyFrameRequested;
        _keyFrameRequested = false;
        _encoder.Submit(target, keyFrame, waitFence, waitValue);
        Volatile.Write(ref _submitted, index + 1);
        _ready.Release();
    }

    private bool WaitForFreeSlot()
    {
        while (!_free.Wait(SlotTimeoutMilliseconds))
        {
            if (_stopping)
                return false;
        }

        return true;
    }

    private void OutputLoop()
    {
        try
        {
            using var mmcss = MmcssScope.Enter("Capture");
            for (long sequence = 0; ; sequence++)
            {
                _ready.Wait();
                if (_encoder.FramesInFlight == 0)
                {
                    if (_captureDone)
                        break;

                    continue;
                }

                var encoded = _encoder.Collect();
                var output = Stopwatch.GetTimestamp();
                var slot = (int)(sequence % _inFlight.Length);
                var info = _inFlight[slot];
                var frame = new StreamFrame(
                    info.Index,
                    encoded.IsKeyFrame,
                    encoded.ReferenceFrame,
                    encoded.Length,
                    info.Captured.PresentTimestamp,
                    info.Captured.AcquiredTimestamp,
                    output,
                    info.Converted == 0 ? -1 : _converter.GpuTicks(info.Converted),
                    encoded.GpuTicks,
                    encoded.AssembleTicks,
                    info.Captured.AccumulatedFrames > 1 ? info.Captured.AccumulatedFrames - 1 : 0,
                    info.Target);
                _sink.OnFrame(frame, _encoder.EncodedData);
                _free.Release();
            }

            Interlocked.CompareExchange(ref _state, (int)StreamState.Stopped, (int)StreamState.Running);
        }
        catch (Exception e)
        {
            Fault(e);
        }
    }

    private void Fault(Exception e)
    {
        // After a device loss work may fail in other ways first, such as encoder output that does not parse.
        if (DeviceLoss.IsLost(e) || DeviceLoss.IsRemoved(_device))
            _deviceLost = true;

        _stopReason ??= _deviceLost ? $"{OutputName}: the GPU device was lost." : $"{OutputName} failed: {e.Message}";
        _stopping = true;
        Volatile.Write(ref _state, (int)StreamState.Faulted);
    }

    public void Dispose()
    {
        Stop();
        _encoder?.Dispose();
        _converter?.Dispose();
        if (_targets is not null)
        {
            foreach (var target in _targets)
                target?.Dispose();
        }

        _capture?.Dispose();
        _free.Dispose();
        _ready.Dispose();
    }

    /// <param name="Converted">The converter's fence value, or 0 for a repeated image.</param>
    private readonly record struct InFlight(long Index, CapturedFrame Captured, ulong Converted, nint Target);
}
