using System.Buffers.Binary;
using System.IO.Compression;

namespace Gua.Cloud.Client;

internal static class ReviewPng
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint crc = (uint)n;
        for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }).ToArray();

    // ZLibStream may read past the end marker or accept EOF before the checksum.
    // Deliver the final input byte separately and record whether the decoder needed more.
    private sealed class ZlibInput : MemoryStream
    {
        public bool ReadPastEnd { get; private set; }
        private int Limit(int requested)
        {
            long remaining = Length - Position;
            if (remaining == 0 && requested > 0) ReadPastEnd = true;
            return remaining > 1 ? (int)Math.Min(requested, remaining - 1) : requested;
        }
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Limit(count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Limit(buffer.Length)]);
    }

    internal static bool Valid(ReadOnlySpan<byte> png)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (png.Length < 45 || !png.StartsWith(signature)) return false;
        var chunks = png[8..];
        int rowBytes = 0, height = 0;
        using var compressed = new ZlibInput();
        while (chunks.Length >= 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (length > chunks.Length - 12) return false;
            var type = chunks.Slice(4, 4);
            var data = chunks.Slice(8, (int)length);
            uint crc = uint.MaxValue;
            foreach (byte b in chunks.Slice(4, 4 + data.Length)) crc = CrcTable[(crc ^ b) & 255] ^ (crc >> 8);
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(chunks[(8 + data.Length)..])) return false;
            chunks = chunks[(12 + data.Length)..];
            if (rowBytes == 0)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13) return false;
                int width = BinaryPrimitives.ReadInt32BigEndian(data);
                height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                int channels = data[9] switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
                if (width <= 0 || height <= 0 || (long)width * height > 16777216 || channels == 0 ||
                    data[8] != 8 || data[10] != 0 || data[11] != 0 || data[12] != 0) return false;
                rowBytes = 1 + width * channels;
            }
            else if (type.SequenceEqual("IDAT"u8)) compressed.Write(data);
            else if (type.SequenceEqual("IEND"u8))
            {
                if (length != 0 || !chunks.IsEmpty || compressed.Length == 0) return false;
                compressed.Position = 0;
                using var pixels = new ZLibStream(compressed, CompressionMode.Decompress);
                byte[] block = new byte[8192];
                long decoded = 0;
                int count;
                while ((count = pixels.Read(block)) != 0)
                {
                    if (decoded + count > (long)rowBytes * height) return false;
                    for (int i = (int)((rowBytes - decoded % rowBytes) % rowBytes); i < count; i += rowBytes)
                        if (block[i] > 4) return false;
                    decoded += count;
                }
                return decoded == (long)rowBytes * height && compressed.Position == compressed.Length && !compressed.ReadPastEnd;
            }
            else return false;
        }
        return false;
    }
}
