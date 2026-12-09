using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using OneLlm.Providers.OpenAI;

namespace OneLlm.Tests.Media;

/// <summary>
/// Checks every speech encoder against an independent decoder: ffprobe must name the expected container and codec, and ffmpeg must decode the
/// file without an error and to the length of the source (the tolerance per format is in <see cref="Cases"/>). ffmpeg is used as a black box;
/// the tests are skipped on a machine that does not have it.
/// </summary>
public class SpeechEncoderTests
{
    private const int Rate = 24000;

    // format, container (ffprobe format_name contains), codec, decoded sample rate, tolerance in milliseconds.
    // opus decodes at 48 kHz and its writer trims the padding exactly; flac and wav are lossless and exact; aac has encoder priming (1024 samples,
    // 43 ms) and end padding (0 to 1023 samples), which an MP4 edit list would hide but a bare ADTS stream, the form /audio/speech sends, cannot:
    // the decoded stream is longer by 43 to 85 ms.
    public static TheoryData<string, string, string, int, int, bool> Cases() => new()
    {
        { "mp3", "mp3", "mp3", 24000, 1, false },
        { "mp3", "mp3", "mp3", 24000, 100, true },
        { "wav", "wav", "pcm_s16le", 24000, 1, false },
        { "wav", "wav", "pcm_s16le", 24000, 1, true },
        { "flac", "flac", "flac", 24000, 1, false },
        { "flac", "flac", "flac", 24000, 1, true },
        { "opus", "ogg", "opus", 48000, 1, false },
        { "opus", "ogg", "opus", 48000, 1, true },
        { "aac", "aac", "aac", 24000, 90, false },
        { "aac", "aac", "aac", 24000, 90, true },
    };

    // About two seconds of voiced-sounding signal: three harmonics under a 4 Hz syllable envelope and a little noise.
    private static byte[] Speechlike(double seconds)
    {
        int n = (int)(seconds * Rate);
        byte[] pcm = new byte[n * 2];
        uint seed = 12345;
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / Rate;
            double envelope = 0.5 + (0.5 * Math.Sin(2 * Math.PI * 4 * t));
            double tone = Math.Sin(2 * Math.PI * 140 * t) + (0.5 * Math.Sin(2 * Math.PI * 280 * t)) + (0.25 * Math.Sin(2 * Math.PI * 560 * t));
            seed = (seed * 1664525) + 1013904223;
            double noise = (((seed >> 16) / 65535.0) - 0.5) * 0.05;
            short v = (short)Math.Round(((envelope * tone * 0.45) + noise) * 20000);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2), v);
        }

        return pcm;
    }

    private static byte[] Encode(string format, byte[] pcm, bool streamed, out int emittedBeforeFinish)
    {
        using SpeechEncoder encoder = SpeechEncoder.Create(format, streamed ? null : pcm.Length)!;
        using var file = new MemoryStream();
        emittedBeforeFinish = 0;
        if (streamed)
        {
            // Odd-sized pieces, as the network delivers them, to exercise the carry of a split sample.
            for (int at = 0; at < pcm.Length; at += 977)
            {
                encoder.Write(pcm.AsSpan(at, Math.Min(977, pcm.Length - at)));
                while (encoder.TryTake(out byte[] part))
                {
                    emittedBeforeFinish += part.Length;
                    file.Write(part);
                }
            }
        }
        else
        {
            encoder.Write(pcm);
        }

        encoder.Finish();
        while (encoder.TryTake(out byte[] part))
        {
            file.Write(part);
        }

        return file.ToArray();
    }

    private static (int ExitCode, byte[] Out, string Err) Run(string tool, string[] args)
    {
        var info = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args)
        {
            info.ArgumentList.Add(a);
        }

        using Process p = Process.Start(info)!;
        using var stdout = new MemoryStream();
        Task copy = p.StandardOutput.BaseStream.CopyToAsync(stdout);
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        copy.Wait();
        return (p.ExitCode, stdout.ToArray(), err);
    }

    private static bool HasFfmpeg()
    {
        try
        {
            return Run("ffmpeg", ["-version"]).ExitCode == 0 && Run("ffprobe", ["-version"]).ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_encoded_file_is_the_expected_container_and_decodes_to_the_source_length(string format, string container, string codec, int decodedRate, int toleranceMs, bool streamed)
    {
        Assert.SkipUnless(HasFfmpeg(), "ffmpeg and ffprobe are not installed");
        byte[] pcm = Speechlike(2.0);
        byte[] file = Encode(format, pcm, streamed, out int early);
        if (streamed)
        {
            // The file is written as the PCM arrives, not in one piece at the end.
            Assert.True(early > 0, $"{format}: nothing was produced before Finish");
        }

        string path = Path.Combine(Path.GetTempPath(), $"onellm-speech-{format}-{(streamed ? "stream" : "whole")}-{Environment.ProcessId}.{format}");
        File.WriteAllBytes(path, file);
        try
        {
            var probe = Run("ffprobe", ["-v", "error", "-show_entries", "format=format_name:stream=codec_name,sample_rate,channels", "-of", "json", path]);
            Assert.Equal(0, probe.ExitCode);
            using JsonDocument doc = JsonDocument.Parse(probe.Out);
            Assert.Contains(container, doc.RootElement.GetProperty("format").GetProperty("format_name").GetString(), StringComparison.Ordinal);
            JsonElement stream = doc.RootElement.GetProperty("streams")[0];
            Assert.Equal(codec, stream.GetProperty("codec_name").GetString());
            Assert.Equal(decodedRate.ToString(CultureInfo.InvariantCulture), stream.GetProperty("sample_rate").GetString());
            Assert.Equal(1, stream.GetProperty("channels").GetInt32());

            // Decode to raw samples at the file's own rate. -v error prints nothing when the file is clean.
            var decoded = Run("ffmpeg", ["-v", "error", "-i", path, "-f", "s16le", "-ac", "1", "-"]);
            Assert.Equal(0, decoded.ExitCode);
            Assert.True(decoded.Err.Length == 0, $"{format}: ffmpeg reported: {decoded.Err}");
            double seconds = decoded.Out.Length / 2.0 / decodedRate;
            double sourceSeconds = pcm.Length / 2.0 / Rate;
            Assert.True(Math.Abs(seconds - sourceSeconds) * 1000 <= Math.Max(toleranceMs, 1) + (format is "wav" or "flac" or "opus" ? 1 : 0), $"{format} {(streamed ? "streamed" : "whole")}: decoded {seconds:F4} s against {sourceSeconds:F4} s");

            // The null decode the brief names, as a second look at the same file.
            var nul = Run("ffmpeg", ["-v", "error", "-i", path, "-f", "null", "-"]);
            Assert.Equal(0, nul.ExitCode);
            Assert.Equal(string.Empty, nul.Err);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Pcm_passes_through_and_a_split_sample_is_rejoined()
    {
        byte[] pcm = Speechlike(0.1);
        Assert.Equal(pcm, Encode("pcm", pcm, streamed: true, out _));
        Assert.Equal(pcm, Encode("pcm", pcm, streamed: false, out _));
    }

    [Fact]
    public void A_whole_wav_names_its_length_and_a_streamed_one_says_until_the_end()
    {
        byte[] pcm = Speechlike(0.1);
        byte[] whole = Encode("wav", pcm, streamed: false, out _);
        Assert.Equal((uint)pcm.Length, BitConverter.ToUInt32(whole, 40));
        Assert.Equal((uint)(36 + pcm.Length), BitConverter.ToUInt32(whole, 4));
        byte[] streamed = Encode("wav", pcm, streamed: true, out _);
        Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(streamed, 40));
        Assert.Equal(whole.Length, streamed.Length);
    }

    [Fact]
    public void Mp3_is_the_default_and_every_format_has_an_encoder()
    {
        Assert.Equal("mp3", SpeechEncoder.DefaultFormat);
        foreach (string format in new[] { "mp3", "wav", "pcm", "flac", "opus", "aac" })
        {
            Assert.True(SpeechEncoder.HasEncoder(format), format);
            using SpeechEncoder? encoder = SpeechEncoder.Create(format, null);
            Assert.NotNull(encoder);
        }

        Assert.Equal("audio/mpeg", SpeechEncoder.Create("mp3", null)!.ContentType);
    }
}
