namespace Quadrant.Gpu;

/// <summary>A command queue with its own fence for CPU-side completion waits.</summary>
public sealed class D3D12Queue : IDisposable
{
    private readonly ID3D12CommandList[] _submission = new ID3D12CommandList[1];
    private readonly AutoResetEvent _completion = new(false);

    public D3D12Queue(ID3D12Device device, D3D12_COMMAND_LIST_TYPE type, D3D12_COMMAND_QUEUE_PRIORITY priority = D3D12_COMMAND_QUEUE_PRIORITY.D3D12_COMMAND_QUEUE_PRIORITY_HIGH)
    {
        Type = type;
        var desc = new D3D12_COMMAND_QUEUE_DESC { Type = type, Priority = (int)priority };
        device.CreateCommandQueue(desc, typeof(ID3D12CommandQueue).GUID, out var queuePtr).ThrowOnError();
        Queue = ComInterop.Wrap<ID3D12CommandQueue>(queuePtr);

        device.CreateFence(0, D3D12_FENCE_FLAGS.D3D12_FENCE_FLAG_NONE, typeof(ID3D12Fence).GUID, out var fencePtr).ThrowOnError();
        Fence = ComInterop.Wrap<ID3D12Fence>(fencePtr);
    }

    public D3D12_COMMAND_LIST_TYPE Type { get; }

    public IComObject<ID3D12CommandQueue> Queue { get; }

    public IComObject<ID3D12Fence> Fence { get; }

    public ulong LastSignaled { get; private set; }

    public ulong CompletedValue => Fence.Object.GetCompletedValue();

    /// <summary>Submits a closed command list and returns the fence value that marks its completion.</summary>
    public ulong Execute(ID3D12CommandList commandList)
    {
        _submission[0] = commandList;
        Queue.Object.ExecuteCommandLists(1, _submission);
        _submission[0] = null!;
        return Signal();
    }

    public ulong Signal()
    {
        Queue.Object.Signal(Fence.Object, ++LastSignaled).ThrowOnError();
        return LastSignaled;
    }

    public void Wait(ulong fenceValue)
    {
        if (Fence.Object.GetCompletedValue() >= fenceValue)
            return;

        Fence.Object.SetEventOnCompletion(fenceValue, _completion.SafeWaitHandle.DangerousGetHandle()).ThrowOnError();
        _completion.WaitOne();
    }

    public void WaitIdle() => Wait(Signal());

    public void Dispose()
    {
        Fence.Dispose();
        Queue.Dispose();
        _completion.Dispose();
    }
}
