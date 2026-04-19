using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace O2Net32;

internal enum O2NetEvent : uint
{
    Connected    = 1,
    DataReceived = 2,
    Error        = 3,
    Disconnected = 5,
}

internal sealed unsafe class O2NetClient : IDisposable
{
    private const int BufferSize = 0x8000;
    private const int QueueCapacity = 512;

    private readonly Socket _socket;
    private readonly IPEndPoint _endpoint;
    private readonly MessageQueue _sendQueue = new(QueueCapacity);
    private readonly MessageQueue _recvQueue = new(QueueCapacity);
    private readonly ManualResetEventSlim _sendPending = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly nint _userTag;
    private readonly delegate* unmanaged[Cdecl]<uint, void*, void> _callback;

    private Thread? _recvThread;
    private Thread? _sendThread;
    private int _disconnectedFired;

    public O2NetClient(string host, ushort port, nint userTag,
        delegate* unmanaged[Cdecl]<uint, void*, void> callback)
    {
        _endpoint = new IPEndPoint(IPAddress.Parse(host), port);
        _userTag = userTag;
        _callback = callback;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    }

    public bool Start()
    {
        try
        {
            _socket.Connect(_endpoint);
        }
        catch (SocketException ex)
        {
            Fire(O2NetEvent.Error, (nint)ex.SocketErrorCode);
            return false;
        }

        _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "O2Net.Recv" };
        _sendThread = new Thread(SendLoop)    { IsBackground = true, Name = "O2Net.Send" };
        _recvThread.Start();
        _sendThread.Start();

        Fire(O2NetEvent.Connected, _userTag);
        return true;
    }

    public int EnqueueSend(ReadOnlySpan<byte> data)
    {
        if (_cts.IsCancellationRequested)
            return 0;

        if (!_sendQueue.TryEnqueue(data))
            return 0;

        _sendPending.Set();
        return 1;
    }

    public bool TryDequeueRecv(out byte[]? packet)
    {
        return _recvQueue.TryDequeue(out packet);
    }

    public void Shutdown()
    {
        _cts.Cancel();
        _sendPending.Set();

        CloseSocketQuiet();

        _sendThread?.Join(2000);
        _recvThread?.Join(2000);

        _sendQueue.Clear();
        _recvQueue.Clear();
    }

    private void CloseSocketQuiet()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException ex)
        {
            Debug.WriteLine($"O2Net socket shutdown failed: {ex.SocketErrorCode}");
        }
        catch (ObjectDisposedException)
        {
            // Socket already disposed, expected during teardown races.
        }

        try
        {
            _socket.Close();
        }
        catch (ObjectDisposedException)
        {
            // Already closed, expected.
        }
    }

    private void ReceiveLoop()
    {
        byte[] buf = new byte[BufferSize];
        int accumulated = 0;

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                int n;
                try
                {
                    n = _socket.Receive(buf, accumulated, BufferSize - accumulated, SocketFlags.None);
                }
                catch (SocketException ex)
                {
                    if (!_cts.IsCancellationRequested)
                        Fire(O2NetEvent.Error, (nint)ex.SocketErrorCode);

                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (n <= 0)
                    break;

                accumulated += n;

                while (accumulated >= 2)
                {
                    int length = buf[0] | (buf[1] << 8);
                    if (length < 2 || length > BufferSize)
                    {
                        Fire(O2NetEvent.Error, (nint)SocketError.MessageSize);
                        return;
                    }

                    if (accumulated < length)
                        break;

                    if (!_recvQueue.TryEnqueue(buf.AsSpan(0, length)))
                        break;

                    Fire(O2NetEvent.DataReceived, _userTag);

                    int remainder = accumulated - length;
                    if (remainder > 0)
                        Buffer.BlockCopy(buf, length, buf, 0, remainder);

                    accumulated = remainder;
                }
            }
        }
        finally
        {
            FireDisconnected();
        }
    }

    private void SendLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _sendPending.Wait(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            _sendPending.Reset();

            while (_sendQueue.TryDequeue(out byte[]? packet) && packet is not null)
            {
                int offset = 0;
                while (offset < packet.Length)
                {
                    int sent;
                    try
                    {
                        sent = _socket.Send(packet, offset, packet.Length - offset, SocketFlags.None);
                    }
                    catch (SocketException ex)
                    {
                        if (!_cts.IsCancellationRequested)
                            Fire(O2NetEvent.Error, (nint)ex.SocketErrorCode);

                        return;
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }

                    if (sent == 0)
                        return;

                    offset += sent;
                }
            }
        }
    }

    private void FireDisconnected()
    {
        if (Interlocked.Exchange(ref _disconnectedFired, 1) == 0)
            Fire(O2NetEvent.Disconnected, _userTag);
    }

    private void Fire(O2NetEvent code, nint arg)
    {
        var cb = _callback;
        if (cb != null)
            cb((uint)code, (void*)arg);
    }

    public void Dispose()
    {
        _cts.Dispose();
        _sendPending.Dispose();
        _socket.Dispose();
    }
}
