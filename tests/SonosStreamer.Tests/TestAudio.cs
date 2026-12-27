namespace SonosStreamer.Tests;

/// <summary>Writes small valid WAV files so tests don't need real music.</summary>
internal static class TestAudio
{
    public static string MakeWav(int sampleRate, short bits, short channels, double seconds)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-test-{Guid.NewGuid():N}.wav");
        int bytesPerSample = bits / 8;
        int dataLen = (int)(sampleRate * seconds) * channels * bytesPerSample;
        using var w = new BinaryWriter(File.Create(path));
        w.Write("RIFF"u8.ToArray()); w.Write(36 + dataLen); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write(channels);
        w.Write(sampleRate); w.Write(sampleRate * channels * bytesPerSample);
        w.Write((short)(channels * bytesPerSample)); w.Write(bits);
        w.Write("data"u8.ToArray()); w.Write(dataLen);
        var rnd = new Random(42);
        var data = new byte[dataLen];
        rnd.NextBytes(data);
        w.Write(data);
        return path;
    }
}
