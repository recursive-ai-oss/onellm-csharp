using System.Buffers.Binary;
using OneAudio;
using OneAudio.Aac;
using OneAudio.Flac;
using OneAudio.Mp3;
using OneAudio.Opus;

namespace OneLlm.Providers.OpenAI;

/// <summary>
/// Turns the 24 kHz mono 16-bit PCM of a Realtime speech response into the format the caller asked for, the formats <c>/audio/speech</c> offers.
/// Input arrives in pieces as the server sends it and encoded bytes come out as soon as an encoder has a whole frame, so a stream yields audio
/// while the response is still being made. One internal encoder per format; <see cref="Create"/> is the one place that maps a format name to its encoder.
/// </summary>
internal abstract class SpeechEncoder : IDisposable
{
    public const int SampleRate = 24000;

    private readonly Queue<byte[]> _output = new();
    private int _carry = -1;

    /// <summary>The media type <c>/audio/speech</c> sends for this format.</summary>
    public abstract string ContentType { get; }

    public bool TryTake(out byte[] chunk) => _output.TryDequeue(out chunk!);

    /// <summary>Takes PCM bytes (16-bit little-endian). A sample split across two calls is rejoined.</summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty)
        {
            return;
        }

        int start = 0;
        short[] samples = new short[(pcm.Length + 1) / 2];
        int count = 0;
        if (_carry >= 0)
        {
            samples[count++] = (short)(_carry | (pcm[0] << 8));
            _carry = -1;
            start = 1;
        }

        for (; start + 1 < pcm.Length; start += 2)
        {
            samples[count++] = BinaryPrimitives.ReadInt16LittleEndian(pcm[start..]);
        }

        if (start < pcm.Length)
        {
            _carry = pcm[start];
        }

        if (count > 0)
        {
            Encode(samples.AsSpan(0, count));
        }
    }

    /// <summary>Flushes what is buffered. Call once, after the last <see cref="Write"/>.</summary>
    public abstract void Finish();

    protected abstract void Encode(ReadOnlySpan<short> samples);

    /// <summary>Releases what the codec holds. Safe to call before or after <see cref="Finish"/>.</summary>
    public virtual void Dispose()
    {
    }

    protected void Emit(byte[] bytes)
    {
        if (bytes.Length > 0)
        {
            _output.Enqueue(bytes);
        }
    }

    protected static float[] ToFloat(ReadOnlySpan<short> samples)
    {
        float[] f = new float[samples.Length];
        for (int i = 0; i < f.Length; i++)
        {
            f[i] = samples[i] / 32768f;
        }

        return f;
    }

    // ---- the seam for formats the codec library does not have yet ----

    public const string WorkingFormats = "mp3, wav, pcm, flac, opus, aac, pcmu, pcma";

    /// <summary>The format used when the request names none: mp3, as for <c>/audio/speech</c>.</summary>
    public static string DefaultFormat => "mp3";

    /// <summary>True when the format is produced from the server's 24 kHz PCM by a local encoder (the server itself makes pcmu and pcma).</summary>
    public static bool IsLocalFormat(string format) => format is "wav" or "pcm" or "flac" or "opus" or "aac" or "mp3";

    /// <summary>True when <see cref="Create"/> has an encoder for the format.</summary>
    public static bool HasEncoder(string format) => format is "mp3" or "wav" or "pcm" or "flac" or "opus" or "aac";

    /// <summary>
    /// Makes the encoder for a format, or null when there is none. A new format is a class and a case here.
    /// </summary>
    /// <param name="format">The lower-case format name.</param>
    /// <param name="totalPcmBytes">The whole input length when it is known up front (a call that is not streamed), else null. It lets wav and flac write
    /// exact sizes and checksums in their headers.</param>
    public static SpeechEncoder? Create(string format, long? totalPcmBytes) => format switch
    {
        "wav" => new WavSpeechEncoder(totalPcmBytes),
        "pcm" => new RawSpeechEncoder("audio/pcm"),
        "flac" => new FlacSpeechEncoder(totalPcmBytes is not null),
        "opus" => new OpusSpeechEncoder(),
        "aac" => new AacSpeechEncoder(),
        "mp3" => new Mp3SpeechEncoder(totalPcmBytes is not null),
        _ => null,
    };
}

/// <summary>PCM with nothing added.</summary>
internal sealed class RawSpeechEncoder(string contentType) : SpeechEncoder
{
    public override string ContentType => contentType;

    protected override void Encode(ReadOnlySpan<short> samples)
    {
        byte[] bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        }

        Emit(bytes);
    }

    public override void Finish()
    {
    }
}

/// <summary>A RIFF/WAVE file of 16-bit mono PCM at 24 kHz. With an unknown length (a stream) both size fields say "until the end".</summary>
internal sealed class WavSpeechEncoder(long? totalPcmBytes) : SpeechEncoder
{
    private bool _started;

    public override string ContentType => "audio/wav";

    protected override void Encode(ReadOnlySpan<short> samples)
    {
        Start();
        byte[] bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
        }

        Emit(bytes);
    }

    public override void Finish() => Start();

    private void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        // The maximum value in both size fields is the usual way to say "until the end" when the length is not known yet.
        uint data = totalPcmBytes is { } n ? (uint)n : uint.MaxValue;
        uint riff = totalPcmBytes is { } m ? 36u + (uint)m : uint.MaxValue;
        byte[] h = new byte[44];
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), riff);
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), SampleRate * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), data);
        Emit(h);
    }
}

/// <summary>
/// A native FLAC file at 24 kHz. A stream starts with STREAMINFO that does not know the length (the format allows it, and <c>/audio/speech</c>
/// streams the same way); a whole file is written header-last so its STREAMINFO carries the length and the MD5.
/// </summary>
internal sealed class FlacSpeechEncoder : SpeechEncoder
{
    private readonly FlacPacketEncoder _encoder = new(new AudioFormat(SampleRate, 1, ChannelMask.FrontLeft, NativeSampleType.PcmSigned16, 16), new FlacEncoderSettings());
    private readonly List<byte[]>? _held;

    public FlacSpeechEncoder(bool whole)
    {
        if (whole)
        {
            _held = [];
        }
        else
        {
            Emit(Header());
        }
    }

    public override string ContentType => "audio/flac";

    protected override void Encode(ReadOnlySpan<short> samples)
    {
        int[] ints = new int[samples.Length];
        for (int i = 0; i < ints.Length; i++)
        {
            ints[i] = samples[i];
        }

        ReadOnlySpan<int> rest = ints;
        while (!rest.IsEmpty)
        {
            int taken = _encoder.WriteInteger(rest);
            rest = rest[taken..];
            Drain();
        }
    }

    public override void Dispose()
    {
        _encoder.Dispose();
        base.Dispose();
    }

    public override void Finish()
    {
        _encoder.Finish();
        Drain();
        if (_held is not null)
        {
            Emit(Header());
            foreach (byte[] frame in _held)
            {
                Emit(frame);
            }
        }
    }

    private byte[] Header()
    {
        byte[] info = _encoder.GetStreamInfoBlock();
        byte[] header = new byte[4 + info.Length];
        "fLaC"u8.CopyTo(header);
        info.CopyTo(header.AsSpan(4));
        return header;
    }

    private void Drain()
    {
        while (_encoder.TryReadPacket(out FlacPacket packet))
        {
            byte[] bytes = packet.Data.ToArray();
            if (_held is not null)
            {
                _held.Add(bytes);
            }
            else
            {
                Emit(bytes);
            }
        }
    }
}

/// <summary>An Ogg Opus file. The writer resamples 24 kHz to 48 kHz itself; pages come out as they fill.</summary>
internal sealed class OpusSpeechEncoder : SpeechEncoder
{
    private readonly OpusFileWriter _writer;

    public OpusSpeechEncoder()
    {
        _writer = new OpusFileWriter(new Sink(this), new OpusFileWriterSettings { Channels = 1, InputSampleRate = SampleRate, Encoder = new OpusEncoderSettings { Channels = 1, Application = OpusApplication.Audio, BitrateBps = 64000 } }, leaveOpen: true);
    }

    public override string ContentType => "audio/opus";

    protected override void Encode(ReadOnlySpan<short> samples) => _writer.Write(ToFloat(samples));

    public override void Finish() => _writer.Finish();

    public override void Dispose()
    {
        _writer.Dispose();
        base.Dispose();
    }

    // Hands each write of the file writer on as a chunk.
    private sealed class Sink(OpusSpeechEncoder owner) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => owner.Emit(buffer.AsSpan(offset, count).ToArray());

        public override void Write(ReadOnlySpan<byte> buffer) => owner.Emit(buffer.ToArray());

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>AAC-LC in ADTS frames, the stream <c>/audio/speech</c> sends for aac: 24 kHz mono, each frame with its own header.</summary>
internal sealed class AacSpeechEncoder : SpeechEncoder
{
    private readonly AacEncoder _encoder = new(SampleRate, 1, new AacEncoderSettings { Adts = true });

    public override string ContentType => "audio/aac";

    protected override void Encode(ReadOnlySpan<short> samples)
    {
        ReadOnlySpan<float> rest = ToFloat(samples);
        while (!rest.IsEmpty)
        {
            int taken = _encoder.Write(rest);
            rest = rest[taken..];
            Drain();
        }
    }

    public override void Finish()
    {
        _encoder.Finish();
        Drain();
    }

    private void Drain()
    {
        while (_encoder.TryReadPacket(out AacPacket packet))
        {
            Emit(packet.Data.ToArray());
        }
    }
}

/// <summary>
/// MP3 (MPEG-2 Layer III) at 24 kHz mono, 128 kbit/s constant bit rate, the stream <c>/audio/speech</c> sends for mp3 (observed from the API). A stream
/// is frames only: the Info header that lets players cut the encoder delay and padding comes first in a file and is known only at the end, so a
/// whole file is written header-last and a stream has none.
/// </summary>
internal sealed class Mp3SpeechEncoder : SpeechEncoder
{
    private readonly Mp3Encoder _encoder = new(SampleRate, 1, new Mp3EncoderSettings { Bitrate = 128000, RateControl = Mp3RateControl.Cbr });
    private readonly List<byte[]>? _held;

    public Mp3SpeechEncoder(bool whole)
    {
        if (whole)
        {
            _held = [];
        }
    }

    public override string ContentType => "audio/mpeg";

    protected override void Encode(ReadOnlySpan<short> samples)
    {
        ReadOnlySpan<float> rest = ToFloat(samples);
        while (!rest.IsEmpty)
        {
            int taken = _encoder.Write(rest);
            rest = rest[taken..];
            Drain();
        }
    }

    public override void Finish()
    {
        _encoder.Finish();
        Drain();
        if (_held is not null)
        {
            // With no input there are no frames and no Info frame to write.
            if (_held.Count > 0)
            {
                Emit(_encoder.CreateInfoFrame());
            }

            foreach (byte[] frame in _held)
            {
                Emit(frame);
            }
        }
    }

    private void Drain()
    {
        while (_encoder.TryReadFrame(out Mp3Packet frame))
        {
            byte[] bytes = frame.Data.ToArray();
            if (_held is not null)
            {
                _held.Add(bytes);
            }
            else
            {
                Emit(bytes);
            }
        }
    }
}
