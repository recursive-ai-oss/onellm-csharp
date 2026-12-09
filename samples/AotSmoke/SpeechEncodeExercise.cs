using System.Text;
using OneLlm.Providers.OpenAI;

namespace OneLlm.AotSmoke;

/// <summary>Encodes a short tone in every speech format under NativeAOT: the codec library's encoders are part of the published app.</summary>
internal static class SpeechEncodeExercise
{
    /// <summary>Runs the exercise.</summary>
    /// <returns>0 when every format produced a file that starts with its container's marker.</returns>
    public static int Run()
    {
        byte[] pcm = new byte[24000 * 2];
        for (int i = 0; i < 24000; i++)
        {
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), (short)(8000 * Math.Sin(2 * Math.PI * 220 * i / 24000)));
        }

        foreach ((string format, string marker) in new[] { ("mp3", "\u00ff"), ("wav", "RIFF"), ("flac", "fLaC"), ("opus", "OggS"), ("aac", "\u00ff"), ("pcm", "") })
        {
            using SpeechEncoder encoder = SpeechEncoder.Create(format, pcm.Length)!;
            encoder.Write(pcm);
            encoder.Finish();
            using var file = new MemoryStream();
            while (encoder.TryTake(out byte[] part))
            {
                file.Write(part);
            }

            byte[] bytes = file.ToArray();
            if (bytes.Length == 0 || (marker.Length > 0 && !Encoding.Latin1.GetString(bytes, 0, marker.Length).Equals(marker, StringComparison.Ordinal)))
            {
                Console.WriteLine($"speech encode FAILED: {format}");
                return 1;
            }
        }

        Console.WriteLine("speech encode ok");
        return 0;
    }
}
