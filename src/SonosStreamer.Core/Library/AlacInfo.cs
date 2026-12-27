using System.Buffers.Binary;

namespace SonosStreamer.Core.Library;

/// <summary>
/// Reads the true bit depth and sample rate of an Apple Lossless (ALAC) .m4a file
/// from its "alac" configuration box. The general tag library can't report the
/// bit depth, and misreports sample rates above 65 kHz.
/// </summary>
internal static class AlacInfo
{
    public static (int Bits, int SampleRate)? Read(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            // The info lives in the "moov" header, at the start or the end of the file.
            const int chunk = 2 * 1024 * 1024;
            foreach (var offset in new[] { 0L, Math.Max(0, f.Length - chunk) })
            {
                f.Seek(offset, SeekOrigin.Begin);
                var buf = new byte[(int)Math.Min(chunk, f.Length - offset)];
                f.ReadExactly(buf);
                var found = Find(buf);
                if (found != null) return found;
            }
        }
        catch { /* fall back to tag library values */ }
        return null;
    }

    internal static (int Bits, int SampleRate)? Find(ReadOnlySpan<byte> data)
    {
        // Inner box layout (36 bytes): size, "alac", version/flags, frameLength,
        // compatibleVersion, bitDepth, pb, mb, kb, channels, maxRun(2), maxFrameBytes(4),
        // avgBitRate(4), sampleRate(4).
        for (int i = 0; i + 36 <= data.Length; i++)
        {
            if (data[i + 4] != 'a' || data[i + 5] != 'l' || data[i + 6] != 'a' || data[i + 7] != 'c') continue;
            if (BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4)) != 36) continue;
            int bits = data[i + 17];
            int rate = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 32, 4));
            if (bits is 16 or 20 or 24 or 32 && rate is > 0 and <= 768_000) return (bits, rate);
        }
        return null;
    }
}
