using System;
using System.Buffers;
using System.IO;
using System.Threading;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace NebulaeModel.Networking;

/// <summary>
/// Per-connection streaming Zstd compression context (windowLog=17 / 128 KiB rolling window,
/// Level 1, ZSTD_e_flush per frame) built on ZstdSharp's public stateful stream API
/// (<see cref="Compressor.WrapStream"/>/<see cref="Compressor.FlushStream"/> and
/// <see cref="Decompressor.UnwrapStream"/>), never on stateless one-shot Wrap/Unwrap.
/// Strictly single-threaded per direction:
/// - Encode: OrderedSendQueue's single pump thread only.
/// - Decode: WebSocket sequential OnMessage thread only.
/// Precompressed / JoinDataTransfer payloads MUST bypass this context via FlagRaw so the rolling
/// dictionary is never polluted or desynchronized by urgent interleaving.
/// </summary>
internal sealed class ConnectionCompressionContext : IDisposable
{
    public const int StreamLevel = 1;
    public const int BulkLevel = 3;
    public const int WindowLog = 17; // 128 KiB rolling window

    private readonly object encodeGate = new();
    private readonly object decodeGate = new();
    private Compressor streamCompressor;
    private Decompressor streamDecompressor;
    private int disposedFlag;

    public bool IsDisposed => Volatile.Read(ref disposedFlag) != 0;

    /// <summary>
    /// Compresses one frame with ZSTD_e_flush and returns an exact-sized array.
    /// Unlike <see cref="CompressBulk"/> this mutates the rolling encoder dictionary, so the caller
    /// MUST transmit the result (never fall back to an uncompressed frame) or the peer desyncs.
    /// </summary>
    public byte[] CompressStream(byte[] src, int offset, int length)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        lock (encodeGate)
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(ConnectionCompressionContext));
            var rented = CompressStreamPooledLocked(src, offset, length, out var written);
            try
            {
                var result = new byte[written];
                Buffer.BlockCopy(rented, 0, result, 0, written);
                return result;
            }
            finally { ArrayPool<byte>.Shared.Return(rented); }
        }
    }

    /// <summary>
    /// Pooled variant used by the framer: returns a buffer rented from <see cref="ArrayPool{T}.Shared"/>
    /// holding <paramref name="written"/> valid bytes. The caller must return it.
    /// </summary>
    internal int CompressStream(byte[] src, int offset, int length, out byte[] rented)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        lock (encodeGate)
        {
            if (IsDisposed) throw new ObjectDisposedException(nameof(ConnectionCompressionContext));
            var buffer = CompressStreamPooledLocked(src, offset, length, out var written);
            rented = buffer;
            return written;
        }
    }

    private byte[] CompressStreamPooledLocked(byte[] src, int offset, int length, out int written)
    {
        if (offset < 0 || length < 0 || offset > src.Length - length) throw new ArgumentOutOfRangeException(nameof(length));
        if (streamCompressor == null)
        {
            var compressor = new Compressor(StreamLevel);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, WindowLog);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 0);
            compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            streamCompressor = compressor;
        }

        var capacity = Math.Max(128, Compressor.GetCompressBound(length) + 64);
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        written = 0;
        try
        {
            var consumed = 0;
            while (consumed < length)
            {
                var beforeConsumed = consumed;
                var beforeWritten = written;
                OperationStatus status;
                int c, w;
                try
                {
                    status = streamCompressor.WrapStream(
                        new ReadOnlySpan<byte>(src, offset + consumed, length - consumed),
                        new Span<byte>(buffer, written, buffer.Length - written),
                        out c, out w, isFinalBlock: false);
                }
                catch (ZstdException error)
                {
                    throw new InvalidDataException("Zstd stream compression failed.", error);
                }
                consumed += c;
                written += w;
                if (status == OperationStatus.InvalidData)
                    throw new InvalidDataException("Zstd stream compression failed.");
                if (status == OperationStatus.DestinationTooSmall || written >= buffer.Length)
                {
                    if (written >= buffer.Length) buffer = GrowPooled(buffer, written);
                    else if (consumed == beforeConsumed && written == beforeWritten)
                        buffer = GrowPooled(buffer, written);
                }
                else if (consumed == beforeConsumed && written == beforeWritten)
                {
                    buffer = GrowPooled(buffer, written);
                }
            }

            // Flush the frame boundary (ZSTD_e_flush) and retry until Zstd reports the frame drained.
            while (true)
            {
                OperationStatus status;
                int w;
                try
                {
                    status = streamCompressor.FlushStream(new Span<byte>(buffer, written, buffer.Length - written), out w);
                }
                catch (ZstdException error)
                {
                    throw new InvalidDataException("Zstd stream flush failed.", error);
                }
                written += w;
                if (status == OperationStatus.Done) break;
                if (status == OperationStatus.InvalidData)
                    throw new InvalidDataException("Zstd stream flush failed.");
                // Need more output space: grow the pooled buffer and finish flushing.
                buffer = GrowPooled(buffer, written);
            }
            return buffer;
        }
        catch (ObjectDisposedException error)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw new InvalidDataException("Zstd stream compression context was disposed.", error);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    private static byte[] GrowPooled(byte[] buffer, int written)
    {
        var bigger = ArrayPool<byte>.Shared.Rent(Math.Max(buffer.Length * 2, written + 1024));
        Buffer.BlockCopy(buffer, 0, bigger, 0, written);
        ArrayPool<byte>.Shared.Return(buffer);
        return bigger;
    }

    /// <summary>
    /// Decodes exactly one ZSTD_e_flush frame from the ongoing stream into an array of
    /// <paramref name="expectedLength"/> bytes. Corrupt bytes or use after disposal surface as
    /// <see cref="InvalidDataException"/> so both Client and Server close the connection cleanly.
    /// </summary>
    public byte[] DecompressStream(byte[] src, int offset, int length, int expectedLength)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        if (offset < 0 || length <= 0 || offset > src.Length - length)
            throw new InvalidDataException("Invalid stream frame bounds.");
        if (expectedLength < 0 || expectedLength > PacketCompression.MaxDecompressedMessageBytes)
            throw new InvalidDataException("Invalid stream frame decoded length.");
        lock (decodeGate)
        {
            if (IsDisposed) throw new InvalidDataException("Stream compression context was disposed.", new ObjectDisposedException(nameof(ConnectionCompressionContext)));
            if (streamDecompressor == null)
            {
                var decompressor = new Decompressor();
                decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, WindowLog + 1);
                streamDecompressor = decompressor;
            }

            var result = new byte[expectedLength];
            var consumed = 0;
            var written = 0;
            Span<byte> spare = stackalloc byte[1];
            try
            {
                while (consumed < length)
                {
                    var status = streamDecompressor.UnwrapStream(
                        new ReadOnlySpan<byte>(src, offset + consumed, length - consumed),
                        new Span<byte>(result, written, expectedLength - written),
                        out var c, out var w);
                    if (status == OperationStatus.InvalidData)
                        throw new InvalidDataException("Invalid or corrupt Zstd stream frame.");
                    if (status == OperationStatus.Done)
                        throw new InvalidDataException("Unexpected end of a persistent Zstd stream frame.");
                    consumed += c;
                    written += w;
                    if (written == expectedLength) break;
                    if (c == 0 && w == 0)
                        throw new InvalidDataException("Zstd stream frame made no progress.");
                }

                // Any remaining input at the declared output size must yield no further decoded
                // bytes; a spare one-byte span detects an oversized frame instead of silently
                // accepting a truncated result and desynchronizing the next frame.
                while (consumed < length)
                {
                    var status = streamDecompressor.UnwrapStream(
                        new ReadOnlySpan<byte>(src, offset + consumed, length - consumed),
                        spare, out var c, out var w);
                    if (status == OperationStatus.InvalidData)
                        throw new InvalidDataException("Invalid or corrupt Zstd stream frame.");
                    if (w != 0)
                        throw new InvalidDataException("Zstd stream decoded more bytes than declared.");
                    if (status == OperationStatus.Done)
                        throw new InvalidDataException("Unexpected end of a persistent Zstd stream frame.");
                    if (c == 0) throw new InvalidDataException("Zstd stream frame trailing bytes.");
                    consumed += c;
                }

                // Probe with empty input in case output filled exactly while extra output is
                // still buffered inside the decoder.
                {
                    var status = streamDecompressor.UnwrapStream(
                        ReadOnlySpan<byte>.Empty, spare, out _, out var w);
                    if (status == OperationStatus.InvalidData)
                        throw new InvalidDataException("Invalid or corrupt Zstd stream frame.");
                    if (w != 0)
                        throw new InvalidDataException("Zstd stream decoded more bytes than declared.");
                }
            }
            catch (ZstdException error)
            {
                throw new InvalidDataException("Invalid or corrupt Zstd stream frame.", error);
            }
            catch (ObjectDisposedException error)
            {
                throw new InvalidDataException("Zstd stream decompression context was disposed.", error);
            }

            if (written != expectedLength || consumed != length)
                throw new InvalidDataException($"Zstd stream frame decoded {written} bytes, expected {expectedLength}.");
            return result;
        }
    }

    /// <summary>Stateless one-shot bulk compression (Level 3). Safe on any thread.</summary>
    public static byte[] CompressBulk(byte[] src, int offset, int length, int level = BulkLevel)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        if (offset < 0 || length < 0 || offset > src.Length - length) throw new ArgumentOutOfRangeException(nameof(length));
        using var compressor = new Compressor(level);
        var bound = Math.Max(64, Compressor.GetCompressBound(length));
        var rented = ArrayPool<byte>.Shared.Rent(bound);
        try
        {
            int written;
            try
            {
                written = compressor.Wrap(new ReadOnlySpan<byte>(src, offset, length), new Span<byte>(rented, 0, rented.Length));
            }
            catch (ZstdException error)
            {
                throw new InvalidDataException("Zstd bulk compression failed.", error);
            }
            var result = new byte[written];
            Buffer.BlockCopy(rented, 0, result, 0, written);
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    /// <summary>Stateless one-shot bulk decompression. Safe on any thread.</summary>
    public static byte[] DecompressBulk(byte[] src, int offset, int length, int expectedLength)
    {
        if (src == null) throw new ArgumentNullException(nameof(src));
        if (offset < 0 || length <= 0 || offset > src.Length - length)
            throw new InvalidDataException("Invalid bulk frame bounds.");
        if (expectedLength < 0 || expectedLength > PacketCompression.MaxDecompressedMessageBytes)
            throw new InvalidDataException("Invalid bulk frame decoded length.");
        using var decompressor = new Decompressor();
        var dst = new byte[expectedLength];
        try
        {
            var written = decompressor.Unwrap(new ReadOnlySpan<byte>(src, offset, length), new Span<byte>(dst));
            if (written != expectedLength)
                throw new InvalidDataException($"Zstd bulk decoded {written} bytes, expected {expectedLength}.");
            return dst;
        }
        catch (ZstdException error)
        {
            throw new InvalidDataException("Invalid or corrupt Zstd bulk frame.", error);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;
        lock (encodeGate)
        {
            streamCompressor?.Dispose();
            streamCompressor = null;
        }
        lock (decodeGate)
        {
            streamDecompressor?.Dispose();
            streamDecompressor = null;
        }
    }
}
