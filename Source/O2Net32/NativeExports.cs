using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace O2Net32;

public static unsafe class NativeExports
{
    private static O2NetClient? _instance;

    [UnmanagedCallersOnly(EntryPoint = "O2Net_StartUp", CallConvs = [typeof(CallConvCdecl)])]
    public static int O2Net_StartUp(nint hwnd, byte* host, ushort port,
        delegate* unmanaged[Cdecl]<uint, void*, void> callback)
    {
        if (host == null || callback == null)
            return 0;

        string hostStr = Marshal.PtrToStringAnsi((nint)host) ?? string.Empty;

        var client = new O2NetClient(hostStr, port, hwnd, callback);
        if (Interlocked.CompareExchange(ref _instance, client, null) is not null)
        {
            client.Dispose();
            return 0;
        }

        if (!client.Start())
        {
            Interlocked.CompareExchange(ref _instance, null, client);
            client.Dispose();
            return 0;
        }

        return 1;
    }

    [UnmanagedCallersOnly(EntryPoint = "O2Net_ShutDown", CallConvs = [typeof(CallConvCdecl)])]
    public static void O2Net_ShutDown()
    {
        var client = Interlocked.Exchange(ref _instance, null);
        if (client is null)
            return;

        client.Shutdown();
        client.Dispose();
    }

    [UnmanagedCallersOnly(EntryPoint = "Send", CallConvs = [typeof(CallConvCdecl)])]
    public static int Send(byte* data, uint length)
    {
        if (data == null || length == 0)
            return 0;

        var client = Volatile.Read(ref _instance);
        if (client is null)
            return 0;

        return client.EnqueueSend(new ReadOnlySpan<byte>(data, (int)length));
    }

    [UnmanagedCallersOnly(EntryPoint = "Recv", CallConvs = [typeof(CallConvCdecl)])]
    public static int Recv(byte* outBuf, uint* outLen)
    {
        if (outBuf == null || outLen == null)
            return 0;

        var client = Volatile.Read(ref _instance);
        if (client is null)
            return 0;

        if (!client.TryDequeueRecv(out byte[]? packet) || packet is null)
            return 0;

        Unsafe.CopyBlockUnaligned(ref *outBuf, ref packet[0], (uint)packet.Length);
        *outLen = (uint)packet.Length;
        return 1;
    }
}
