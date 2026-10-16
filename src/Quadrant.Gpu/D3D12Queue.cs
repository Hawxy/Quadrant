using System.Diagnostics;

namespace Quadrant.Gpu;

/// <summary>A command queue with its own fence for CPU-side completion waits. Submission and waits do not allocate.</summary>
public sealed unsafe class D3D12Queue : IDisposable
{
    private readonly AutoResetEvent _completion = new(false);
    private readonly nint _queue;
    private readonly nint _fence;
    private readonly HighResolutionTimer _timer = new();

    public D3D12Queue(ID3D12Device device, D3D12_COMMAND_LIST_TYPE type, D3D12_COMMAND_QUEUE_PRIORITY priority = D3D12_COMMAND_QUEUE_PRIORITY.D3D12_COMMAND_QUEUE_PRIORITY_HIGH)
    {
        Type = type;
        var desc = new D3D12_COMMAND_QUEUE_DESC { Type = type, Priority = (int)priority };
        device.CreateCommandQueue(desc, typeof(ID3D12CommandQueue).GUID, out var queuePtr).ThrowOnError();
        Queue = ComInterop.Wrap<ID3D12CommandQueue>(queuePtr);
        _queue = ComInterop.InterfacePointer(Queue);

        device.CreateFence(0, D3D12_FENCE_FLAGS.D3D12_FENCE_FLAG_NONE, typeof(ID3D12Fence).GUID, out var fencePtr).ThrowOnError();
        Fence = ComInterop.Wrap<ID3D12Fence>(fencePtr);
        _fence = ComInterop.InterfacePointer(Fence);
    }

    public D3D12_COMMAND_LIST_TYPE Type { get; }

    public IComObject<ID3D12CommandQueue> Queue { get; }

    public IComObject<ID3D12Fence> Fence { get; }

    /// <summary>The ID3D12Fence pointer of <see cref="Fence"/>, for GPU-side waits on other queues.</summary>
    public nint FencePointer => _fence;

    public ulong LastSignaled { get; private set; }

    public ulong CompletedValue => D3D12Vtable.GetCompletedValue(_fence);

    /// <summary>Submits a closed command list and returns the fence value that marks its completion.</summary>
    public ulong Execute(ID3D12CommandList commandList) => Execute(ComObject.ToComInstanceOfTypeNoAddRef<ID3D12CommandList>(commandList));

    /// <inheritdoc cref="Execute(ID3D12CommandList)"/>
    /// <param name="commandList">An ID3D12CommandList pointer (any derived command list interface).</param>
    public ulong Execute(nint commandList)
    {
        D3D12Vtable.ExecuteCommandLists(_queue, 1, &commandList);
        return Signal();
    }

    /// <summary>Makes work submitted after this call wait on the GPU until <paramref name="fence"/> (an ID3D12Fence pointer) reaches <paramref name="value"/>.</summary>
    public void WaitOnGpu(nint fence, ulong value) => D3D12Vtable.QueueWait(_queue, fence, value).ThrowOnError();

    public ulong Signal()
    {
        D3D12Vtable.Signal(_queue, _fence, ++LastSignaled).ThrowOnError();
        return LastSignaled;
    }

    public void Wait(ulong fenceValue) => WaitUntil(fenceValue, long.MaxValue);

    /// <summary>
    /// Waits until the fence reaches <paramref name="fenceValue"/> or the <see cref="Stopwatch"/> timestamp
    /// <paramref name="deadline"/> passes (<see cref="long.MaxValue"/> for no deadline); returns whether it was reached.
    /// </summary>
    public bool WaitUntil(ulong fenceValue, long deadline)
    {
        // A wait that hit its deadline leaves its event registration behind, so a wake-up is only a hint to check again.
        var completion = _completion.SafeWaitHandle.DangerousGetHandle();
        while (D3D12Vtable.GetCompletedValue(_fence) < fenceValue)
        {
            D3D12Vtable.SetEventOnCompletion(_fence, fenceValue, completion).ThrowOnError();
            if (deadline == long.MaxValue)
            {
                _completion.WaitOne();
            }
            else if (!_timer.WaitUntil(deadline, completion))
            {
                return D3D12Vtable.GetCompletedValue(_fence) >= fenceValue;
            }
        }

        return true;
    }

    public void WaitIdle() => Wait(Signal());

    public void Dispose()
    {
        Fence.Dispose();
        Queue.Dispose();
        _completion.Dispose();
        _timer.Dispose();
    }
}
