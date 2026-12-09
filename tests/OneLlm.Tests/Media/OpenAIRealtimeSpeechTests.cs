using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using OneLlm.Catalog;
using OneLlm.Conformance;
using OneLlm.Http;
using OneLlm.Media;
using OneLlm.Messages;
using OneLlm.Providers;
using OneLlm.Providers.OpenAI;

namespace OneLlm.Tests.Media;

/// <summary>Speech over the Realtime API on recordings made against the live service (testdata/providers/openai/direct/speech/realtime-*.json).</summary>
public class OpenAIRealtimeSpeechTests
{
    private const string Model = "gpt-realtime-2.1-mini";

    private static RecordedSocketFixture Fixture(string name) =>
        RecordedSocketFixture.Load(Path.Combine(MediaHarness.FixtureRoot, "openai", "direct", "speech", "realtime-" + name + ".json"));

    // Opens each fixture in turn, as one connection per attempt. The connector checks what the client asked for: the path, and that the key
    // travels in the Authorization header and nowhere in the URL.
    private sealed class Replay
    {
        private readonly Queue<RecordedSocketFixture> _fixtures;

        public Replay(params RecordedSocketFixture[] fixtures)
        {
            _fixtures = new Queue<RecordedSocketFixture>(fixtures);
        }

        public List<ReplayWebSocket> Sockets { get; } = [];

        public int Connections { get; private set; }

        public RealtimeConnector Connector => (uri, headers, ct) =>
        {
            Connections++;
            RecordedSocketFixture fixture = _fixtures.Dequeue();
            Assert.Equal("wss", uri.Scheme);
            Assert.Equal(fixture.Path, uri.PathAndQuery);
            Assert.DoesNotContain(MediaRun.FakeKey, uri.ToString(), StringComparison.Ordinal);
            Assert.Equal("Bearer " + MediaRun.FakeKey, Assert.Single(headers).Value);
            if (fixture.Status != 101)
            {
                throw new WebSocketRefusedException(fixture.Status, null);
            }

            var socket = new ReplayWebSocket(fixture);
            Sockets.Add(socket);
            return Task.FromResult<WebSocket>(socket);
        };

        public OpenAIProvider Provider(RetryPolicy? retry = null, TimeProvider? time = null) =>
            new(
                new OpenAIOptions { ApiKey = new Secret(MediaRun.FakeKey), Catalog = MediaRun.Catalog, Retry = retry ?? RetryPolicy.None, RealtimeConnector = Connector },
                time ?? new ManualTimeProvider());
    }

    // The audio deltas the fixture kept, in order.
    private static byte[] RecordedAudio(RecordedSocketFixture fixture) =>
        [.. fixture.Frames.Where(f => !f.FromClient && (string?)f.Json["type"] == "response.output_audio.delta").SelectMany(f => Convert.FromBase64String((string)f.Json["delta"]!))];

    private static JsonObject Session(RecordedSocketFixture fixture) =>
        (JsonObject)fixture.Frames.First(f => f.FromClient && (string?)f.Json["type"] == "session.update").Json["session"]!;

    [Fact]
    public async Task Plain_speech_returns_the_audio_priced_from_the_usage_the_response_reports()
    {
        RecordedSocketFixture fixture = Fixture("plain");
        var replay = new Replay(fixture);
        SpeechResponse r = await replay.Provider().SynthesizeAsync(new SpeechRequest { Model = Model, Input = "Your appointment is on Tuesday at 4:30 pm.", Format = "pcm" });
        Assert.Equal(RecordedAudio(fixture), r.Audio.ToArray());
        Assert.Equal("audio/pcm", r.ContentType);
        Assert.Empty(r.Warnings);
        Assert.Equal("Your appointment is on Tuesday at 4:30 pm.", r.Transcript);
        // The response reported 96 input tokens (64 of them cached text) and 107 output tokens (57 audio, so 50 text):
        // 32 x 0.6 + 64 x 0.06 + 50 x 2.4 + 57 x 20 = 19.2 + 3.84 + 120 + 1140 = 1283.04 per million = 0.00128304.
        Assert.Equal(0.00128304m, r.Cost!.Total);
        Assert.Equal(32, r.Usage!.InputTokens);
        Assert.Equal(64, r.Usage.CacheReadInputTokens);
        Assert.Equal(107, r.Usage.OutputTokens);
        Assert.Equal(57, r.Usage.GetCounter("outputAudioTokens"));
        replay.Sockets.Single().AssertAllUsed();
    }

    [Fact]
    public async Task Wav_is_the_pcm_with_a_header_and_the_default_format()
    {
        RecordedSocketFixture fixture = Fixture("wav");
        var replay = new Replay(fixture);
        // The session sent is the recorded one, so this also checks the voice and the 24 kHz PCM output format on the wire.
        SpeechResponse r = await replay.Provider().SynthesizeAsync(new SpeechRequest { Model = Model, Input = "The package arrives tomorrow morning.", Voice = "marin", Format = "wav" });
        byte[] pcm = RecordedAudio(fixture);
        byte[] wav = r.Audio.ToArray();
        Assert.Equal("audio/wav", r.ContentType);
        Assert.Equal(44 + pcm.Length, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal((uint)(36 + pcm.Length), BitConverter.ToUInt32(wav, 4));
        Assert.Equal("WAVEfmt ", Encoding.ASCII.GetString(wav, 8, 8));
        Assert.Equal(24000u, BitConverter.ToUInt32(wav, 24));
        Assert.Equal((ushort)16, BitConverter.ToUInt16(wav, 34));
        Assert.Equal((uint)pcm.Length, BitConverter.ToUInt32(wav, 40));
        Assert.Equal(pcm, wav[44..]);
        Assert.NotNull(r.Cost);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public async Task A_stream_yields_the_header_then_the_audio_and_reports_the_cost_at_the_end()
    {
        RecordedSocketFixture fixture = Fixture("stream");
        var replay = new Replay(fixture);
        await using SpeechAudio audio = await replay.Provider().StreamSynthesisAsync(new SpeechRequest { Model = Model, Input = "Please hold while we connect your call.", Format = "wav" });
        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Null(audio.Completion);
        using var ms = new MemoryStream();
        await audio.Audio.CopyToAsync(ms);
        byte[] bytes = ms.ToArray();
        // A stream cannot know its length in advance: both size fields say "until the end".
        Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(bytes, 4));
        Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(bytes, 40));
        Assert.Equal(RecordedAudio(fixture), bytes[44..]);
        SpeechCompletion done = Assert.IsType<SpeechCompletion>(audio.Completion);
        // 92 input tokens, none cached; 77 output tokens, 46 of them audio: 92 x 0.6 + 31 x 2.4 + 46 x 20 = 55.2 + 74.4 + 920 = 1049.6 per million.
        Assert.Equal(0.0010496m, done.Cost!.Total);
        Assert.Equal("Please hold while we connect your call.", done.Transcript);
        Assert.Empty(done.Warnings);
        replay.Sockets.Single().AssertAllUsed();
    }

    [Fact]
    public async Task Instructions_and_speed_travel_in_the_session()
    {
        RecordedSocketFixture fixture = Fixture("instructions");
        var replay = new Replay(fixture);
        SpeechResponse r = await replay.Provider().SynthesizeAsync(new SpeechRequest
        {
            Model = Model,
            Input = "Welcome back. Let's pick up where we left off.",
            Voice = "cedar",
            Instructions = "Speak calmly and warmly, like a bedtime story.",
            Speed = 0.8,
            Format = "pcm",
        });
        // The replay would have refused any other frame; this pins the parts that carry the request.
        JsonObject session = Session(fixture);
        Assert.Contains("Delivery: Speak calmly and warmly", (string)session["instructions"]!, StringComparison.Ordinal);
        Assert.Equal(0.8, (double)session["audio"]!["output"]!["speed"]!);
        Assert.Equal("cedar", (string)session["audio"]!["output"]!["voice"]!);
        Assert.Equal("Welcome back. Let's pick up where we left off.", r.Transcript);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public async Task An_error_event_becomes_the_typed_error_and_nothing_is_returned()
    {
        var replay = new Replay(Fixture("error-event"));
        var request = new SpeechRequest { Model = Model, Input = "This request is refused.", Format = "pcm", ExtraParameters = new JsonObject { ["max_output_tokens"] = -5 } };
        BadRequestException e = await Assert.ThrowsAsync<BadRequestException>(() => replay.Provider().SynthesizeAsync(request));
                Assert.Contains("max_output_tokens", e.Message, StringComparison.Ordinal);
        Assert.True(replay.Sockets.Single().Abandoned || replay.Sockets.Single().State == WebSocketState.Closed);
    }

    [Fact]
    public async Task A_refused_handshake_is_an_auth_error_without_the_key()
    {
        var replay = new Replay(Fixture("refused-401"));
        AuthException e = await Assert.ThrowsAsync<AuthException>(() => replay.Provider().SynthesizeAsync(new SpeechRequest { Model = Model, Input = "This request is refused.", Format = "pcm" }));
        Assert.Equal(401, e.StatusCode);
        Assert.DoesNotContain(MediaRun.FakeKey, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_error_before_any_audio_is_retried_under_the_retry_policy()
    {
        // The first attempt: the recorded opening and request, then a server error instead of audio. The second attempt is the whole recording.
        RecordedSocketFixture good = Fixture("plain");
        var failing = new RecordedSocketFixture { Path = good.Path };
        failing.Frames.AddRange(good.Frames.Take(4));
        failing.Frames.Add(new RecordedFrame(false, JsonNode.Parse("""{"type":"error","error":{"type":"server_error","code":"server_error","message":"The server had an error."}}""")!));
        var replay = new Replay(failing, good);
        var retry = new RetryPolicy { MaxRetries = 1, BaseDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero, JitterFraction = 0 };
        SpeechResponse r = await replay.Provider(retry).SynthesizeAsync(new SpeechRequest { Model = Model, Input = "Your appointment is on Tuesday at 4:30 pm.", Format = "pcm" });
        Assert.Equal(2, replay.Connections);
        Assert.NotNull(r.Cost);
        Assert.True(replay.Sockets[0].Abandoned);
    }

    [Fact]
    public async Task A_transcript_that_differs_from_the_input_warns_and_is_returned()
    {
        RecordedSocketFixture fixture = Fixture("plain");
        int at = fixture.Frames.FindIndex(f => (string?)f.Json["type"] == "response.output_audio_transcript.done");
        JsonNode changed = fixture.Frames[at].Json.DeepClone();
        changed["transcript"] = "Your appointment is on Wednesday at 4:30 pm.";
        fixture.Frames[at] = new RecordedFrame(false, changed);
        var replay = new Replay(fixture);
        SpeechResponse r = await replay.Provider().SynthesizeAsync(new SpeechRequest { Model = Model, Input = "Your appointment is on Tuesday at 4:30 pm.", Format = "pcm" });
        ResponseWarning w = Assert.Single(r.Warnings);
        Assert.Equal("transcript_mismatch", w.Code);
        Assert.Equal("Your appointment is on Wednesday at 4:30 pm.", r.Transcript);
    }

    [Fact]
    public void Transcripts_are_compared_by_their_letters_and_digits()
    {
        Assert.True(OpenAIMedia.SameWords("Hello, World!", "hello world"));
        Assert.True(OpenAIMedia.SameWords("Bonjour, je voudrais réserver.", "bonjour je voudrais réserver"));
        Assert.False(OpenAIMedia.SameWords("Say hello.", "Hello."));
        Assert.False(OpenAIMedia.SameWords("Call 555-0142", "Call five five five"));
    }

    [Fact]
    public async Task A_name_that_is_not_a_speech_format_is_refused_naming_the_ones_that_work()
    {
        var replay = new Replay();
        UnsupportedParameterException e = await Assert.ThrowsAsync<UnsupportedParameterException>(() => replay.Provider().SynthesizeAsync(new SpeechRequest { Model = Model, Input = "hi", Format = "ogg" }));
        Assert.Equal("format", e.Parameter);
        Assert.Contains(SpeechEncoder.WorkingFormats, e.Message, StringComparison.Ordinal);
        Assert.Equal(0, replay.Connections);
    }

    [Fact]
    public async Task Without_a_format_the_default_is_mp3_as_for_the_speech_endpoint()
    {
        var replay = new Replay(Fixture("wav"), Fixture("wav"));
        var request = new SpeechRequest { Model = Model, Input = "The package arrives tomorrow morning.", Voice = "marin" };
        SpeechResponse r = await replay.Provider().SynthesizeAsync(request);
        Assert.Equal("audio/mpeg", r.ContentType);
        Assert.Equal(r.Audio.ToArray(), (await replay.Provider().SynthesizeAsync(request with { Format = "mp3" })).Audio.ToArray());
        await using SpeechAudio streamed = await new Replay(Fixture("wav")).Provider().StreamSynthesisAsync(request);
        Assert.Equal("audio/mpeg", streamed.ContentType);
    }

    [Theory]
    [InlineData("mp3", "audio/mpeg", "\u00ff")]
    [InlineData("wav", "audio/wav", "RIFF")]
    [InlineData("pcm", "audio/pcm", null)]
    [InlineData("flac", "audio/flac", "fLaC")]
    [InlineData("opus", "audio/opus", "OggS")]
    [InlineData("aac", "audio/aac", "\u00ff")]
    public async Task Every_speech_format_is_encoded_from_the_recorded_pcm_whole_and_streamed(string format, string contentType, string? magic)
    {
        RecordedSocketFixture fixture = Fixture("wav");
        var whole = await new Replay(fixture).Provider().SynthesizeAsync(new SpeechRequest { Model = Model, Input = "The package arrives tomorrow morning.", Voice = "marin", Format = format });
        Assert.Equal(contentType, whole.ContentType);
        Assert.NotEmpty(whole.Audio.ToArray());
        if (magic is not null)
        {
            Assert.Equal(magic[0], (char)whole.Audio.Span[0]);
            if (magic.Length == 4)
            {
                Assert.Equal(magic, Encoding.ASCII.GetString(whole.Audio.Span[..4]));
            }
        }

        await using SpeechAudio audio = await new Replay(Fixture("wav")).Provider().StreamSynthesisAsync(new SpeechRequest { Model = Model, Input = "The package arrives tomorrow morning.", Voice = "marin", Format = format });
        Assert.Equal(contentType, audio.ContentType);
        using var ms = new MemoryStream();
        await audio.Audio.CopyToAsync(ms);
        Assert.NotEmpty(ms.ToArray());
        Assert.NotNull(audio.Completion);
        // Both took the same recorded PCM, so a format with no timing or checksum differences gives the same bytes.
        if (format is "pcm" or "aac" or "opus")
        {
            Assert.Equal(whole.Audio.ToArray(), ms.ToArray());
        }
    }

    [Fact]
    public async Task A_speed_outside_the_range_and_a_voice_the_model_lacks_are_refused_before_connecting()
    {
        var replay = new Replay();
        OpenAIProvider provider = replay.Provider();
        UnsupportedParameterException fast = await Assert.ThrowsAsync<UnsupportedParameterException>(() => provider.SynthesizeAsync(new SpeechRequest { Model = Model, Input = "hi", Speed = 2.0 }));
        Assert.Equal("speed", fast.Parameter);
        UnsupportedParameterException voice = await Assert.ThrowsAsync<UnsupportedParameterException>(() => provider.SynthesizeAsync(new SpeechRequest { Model = Model, Input = "hi", Voice = "nova" }));
        Assert.Equal("voice", voice.Parameter);
        Assert.Contains("marin", voice.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => provider.SynthesizeAsync(new SpeechRequest { Model = Model, Input = "hi", Speakers = [new SpeakerVoice("A", "alloy")] }));
        Assert.Equal(0, replay.Connections);
    }

    [Fact]
    public async Task Cancelling_a_stream_abandons_the_connection()
    {
        var replay = new Replay(Fixture("stream"));
        using var cts = new CancellationTokenSource();
        await using SpeechAudio audio = await replay.Provider().StreamSynthesisAsync(new SpeechRequest { Model = Model, Input = "Please hold while we connect your call.", Format = "pcm" }, cts.Token);
        byte[] buffer = new byte[16];
        await audio.Audio.ReadExactlyAsync(buffer, cts.Token);
        await cts.CancelAsync();
        byte[] rest = new byte[1_000_000];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await audio.Audio.ReadExactlyAsync(rest, cts.Token));
        await audio.DisposeAsync();
        Assert.True(replay.Sockets.Single().Abandoned);
    }

    [Fact]
    public void Usage_maps_each_modality_and_its_cached_part_without_counting_a_token_twice()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
            {"input_tokens":300,"output_tokens":120,
             "input_token_details":{"text_tokens":100,"audio_tokens":190,"image_tokens":10,"cached_tokens":80,
               "cached_tokens_details":{"text_tokens":40,"audio_tokens":30,"image_tokens":10}},
             "output_token_details":{"text_tokens":20,"audio_tokens":100}}
            """);
        Usage u = RealtimeSpeechRun.ReadUsage(doc.RootElement, Model);
        Assert.Equal(220, u.InputTokens);
        Assert.Equal(80, u.CacheReadInputTokens);
        Assert.Equal(160, u.GetCounter("inputAudioTokens"));
        Assert.Equal(30, u.GetCounter("cacheReadInputAudioTokens"));
        Assert.Equal(0, u.GetCounter("inputImageTokens"));
        Assert.Equal(10, u.GetCounter("cacheReadInputImageTokens"));
        Assert.Equal(120, u.OutputTokens);
        Assert.Equal(100, u.GetCounter("outputAudioTokens"));
    }

    [Fact]
    public async Task The_retired_models_keep_working_and_say_when_they_shut_down()
    {
        ManualTimeProvider time = new();
        using var http = new HttpClient(ReplayHandler.FromFile(Path.Combine(MediaHarness.FixtureRoot, "openai", "direct", "speech", "tts-1.json")));
        var provider = new OpenAIProvider(new OpenAIOptions { ApiKey = new Secret(MediaRun.FakeKey), HttpClient = http, Catalog = MediaRun.Catalog, Retry = RetryPolicy.None }, time);
        SpeechResponse before = await provider.SynthesizeAsync(new SpeechRequest { Model = "tts-1", Input = "Hello there", Voice = "nova" });
        ResponseWarning w = Assert.Single(before.Warnings);
        Assert.Equal("model_deprecated", w.Code);
        Assert.Equal("'tts-1' shuts down on 2027-01-06; use 'gpt-realtime-2.1-mini' instead.", w.Message);

        time.Advance(TimeSpan.FromDays(400));
        using var http2 = new HttpClient(ReplayHandler.FromFile(Path.Combine(MediaHarness.FixtureRoot, "openai", "direct", "speech", "tts-1.json")));
        var later = new OpenAIProvider(new OpenAIOptions { ApiKey = new Secret(MediaRun.FakeKey), HttpClient = http2, Catalog = MediaRun.Catalog, Retry = RetryPolicy.None }, time);
        SpeechResponse after = await later.SynthesizeAsync(new SpeechRequest { Model = "tts-1", Input = "Hello there", Voice = "nova" });
        Assert.Equal("'tts-1' shut down on 2027-01-06; use 'gpt-realtime-2.1-mini' instead.", Assert.Single(after.Warnings).Message);
    }
}
