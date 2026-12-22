using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SysBot.Base.SwitchOffsetTypeUtil;

namespace SysBot.Base;

/// <summary>
/// Connection to a Nintendo Switch hosting the sys-module via a socket (Wi-Fi).
/// </summary>
/// <remarks>
/// Interactions are performed asynchronously.
/// </remarks>
public sealed class SwitchSocketAsync : SwitchSocket, ISwitchConnectionAsync
{
    private SwitchSocketAsync(IWirelessConnectionConfig cfg) : base(cfg)
    {
    }

    public static SwitchSocketAsync CreateInstance(IWirelessConnectionConfig cfg)
    {
        return new SwitchSocketAsync(cfg);
    }

    public override void Connect()
    {
        // Dec 19 2026: this used to skip connecting when the socket still said "connected". After a Wi-Fi drop a dead socket
        // keeps saying that, so a Start or a reboot reused it and crashed at once ("An established connection was aborted").
        // Always open a fresh connection instead.
        // A socket that was connected once cannot connect again even after it died (Connected is then false), which made
        // the first Start after an outage fail with "Failed to connect to device". Always start from a brand-new socket.
        DropConnection();

        Log("Connecting to device...");
        IAsyncResult result = Connection.BeginConnect(Info.IP, Info.Port, null, null);
        bool success = result.AsyncWaitHandle.WaitOne(5000, true);
        if (!success || !Connection.Connected)
        {
            InitializeSocket();
            throw new Exception("Failed to connect to device.");
        }
        Connection.EndConnect(result);
        Log("Connected!");
        Label = Name;
    }

    public override void Disconnect()
    {
        Log("Disconnecting from device...");
        IAsyncResult result = Connection.BeginDisconnect(false, null, null);
        bool success = result.AsyncWaitHandle.WaitOne(5000, true);
        if (!success || Connection.Connected)
        {
            InitializeSocket();
            throw new Exception("Failed to disconnect from device.");
        }
        Connection.EndDisconnect(result);
        Log("Disconnected! Resetting Socket.");
        InitializeSocket();
    }

    public async Task<string> GetBotbaseVersion(CancellationToken token)
    {
        // Allows up to 9 characters for version, and trims extra '\0' if unused.
        var bytes = await ReadRaw(SwitchCommand.GetBotbaseVersion(), 10, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(bytes).Trim('\0');
    }

    public async Task<string> GetGameInfo(string info, CancellationToken token)
    {
        var bytes = await ReadRaw(SwitchCommand.GetGameInfo(info), 17, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(bytes).Trim(['\0', '\n']);
    }

    public async Task<ulong> GetHeapBaseAsync(CancellationToken token)
    {
        var baseBytes = await ReadBytesFromCmdAsync(SwitchCommand.GetHeapBase(), sizeof(ulong), token).ConfigureAwait(false);
        if (baseBytes.Length < sizeof(ulong))
            throw new System.IO.IOException("The console didn't answer the heap base read (connection dropped).");
        Array.Reverse(baseBytes, 0, 8);
        return BitConverter.ToUInt64(baseBytes, 0);
    }

    public async Task<ulong> GetMainNsoBaseAsync(CancellationToken token)
    {
        byte[] baseBytes = await ReadBytesFromCmdAsync(SwitchCommand.GetMainNsoBase(), sizeof(ulong), token).ConfigureAwait(false);
        if (baseBytes.Length < sizeof(ulong))
            throw new System.IO.IOException("The console didn't answer the main base read (connection dropped).");
        Array.Reverse(baseBytes, 0, 8);
        return BitConverter.ToUInt64(baseBytes, 0);
    }

    public async Task<string> GetTitleID(CancellationToken token)
    {
        var bytes = await ReadRaw(SwitchCommand.GetTitleID(), 17, token).ConfigureAwait(false);
        return Encoding.ASCII.GetString(bytes).Trim();
    }

    public async Task<bool> IsProgramRunning(ulong pid, CancellationToken token)
    {
        var bytes = await ReadRaw(SwitchCommand.IsProgramRunning(pid), 17, token).ConfigureAwait(false);
        return ulong.TryParse(Encoding.ASCII.GetString(bytes).Trim(), out var value) && value == 1;
    }

    public async Task<byte[]> PixelPeek(CancellationToken token)
    {
        // A screenshot and the bot's own reads use the same socket: without a lock each took the other's answer.
        // Bounded wait, so a screenshot never queues behind a long reconnect and never holds up the bot.
        if (!await _ioLock.WaitAsync(PixelPeekLockWaitMs, token).ConfigureAwait(false))
        {
            LogError("Screenshot skipped: the connection is busy (the bot is reading or reconnecting).");
            return [];
        }

        byte[] data;
        try
        {
            // Hard limit for the whole screenshot: FlexRead waits for data with no limit of its own, and while the lock
            // is held every read of the bot waits. FlexRead checks the token on each round (its delay).
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(PixelPeekDeadlineMs);
            try
            {
                await SendAsync(SwitchCommand.PixelPeek(), deadline.Token).ConfigureAwait(false);
                await Task.Delay((Connection.ReceiveBufferSize / DelayFactor) + BaseDelay, deadline.Token).ConfigureAwait(false);
                data = await FlexRead(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                LogError($"Screenshot gave no complete answer in {PixelPeekDeadlineMs / 1000} s. Giving up on it.");
                // The rest of that answer is still owed on this socket: throw it away, or the bot's next read would get it.
                DropConnection();
                return [];
            }
        }
        finally
        {
            _ioLock.Release();
        }

        try
        {
            return Decoder.ConvertHexByteStringToBytes(data);
        }
        catch (Exception e)
        {
            LogError($"Malformed screenshot data received: {e.Message}");
            throw; // Rethrow the exception to the caller
        }
    }

    public async Task<ulong> PointerAll(IEnumerable<long> jumps, CancellationToken token)
    {
        var offsetBytes = await ReadBytesFromCmdAsync(SwitchCommand.PointerAll(jumps), sizeof(ulong), token).ConfigureAwait(false);
        if (offsetBytes.Length < sizeof(ulong))
            return 0; // no answer (the console dropped the connection): "not resolved", callers wait and ask again
        Array.Reverse(offsetBytes, 0, 8);
        return BitConverter.ToUInt64(offsetBytes, 0);
    }

    public Task<byte[]> PointerPeek(int size, IEnumerable<long> jumps, CancellationToken token)
    {
        return ReadBytesFromCmdAsync(SwitchCommand.PointerPeek(jumps, size), size, token);
    }

    public async Task PointerPoke(byte[] data, IEnumerable<long> jumps, CancellationToken token)
    {
        await SendAsync(SwitchCommand.PointerPoke(jumps, data), token).ConfigureAwait(false);
    }

    public async Task<ulong> PointerRelative(IEnumerable<long> jumps, CancellationToken token)
    {
        var offsetBytes = await ReadBytesFromCmdAsync(SwitchCommand.PointerRelative(jumps), sizeof(ulong), token).ConfigureAwait(false);
        if (offsetBytes.Length < sizeof(ulong))
            return 0; // no answer (the console dropped the connection): "not resolved"
        Array.Reverse(offsetBytes, 0, 8);
        return BitConverter.ToUInt64(offsetBytes, 0);
    }

    public Task<byte[]> ReadBytesAbsoluteAsync(ulong offset, int length, CancellationToken token) => Read(Absolute, offset, length, token);

    public Task<byte[]> ReadBytesAbsoluteMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => ReadMulti(Absolute, offsetSizes, token);

    public Task<byte[]> ReadBytesAsync(uint offset, int length, CancellationToken token) => Read(Heap, offset, length, token);

    public Task<byte[]> ReadBytesMainAsync(ulong offset, int length, CancellationToken token) => Read(Main, offset, length, token);

    public Task<byte[]> ReadBytesMainMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => ReadMulti(Main, offsetSizes, token);

    public Task<byte[]> ReadBytesMultiAsync(IReadOnlyDictionary<ulong, int> offsetSizes, CancellationToken token) => ReadMulti(Heap, offsetSizes, token);

    public async Task<byte[]> ReadRaw(byte[] command, int length, CancellationToken token)
    {
        // One request + answer at a time on the socket (see _ioLock). The read time limit starts once the lock is held.
        await _ioLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await SendAsync(command, token).ConfigureAwait(false);
            var buffer = new byte[length];
            // Same wait limit as the other reads: an answer that never comes (Wi-Fi gone after the request was delivered)
            // left the bot waiting forever. Report it as a connection error so the bot's own reconnect/recovery takes over.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSeconds));
            try
            {
                await Connection.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                LogError($"ReadRaw: no answer from the console in {ReadTimeoutSeconds} s. Treating the connection as dropped.");
                // Throw the silent socket away: it still says "connected", and a late answer on it would be read as the answer
                // to a later command. The next command then fails at once and the normal reconnect opens a new connection.
                DropConnection();
                throw new SocketException((int)SocketError.TimedOut);
            }
            return buffer;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public override void Reset()
    {
        if (Connected)
            Disconnect();
        else
            InitializeSocket();
        Connect();
    }

    /// <summary> Only call this if you are sending small commands. </summary>
    public ValueTask<int> SendAsync(byte[] buffer, CancellationToken token) => Connection.SendAsync(buffer, token);

    public async Task SendRaw(byte[] command, CancellationToken token)
    {
        await SendAsync(command, token).ConfigureAwait(false);
    }

    public Task WriteBytesAbsoluteAsync(byte[] data, ulong offset, CancellationToken token) => Write(Absolute, data, offset, token);

    public Task WriteBytesAsync(byte[] data, uint offset, CancellationToken token) => Write(Heap, data, offset, token);

    public Task WriteBytesMainAsync(byte[] data, ulong offset, CancellationToken token) => Write(Main, data, offset, token);

    private static byte[] DecodeResult(ReadOnlyMemory<byte> buffer, int length)
    {
        var result = new byte[length];
        var span = buffer.Span[..^1]; // Last byte is always a terminator
        Decoder.LoadHexBytesTo(span, result, 2);
        return result;
    }

    private static byte[] GetPoke(ICommandBuilder b, byte[] data, ulong offset, int i, int length)
    {
        var slice = data.AsSpan(i, length);
        return b.Poke(offset + (uint)i, slice);
    }

    private async Task<byte[]> FlexRead(CancellationToken token)
    {
        List<byte> flexBuffer = [];
        int available = Connection.Available;
        Connection.ReceiveTimeout = 1_000;

        do
        {
            byte[] buffer = new byte[available];
            try
            {
                Connection.Receive(buffer, available, SocketFlags.None);
                flexBuffer.AddRange(buffer);
            }
            catch (Exception ex)
            {
                LogError($"Socket exception thrown while receiving data:\n{ex.Message}");
                return Array.Empty<byte>();
            }

            await Task.Delay((MaximumTransferSize / DelayFactor) + BaseDelay, token).ConfigureAwait(false);
            available = Connection.Available;
        } while (flexBuffer.Count == 0 || flexBuffer.Last() != (byte)'\n');

        Connection.ReceiveTimeout = 0;
        return [.. flexBuffer];
    }

    private async Task<byte[]> Read(ICommandBuilder b, ulong offset, int length, CancellationToken token)
    {
        if (length <= MaximumTransferSize)
        {
            var cmd = b.Peek(offset, length);
            return await ReadBytesFromCmdAsync(cmd, length, token).ConfigureAwait(false);
        }

        byte[] result = new byte[length];
        for (int i = 0; i < length; i += MaximumTransferSize)
        {
            int len = MaximumTransferSize;
            int delta = length - i;
            if (delta < MaximumTransferSize)
                len = delta;

            var cmd = b.Peek(offset + (uint)i, len);
            var bytes = await ReadBytesFromCmdAsync(cmd, len, token).ConfigureAwait(false);
            bytes.CopyTo(result, i);
            await Task.Delay((MaximumTransferSize / DelayFactor) + BaseDelay, token).ConfigureAwait(false);
        }
        return result;
    }

    // Dec 19 2026 (owner: "Fix this sysbot up issue"): while the game is closed and reopened the console sometimes drops
    // the Wi-Fi connection. The read then got 0 bytes, returned an empty array, and PointerAll crashed the bot on it
    // ("Offset and length were out of bounds"); after a few of those the recovery service gave up and the bot stayed
    // down. Now a dropped connection is reconnected in place and the same read is asked once more.
    private const int ReconnectTries = 12;
    private const int ReconnectDelayMs = 5_000;
    private const int ReadTimeoutSeconds = 30;
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private bool _dropped;

    // Held for each full request + answer (reads and screenshots), so two readers can't take each other's bytes.
    // Plain sends (clicks, pokes) don't take it. Nothing that holds it calls something else that takes it:
    // ReconnectAsync, which runs inside a read, only sends.
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private const int PixelPeekLockWaitMs = 5_000;
    private const int PixelPeekDeadlineMs = 10_000;

    public int ConnectionDrops { get; private set; }

    private async Task<byte[]> ReadBytesFromCmdAsync(byte[] cmd, int length, CancellationToken token)
    {
        await _ioLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await ReadBytesFromCmdLockedAsync(cmd, length, token).ConfigureAwait(false);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private async Task<byte[]> ReadBytesFromCmdLockedAsync(byte[] cmd, int length, CancellationToken token)
    {
        _dropped = false;
        var result = await ReadBytesFromCmdOnceAsync(cmd, length, token).ConfigureAwait(false);
        if (!_dropped || length == 0)
            return result;
        ConnectionDrops++;
        // The console did not come back: report a connection error (the bot's own reconnect routine takes over),
        // not an empty answer that callers would trip over.
        if (!await ReconnectAsync(token).ConfigureAwait(false))
            throw new SocketException((int)SocketError.NotConnected);
        _dropped = false;
        var retry = await ReadBytesFromCmdOnceAsync(cmd, length, token).ConfigureAwait(false);
        // The repeated read dropped too: count it and report a connection error, not an empty answer
        // (callers took the empty array as real data). No further retry here, so this cannot loop.
        if (_dropped)
        {
            ConnectionDrops++;
            LogError("The read failed again right after reconnecting. Reporting a connection error.");
            DropConnection(); // same reason as in ReadRaw: never reuse a socket that went silent
            throw new SocketException((int)SocketError.ConnectionReset);
        }
        return retry;
    }

    /// <summary>Opens a new connection to the console after it dropped the old one (same setup as a fresh start).</summary>
    private async Task<bool> ReconnectAsync(CancellationToken token)
    {
        await _reconnectLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            for (int i = 1; i <= ReconnectTries; i++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    try { Connection.Close(); } catch { /* already gone */ }
                    InitializeSocket();
                    Connect();
                    await SendAsync(SwitchCommand.Configure(SwitchConfigureParameter.echoCommands, 0), token).ConfigureAwait(false);
                    Log($"Reconnected to the console after it dropped the connection (try {i}).");
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogError($"Reconnect try {i}/{ReconnectTries} failed: {ex.Message}");
                    await Task.Delay(ReconnectDelayMs, token).ConfigureAwait(false);
                }
            }
            return false;
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    private async Task<byte[]> ReadBytesFromCmdOnceAsync(byte[] cmd, int length, CancellationToken token)
    {
        // Validate input parameters
        if (length < 0)
        {
            LogError($"Invalid length parameter: {length}. Must be non-negative.");
            throw new ArgumentOutOfRangeException(nameof(length), length, "Length must be non-negative.");
        }

        if (length == 0)
            return Array.Empty<byte>();

        // A connection that is already dead fails on the request, before any answer is read. Count that as a drop too
        // (it used to escape as an exception and was never counted, so no game bot restarted its game for it).
        try
        {
            await SendAsync(cmd, token).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            LogError($"Socket error sending a read request: {ex.Message} (Code: {ex.SocketErrorCode}). Treating the connection as dropped.");
            InitializeSocket();
            _dropped = true;
            return Array.Empty<byte>();
        }

        // Each byte is returned as two ASCII hex chars + newline
        var size = (length * 2) + 1;

        if (size <= 0)
        {
            LogError($"Calculated buffer size is invalid: {size} (length: {length})");
            throw new InvalidOperationException($"Invalid buffer size calculated: {size}");
        }

        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            if (buffer.Length < size)
            {
                LogError($"Rented buffer is too small. Requested: {size}, Got: {buffer.Length}");
                throw new InvalidOperationException(
                    $"Buffer pool returned insufficient buffer size. Requested: {size}, Got: {buffer.Length}");
            }

            var mem = buffer.AsMemory(0, size);

            int totalRead = 0;

            // Dec 19 2026: a reply that never comes (Wi-Fi gone after the request was delivered) left the bot waiting forever,
            // neither trading nor crashed, so recovery never acted. Every reply here is small and comes in well under a
            // second; after ReadTimeoutSeconds the connection is treated as dropped and reconnected like any other drop.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(ReadTimeoutSeconds));

            while (totalRead < size)
            {
                int read;
                try
                {
                    read = await Connection.ReceiveAsync(mem.Slice(totalRead), timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    LogError($"ReadBytesFromCmdAsync: no answer from the console in {ReadTimeoutSeconds} s. Treating the connection as dropped.");
                    _dropped = true;
                    return Array.Empty<byte>();
                }

                // Socket closed or no data available
                if (read == 0)
                {
                    LogError(
                        $"ReadBytesFromCmdAsync: Socket returned 0 bytes. " +
                        $"Expected {size}, received {totalRead}. Aborting read."
                    );

                    _dropped = true;
                    return Array.Empty<byte>();
                }

                totalRead += read;
            }

            // ONLY decode once we have ALL expected bytes
            var result = DecodeResult(mem, length);
            return result;
        }
        catch (SocketException ex)
        {
            LogError(
                $"Socket error in ReadBytesFromCmdAsync. " +
                $"Length: {length}, Size: {size}. " +
                $"Error: {ex.Message} (Code: {ex.SocketErrorCode}). " +
                $"Socket will be reset."
            );

            // Reset the socket connection to recover from socket errors
            InitializeSocket();
            _dropped = true;
            return Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException || ex is InvalidOperationException)
        {
            LogError(
                $"Exception in ReadBytesFromCmdAsync. " +
                $"Length: {length}, Size: {size}, Buffer Length: {buffer.Length}. " +
                $"Error: {ex}"
            );
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private Task<byte[]> ReadMulti(
        ICommandBuilder b,
        IReadOnlyDictionary<ulong, int> offsetSizes,
        CancellationToken token)
    {
        var totalSize = offsetSizes.Values.Sum();
        var cmd = b.PeekMulti(offsetSizes);
        return ReadBytesFromCmdAsync(cmd, totalSize, token);
    }


    private async Task Write(ICommandBuilder b, byte[] data, ulong offset, CancellationToken token)
    {
        if (data.Length <= MaximumTransferSize)
        {
            var cmd = b.Poke(offset, data);
            await SendAsync(cmd, token).ConfigureAwait(false);
            return;
        }
        int byteCount = data.Length;
        for (int i = 0; i < byteCount; i += MaximumTransferSize)
        {
            var length = byteCount - i;
            if (length > MaximumTransferSize)
                length = MaximumTransferSize;
            var cmd = GetPoke(b, data, offset, i, length);
            await SendAsync(cmd, token).ConfigureAwait(false);
            await Task.Delay((MaximumTransferSize / DelayFactor) + BaseDelay, token).ConfigureAwait(false);
        }
    }
}
