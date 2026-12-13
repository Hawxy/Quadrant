using System.Text;

namespace Quadrant.Gpu;

/// <summary>Reads messages the debug layer stored in a device's info queue.</summary>
public static unsafe class D3D12DebugMessages
{
    public static List<string> Drain(ID3D12Device device)
    {
        var messages = new List<string>();
        if (device is not ID3D12InfoQueue queue)
            return messages;

        var count = queue.GetNumStoredMessages();
        for (ulong i = 0; i < count; i++)
        {
            nuint size = 0;
            if (queue.GetMessage(i, 0, ref size).IsError || size == 0)
                continue;

            var buffer = NativeMemory.Alloc(size);
            try
            {
                if (queue.GetMessage(i, (nint)buffer, ref size).IsError)
                    continue;

                var message = (D3D12_MESSAGE*)buffer;
                var text = Encoding.UTF8.GetString((byte*)message->pDescription.Value,(int)message->DescriptionByteLength).TrimEnd('\0');
                messages.Add($"{message->Severity.ToString().Replace("D3D12_MESSAGE_SEVERITY_", "", StringComparison.Ordinal)}: {text}");
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }

        queue.ClearStoredMessages();
        return messages;
    }
}
