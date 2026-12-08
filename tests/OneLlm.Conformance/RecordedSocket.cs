using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OneLlm.Conformance;

/// <summary>
/// A recorded WebSocket conversation (the Realtime API): the connection that was asked for and every text frame, in the order they crossed the
/// wire, each marked as sent by the client or the server. Stored as one JSON file next to the HTTP fixtures; <c>"kind": "websocket"</c> tells them apart.
/// Replay is exact: the client must send each recorded client frame, in order, with equal JSON.
/// </summary>
public sealed partial class RecordedSocketFixture
{
    /// <summary>The format version this harness reads and writes (the same numbering as <see cref="RecordedFixture"/>).</summary>
    public const int CurrentFormat = 1;

    /// <summary>What the fixture shows, in a sentence.</summary>
    public string? Description { get; set; }

    /// <summary>The path and query of the connection, for example <c>/v1/realtime?model=gpt-realtime-2.1-mini</c>. Never carries a credential.</summary>
    public string Path { get; set; } = "";

    /// <summary>The HTTP status of the upgrade: 101 when the connection opened, anything else when the server refused it (then there are no frames).</summary>
    public int Status { get; set; } = 101;

    /// <summary>The frames, in order.</summary>
    public List<RecordedFrame> Frames { get; set; } = [];

    /// <summary>Reads a fixture from JSON text.</summary>
    /// <param name="json">The text.</param>
    /// <returns>The fixture.</returns>
    /// <exception cref="InvalidDataException">The text is not a WebSocket fixture of a supported format.</exception>
    public static RecordedSocketFixture Parse(string json)
    {
        JsonObject root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("A fixture is a JSON object.");
        if ((root["format"]?.GetValue<int>() ?? 0) != CurrentFormat || root["kind"]?.GetValue<string>() != "websocket")
        {
            throw new InvalidDataException("Not a WebSocket fixture of a supported format.");
        }

        var fixture = new RecordedSocketFixture
        {
            Description = root["description"]?.GetValue<string>(),
            Path = root["path"]?.GetValue<string>() ?? "",
            Status = root["status"]?.GetValue<int>() ?? 101,
        };
        foreach (JsonNode? f in root["frames"]?.AsArray() ?? [])
        {
            JsonObject frame = f!.AsObject();
            fixture.Frames.Add(new RecordedFrame(frame["from"]!.GetValue<string>() == "client", frame["json"]!.DeepClone()));
        }

        return fixture;
    }

    /// <summary>Loads a fixture file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The fixture.</returns>
    public static RecordedSocketFixture Load(string path) => Parse(File.ReadAllText(path, Encoding.UTF8));

    /// <summary>Writes the fixture as indented JSON.</summary>
    /// <returns>The text, ending in a line break.</returns>
    public string ToJson()
    {
        var root = new JsonObject { ["format"] = CurrentFormat, ["kind"] = "websocket" };
        if (Description is not null)
        {
            root["description"] = Description;
        }

        root["path"] = Path;
        root["status"] = Status;
        var frames = new JsonArray();
        foreach (RecordedFrame f in Frames)
        {
            frames.Add(new JsonObject { ["from"] = f.FromClient ? "client" : "server", ["json"] = f.Json.DeepClone() });
        }

        root["frames"] = frames;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
    }

    /// <summary>
    /// Makes a recording fit to commit: identifiers the server minted (events, sessions, responses, items, conversations) become numbered placeholders,
    /// the same one wherever the same identifier recurs; secrets and key-shaped strings are removed; and audio is cut to <paramref name="audioFrames"/>
    /// frames of at most <paramref name="audioBytes"/> bytes each, so a fixture holds a few milliseconds of sound and not the whole utterance.
    /// </summary>
    /// <param name="audioFrames">How many <c>response.output_audio.delta</c> frames to keep.</param>
    /// <param name="audioBytes">The most audio bytes to keep in each (rounded down to a whole 16-bit sample).</param>
    /// <param name="secrets">Literal secrets to remove.</param>
    public void Scrub(int audioFrames, int audioBytes, IEnumerable<string>? secrets = null)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] literals = [.. secrets ?? []];
        int kept = 0;
        var result = new List<RecordedFrame>();
        foreach (RecordedFrame frame in Frames)
        {
            JsonNode json = frame.Json.DeepClone();
            if (!frame.FromClient && json["type"]?.GetValue<string>() == "response.output_audio.delta")
            {
                if (++kept > audioFrames)
                {
                    continue;
                }

                byte[] bytes = Convert.FromBase64String(json["delta"]!.GetValue<string>());
                int n = Math.Min(bytes.Length, audioBytes) & ~1;
                json["delta"] = Convert.ToBase64String(bytes, 0, n);
            }

            result.Add(new RecordedFrame(frame.FromClient, ScrubNode(json, ids, literals)));
        }

        Frames = result;
        Path = FixtureScrubber.ScrubText(Path, literals);
        if (Description is not null)
        {
            Description = FixtureScrubber.ScrubText(Description, literals);
        }
    }

    /// <summary>Finds what a fixture still contains that should have been scrubbed.</summary>
    /// <returns>One line per finding, naming where it is and what kind it is, never the value. Empty when the fixture is clean.</returns>
    public IReadOnlyList<string> FindViolations()
    {
        var found = new List<string>();
        if (Path.Contains("key", StringComparison.OrdinalIgnoreCase) && Path.Contains('='))
        {
            foreach (string part in Path.Split('?').Skip(1).SelectMany(q => q.Split('&')))
            {
                if (part.StartsWith("key=", StringComparison.OrdinalIgnoreCase) || part.StartsWith("api_key=", StringComparison.OrdinalIgnoreCase) || part.StartsWith("access_token=", StringComparison.OrdinalIgnoreCase))
                {
                    found.Add("connection path carries a credential");
                }
            }
        }

        for (int i = 0; i < Frames.Count; i++)
        {
            string text = Frames[i].Json.ToJsonString();
            if (FixtureScrubber.ScrubText(text, null) != text)
            {
                found.Add($"frame {i} holds a key, token or account identifier");
            }

            if (MintedId().IsMatch(text))
            {
                found.Add($"frame {i} holds a server-minted identifier");
            }
        }

        return found;
    }

    // Identifiers the Realtime server mints: prefix, underscore, a long run of letters and digits. Placeholders ("evt_scrubbed3") do not match.
    [GeneratedRegex(@"\b(?:evt|event|sess|resp|item|conv|msg|rs|call|req|org|proj|rl)_(?!scrubbed)[A-Za-z0-9]{6,}\b")]
    private static partial Regex MintedId();

    private static JsonNode ScrubNode(JsonNode node, Dictionary<string, string> ids, string[] literals)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, v) in o)
                {
                    copy[key] = v is null ? null : ScrubNode(v, ids, literals);
                }

                return copy;
            case JsonArray a:
                var items = new JsonArray();
                foreach (JsonNode? v in a)
                {
                    items.Add(v is null ? null : ScrubNode(v, ids, literals));
                }

                return items;
            case JsonValue value when value.TryGetValue(out string? text):
                string replaced = MintedId().Replace(text, m =>
                {
                    if (!ids.TryGetValue(m.Value, out string? placeholder))
                    {
                        string prefix = m.Value[..m.Value.IndexOf('_')];
                        placeholder = $"{prefix}_scrubbed{ids.Count + 1}";
                        ids[m.Value] = placeholder;
                    }

                    return placeholder;
                });
                return JsonValue.Create(FixtureScrubber.ScrubText(replaced, literals))!;
            default:
                return node.DeepClone();
        }
    }
}

/// <summary>One recorded frame.</summary>
/// <param name="FromClient">True when the client sent it, false when the server did.</param>
/// <param name="Json">The frame's JSON text, parsed.</param>
public sealed record RecordedFrame(bool FromClient, JsonNode Json);

/// <summary>
/// Plays a <see cref="RecordedSocketFixture"/> back as a <see cref="WebSocket"/>: the server's frames come out of <c>ReceiveAsync</c> in order, and
/// every frame the client sends must equal the next recorded client frame. A client that sends something else, or reads when it should have sent,
/// gets a <see cref="FixtureMismatchException"/> naming the first difference.
/// </summary>
public sealed class ReplayWebSocket : WebSocket
{
    private readonly RecordedSocketFixture _fixture;
    private readonly List<byte> _outgoing = [];
    private int _next;
    private byte[]? _pending;
    private int _pendingAt;
    private WebSocketState _state = WebSocketState.Open;
    private WebSocketCloseStatus? _closeStatus;

    /// <summary>Creates a socket over a fixture.</summary>
    /// <param name="fixture">The fixture. Its frames are played from the first.</param>
    public ReplayWebSocket(RecordedSocketFixture fixture)
    {
        _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
    }

    /// <summary>Throws if the client stopped before the whole recording was played.</summary>
    /// <exception cref="FixtureMismatchException">Frames remain.</exception>
    public void AssertAllUsed()
    {
        if (_next < _fixture.Frames.Count || _pending is not null)
        {
            throw new FixtureMismatchException($"{_fixture.Frames.Count - _next} recorded frame(s) were never played; the next is from the {(_fixture.Frames[_next].FromClient ? "client" : "server")}.");
        }
    }

    /// <summary>True when the client has abandoned the socket (abort or dispose) before the recording ended.</summary>
    public bool Abandoned { get; private set; }

    /// <inheritdoc />
    public override WebSocketCloseStatus? CloseStatus => _closeStatus;

    /// <inheritdoc />
    public override string? CloseStatusDescription => null;

    /// <inheritdoc />
    public override WebSocketState State => _state;

    /// <inheritdoc />
    public override string? SubProtocol => null;

    /// <inheritdoc />
    public override void Abort()
    {
        Abandoned = true;
        _state = WebSocketState.Aborted;
    }

    /// <inheritdoc />
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _closeStatus = closeStatus;
        _state = WebSocketState.Closed;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _closeStatus = closeStatus;
        _state = WebSocketState.CloseSent;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (_state == WebSocketState.Open)
        {
            Abandoned = true;
        }

        _state = WebSocketState.Closed;
    }

    /// <inheritdoc />
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_pending is null)
        {
            if (_next >= _fixture.Frames.Count)
            {
                // The recording ended: the server closes the connection.
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, null));
            }

            RecordedFrame frame = _fixture.Frames[_next];
            if (frame.FromClient)
            {
                throw new FixtureMismatchException($"The client read from the socket where the recording has it send frame {_next}: {Describe(frame.Json)}.");
            }

            _pending = Encoding.UTF8.GetBytes(frame.Json.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            _pendingAt = 0;
            _next++;
        }

        int n = Math.Min(buffer.Count, _pending.Length - _pendingAt);
        _pending.AsSpan(_pendingAt, n).CopyTo(buffer.AsSpan());
        _pendingAt += n;
        bool end = _pendingAt == _pending.Length;
        if (end)
        {
            _pending = null;
        }

        return Task.FromResult(new WebSocketReceiveResult(n, WebSocketMessageType.Text, end));
    }

    /// <inheritdoc />
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _outgoing.AddRange(buffer);
        if (!endOfMessage)
        {
            return Task.CompletedTask;
        }

        byte[] bytes = [.. _outgoing];
        _outgoing.Clear();
        if (messageType != WebSocketMessageType.Text)
        {
            throw new FixtureMismatchException("The client sent a binary frame; the recording has text frames only.");
        }

        if (_next >= _fixture.Frames.Count)
        {
            throw new FixtureMismatchException("The client sent a frame after the recording ended.");
        }

        RecordedFrame expected = _fixture.Frames[_next];
        if (!expected.FromClient)
        {
            throw new FixtureMismatchException($"The client sent a frame where the recording has the server send frame {_next}: {Describe(expected.Json)}.");
        }

        JsonNode actual = JsonNode.Parse(bytes)!;
        if (!JsonNode.DeepEquals(expected.Json, actual))
        {
            throw new FixtureMismatchException($"Client frame {_next} differs from the recording. Recorded: {expected.Json.ToJsonString()} Sent: {actual.ToJsonString()}");
        }

        _next++;
        return Task.CompletedTask;
    }

    private static string Describe(JsonNode json) => json["type"]?.GetValue<string>() ?? "(no type)";
}

/// <summary>
/// Wraps a live <see cref="WebSocket"/> and records the text frames that cross it into a <see cref="RecordedSocketFixture"/>. Records everything;
/// call <see cref="RecordedSocketFixture.Scrub"/> before writing the fixture anywhere.
/// </summary>
public sealed class RecordingWebSocket : WebSocket
{
    private readonly WebSocket _inner;
    private readonly RecordedSocketFixture _fixture;
    private readonly List<byte> _incoming = [];
    private readonly List<byte> _outgoing = [];
    private readonly object _gate = new();

    /// <summary>Creates the wrapper.</summary>
    /// <param name="inner">The open connection.</param>
    /// <param name="fixture">Where the frames are added.</param>
    public RecordingWebSocket(WebSocket inner, RecordedSocketFixture fixture)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
    }

    /// <inheritdoc />
    public override WebSocketCloseStatus? CloseStatus => _inner.CloseStatus;

    /// <inheritdoc />
    public override string? CloseStatusDescription => _inner.CloseStatusDescription;

    /// <inheritdoc />
    public override WebSocketState State => _inner.State;

    /// <inheritdoc />
    public override string? SubProtocol => _inner.SubProtocol;

    /// <inheritdoc />
    public override void Abort() => _inner.Abort();

    /// <inheritdoc />
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        _inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

    /// <inheritdoc />
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        _inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    /// <inheritdoc />
    public override void Dispose() => _inner.Dispose();

    /// <inheritdoc />
    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        WebSocketReceiveResult result = await _inner.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (result.MessageType == WebSocketMessageType.Text)
        {
            _incoming.AddRange(buffer.AsSpan(0, result.Count).ToArray());
            if (result.EndOfMessage)
            {
                Add(fromClient: false, _incoming);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        if (messageType == WebSocketMessageType.Text)
        {
            _outgoing.AddRange(buffer.ToArray());
            if (endOfMessage)
            {
                Add(fromClient: true, _outgoing);
            }
        }

        return _inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }

    private void Add(bool fromClient, List<byte> bytes)
    {
        JsonNode? json = JsonNode.Parse(bytes.ToArray());
        bytes.Clear();
        if (json is not null)
        {
            lock (_gate)
            {
                _fixture.Frames.Add(new RecordedFrame(fromClient, json));
            }
        }
    }
}
