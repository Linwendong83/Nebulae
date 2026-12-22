using K4os.Compression.LZ4.Streams;
using ZstdSharp;
using System;
using System.IO;
using System.Threading.Tasks;
using NebulaeModel.Networking.Serialization;
using NebulaeModel.Utils;

namespace NebulaeModel.Networking
{
    internal static class BinaryUtils
    {
        private const int BUFFER_SIZE = 8192;
        internal const int ZstdLevel = ConnectionCompressionContext.BulkLevel;

        internal static void RequireHeader(BinaryReader reader, int expected)
        {
            var position = reader.BaseStream.Position;
            if (reader.ReadInt32() != expected) throw new ParseException("Invalid binary payload header");
            reader.BaseStream.Position = position;
        }

        internal static bool IsZstdFrame(byte[] bytes) =>
            bytes != null && bytes.Length >= 4 && bytes[0] == 0x28 && bytes[1] == 0xB5 && bytes[2] == 0x2F && bytes[3] == 0xFD;

        /// <summary>
        /// Zstd Level 3 compression of a raw snapshot, safe to call on a background thread.
        /// The result is a normal standalone Zstd frame that <see cref="Reader"/> auto-detects.
        /// </summary>
        internal static byte[] CompressZstd(byte[] raw, int level = ZstdLevel)
        {
            if (raw == null) throw new ArgumentNullException(nameof(raw));
            using (var ms = new MemoryStream(raw.Length / 2 + 64))
            {
                using (var zs = new CompressionStream(ms, level, 0, true))
                    zs.Write(raw, 0, raw.Length);
                return ms.ToArray();
            }
        }

        /// <summary>
        /// Compresses buffers on a worker thread and delivers the results (or failure) back on
        /// the Unity main thread, so snapshot senders never block on Zstd CPU work.
        /// </summary>
        internal static void CompressZstdInBackground(byte[][] buffers, Action<byte[][]> completed, Action<Exception> failed, int level = ZstdLevel)
        {
            if (buffers == null) throw new ArgumentNullException(nameof(buffers));
            Task.Run(() =>
            {
                try
                {
                    var compressed = new byte[buffers.Length][];
                    for (var i = 0; i < buffers.Length; i++) compressed[i] = CompressZstd(buffers[i], level);
                    UnityDispatchQueue.RunOnMainThread(() => completed(compressed));
                }
                catch (Exception error)
                {
                    UnityDispatchQueue.RunOnMainThread(() => failed(error));
                }
            });
        }

        internal sealed class Writer : System.IDisposable
        {
            private readonly MemoryStream ms;
            private readonly LZ4EncoderStream ls;
            private readonly BufferedStream bs;
            private readonly BinaryWriter bw;

            public BinaryWriter BinaryWriter => bw;

            public Writer()
            {
                ms = new MemoryStream();
                ls = LZ4Stream.Encode(ms);
                bs = new BufferedStream(ls, BUFFER_SIZE);
                bw = new BinaryWriter(bs);
            }

            public void Dispose()
            {
                bw?.Close();
                bs?.Dispose();
                ls?.Dispose();
                ms?.Dispose();
                GC.SuppressFinalize(this);
            }

            public byte[] CloseAndGetBytes()
            {
                bw?.Close();
                return ms?.ToArray() ?? Array.Empty<byte>();
            }
        }

        /// <summary>Uncompressed writer used on the main thread; the buffer is Zstd-compressed off-thread.</summary>
        internal sealed class RawWriter : System.IDisposable
        {
            private readonly MemoryStream ms;
            private readonly BinaryWriter bw;

            public BinaryWriter BinaryWriter => bw;

            public RawWriter()
            {
                ms = new MemoryStream();
                bw = new BinaryWriter(ms);
            }

            public byte[] CloseAndGetBytes()
            {
                bw?.Flush();
                return ms?.ToArray() ?? Array.Empty<byte>();
            }

            public void Dispose()
            {
                bw?.Dispose();
                ms?.Dispose();
                GC.SuppressFinalize(this);
            }
        }

        internal class Reader : System.IDisposable
        {
            private readonly MemoryStream ms;
            private readonly LZ4DecoderStream ls;
            private readonly DecompressionStream zs;
            private readonly BufferedStream bs;
            private readonly BinaryReader br;

            public BinaryReader BinaryReader => br;

            public Reader(byte[] bytes, int? header = null, bool byteHeader = false)
            {
                bytes ??= Array.Empty<byte>();
                ms = new MemoryStream(bytes);
                Stream stream;
                if (IsZstdFrame(bytes))
                {
                    zs = new DecompressionStream(ms, 0, true, true);
                    stream = zs;
                }
                else
                {
                    ls = LZ4Stream.Decode(ms);
                    stream = ls;
                }
                bs = new BufferedStream(stream, BUFFER_SIZE);
                br = header.HasValue ? new HeaderReader(bs, header.Value, byteHeader) : new BinaryReader(bs);
            }

            public void RequireEnd()
            {
                if (br.BaseStream.ReadByte() != -1) throw new ParseException("Trailing binary payload data");
            }

            public void Dispose()
            {
                br?.Close();
                bs?.Dispose();
                zs?.Dispose();
                ls?.Dispose();
                ms?.Dispose();
                GC.SuppressFinalize(this);
            }
        }

        private sealed class HeaderReader(Stream stream, int header, bool byteHeader) : BinaryReader(stream)
        {
            private bool headerRead;

            public override int ReadInt32()
            {
                var value = base.ReadInt32();
                if (!byteHeader && !headerRead)
                {
                    if (value != header) throw new ParseException("Invalid binary payload header");
                    headerRead = true;
                }
                return value;
            }

            public override byte ReadByte()
            {
                var value = base.ReadByte();
                if (byteHeader && !headerRead)
                {
                    if (value != header) throw new ParseException("Invalid binary payload header");
                    headerRead = true;
                }
                return value;
            }
        }
    }
}
