using System.Text;
using System.Text.Json.Nodes;
using OneLlm.Catalog;
using OneLlm.Http;
using OneLlm.Messages;
using OneLlm.Providers;
using OneLlm.Providers.Anthropic;
using OneLlm.Providers.Gemini;
using OneLlm.Providers.OpenAI;
using OneLlm.Tests.Gemini;
using OneLlm.Tests.Providers;

namespace OneLlm.Tests.Running;

/// <summary>A runtime schema on <see cref="AskRequest.ResponseFormat"/>: the request each provider gets, and what the caller sees.</summary>
public class StructuredAskTests
{
    // Strict-compatible: every property required, objects closed.
    private const string Strict = """{"type":"object","properties":{"ok":{"type":"boolean"},"level":{"type":"integer"},"note":{"type":"string"}},"required":["ok","level","note"],"additionalProperties":false}""";

    // Optional property: fine for Anthropic and Gemini, not for OpenAI strict mode.
    private const string Optional = """{"type":"object","properties":{"ok":{"type":"boolean"},"level":{"type":"integer"},"note":{"type":"string"}},"required":["ok","level"],"additionalProperties":false}""";

    private const string Answer = """{"ok":true,"level":3,"note":"hi"}""";

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static ResponseFormat Format(string schema, bool strict = true) => ResponseFormat.FromSchema("verdict", Obj(schema), strict);

    private sealed class Capture(Func<string> respond) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        public string LastBody => Bodies[^1];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(respond(), Encoding.UTF8, "application/json") };
        }
    }

    private static string Escape(string text) => JsonValue.Create(text)!.ToJsonString();

    private static string AnthropicReply(string text, string stop = "end_turn") =>
        $$$"""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-4-5-20251001","content":[{"type":"text","text":{{{Escape(text)}}}}],"stop_reason":"{{{stop}}}","usage":{"input_tokens":10,"output_tokens":5}}""";

    private const string Refusal = """{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-4-5-20251001","content":[],"stop_reason":"refusal","usage":{"input_tokens":12,"output_tokens":9},"stop_details":{"type":"refusal","category":"general_harms","explanation":"I cannot help with that request."}}""";

    private static string ResponsesReply(string text) =>
        $$$"""{"id":"resp_1","object":"response","status":"completed","model":"gpt-5.4-nano","output":[{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":{{{Escape(text)}}},"annotations":[]}]}],"usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}""";

    private static string ChatReply(string text) =>
        $$$"""{"id":"c1","object":"chat.completion","model":"m","choices":[{"index":0,"message":{"role":"assistant","content":{{{Escape(text)}}}},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";

    private static string GeminiReply(string text) =>
        $$$"""{"candidates":[{"content":{"role":"model","parts":[{"text":{{{Escape(text)}}}}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":5,"candidatesTokenCount":3,"totalTokenCount":8}}""";

    private static Runtime Rt(string name, IProvider provider)
    {
        var runtime = new Runtime { GetEnvironmentVariable = _ => null };
        runtime.Providers.Set(name, provider);
        return runtime;
    }

    private static (Runtime Runtime, Capture Http) Anthropic(string reply)
    {
        var http = new Capture(() => reply);
        AnthropicProvider p = AnthropicProvider.Create(new Secret("test-key"), TimeProvider.System, new AnthropicOptions { Http = new HttpClient(http), BaseAddress = new Uri("http://localhost/"), Retry = RetryPolicy.None });
        return (Rt("anthropic", p), http);
    }

    private static (Runtime Runtime, Capture Http) OpenAI(OpenAIApi api, string reply)
    {
        var http = new Capture(() => reply);
        var p = new OpenAIProvider(new OpenAIOptions { ApiKey = new Secret("test-key"), HttpClient = new HttpClient(http), Catalog = OpenAIFx.Catalog, Retry = RetryPolicy.None }, TimeProvider.System, api);
        return (Rt("openai", p), http);
    }

    private static (Runtime Runtime, Capture Http) Gemini(string reply)
    {
        var http = new Capture(() => reply);
        var p = new GeminiProvider(new GeminiOptions
        {
            Time = TimeProvider.System,
            Auth = new GeminiApiKeyAuth(new Secret("test-key")),
            Http = new HttpClient(http),
            Retry = RetryPolicy.None,
            Catalog = GeminiHarness.DefaultCatalog,
        });
        return (Rt("gemini", p), http);
    }

    private static (Runtime Runtime, Capture Http) Preset(string preset, string reply)
    {
        var http = new Capture(() => reply);
        OpenAICompatibleProvider p = OpenAICompatibleProvider.FromPreset(OpenAIFx.Catalog, preset, TimeProvider.System, new Secret("test-key"), new HttpClient(http));
        return (Rt(preset, p), http);
    }

    private static AskRequest Ask(string model, ResponseFormat format) => new() { Model = model, Prompt = "Give ok true, level 3, note hi.", MaxOutputTokens = 200, ResponseFormat = format };

    // ---- Anthropic ----

    [Fact]
    public async Task Anthropic_gets_the_schema_in_output_config_format()
    {
        (Runtime rt, Capture http) = Anthropic(AnthropicReply(Answer));
        AskResult r = await rt.AskAsync(Ask("claude-haiku-4-5", Format(Optional)));
        Assert.Equal(Answer, r.Text);
        JsonObject body = Obj(http.LastBody);
        Assert.Equal($$$"""{"type":"json_schema","schema":{{{Optional}}}}""", body["output_config"]!["format"]!.ToJsonString());
        Assert.Null(body["system"]);
        Assert.DoesNotContain(r.Warnings, w => w.Code.StartsWith("structured_output", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Anthropic_gets_a_schema_outside_its_subset_in_the_system_prompt_with_a_warning()
    {
        const string open = """{"type":"object","properties":{"level":{"type":"integer","minimum":1},"meta":{"type":"object"}},"required":["level"]}""";
        (Runtime rt, Capture http) = Anthropic(AnthropicReply("""{"level":2}"""));
        AskResult r = await rt.AskAsync(Ask("claude-haiku-4-5", Format(open)));
        JsonObject body = Obj(http.LastBody);
        Assert.Null(body["output_config"]);
        string system = body["system"]!.ToJsonString();
        Assert.Contains("JSON Schema below", system, StringComparison.Ordinal);
        Assert.Contains("minimum", system, StringComparison.Ordinal);
        ResponseWarning w = Assert.Single(r.Warnings, w => w.Code == "structured_output_fallback");
        Assert.Contains("minimum", w.Message, StringComparison.Ordinal);
        Assert.Contains("additionalProperties must be false", w.Message, StringComparison.Ordinal);
        Assert.Equal("""{"level":2}""", r.Text);
    }

    // ---- OpenAI ----

    [Fact]
    public async Task OpenAI_Responses_sends_a_strict_compatible_schema_strict()
    {
        (Runtime rt, Capture http) = OpenAI(OpenAIApi.Responses, ResponsesReply(Answer));
        AskResult r = await rt.AskAsync(Ask("gpt-5.4-nano", Format(Strict)));
        Assert.Equal(Answer, r.Text);
        Assert.Equal($$$"""{"format":{"type":"json_schema","name":"verdict","schema":{{{Strict}}},"strict":true}}""", Obj(http.LastBody)["text"]!.ToJsonString());
        Assert.DoesNotContain(r.Warnings, w => w.Code.StartsWith("structured_output", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAI_Responses_downgrades_a_strict_schema_with_an_optional_property_to_non_strict_with_a_warning()
    {
        (Runtime rt, Capture http) = OpenAI(OpenAIApi.Responses, ResponsesReply(Answer));
        AskResult r = await rt.AskAsync(Ask("gpt-5.4-nano", Format(Optional)));
        // The caller's schema goes out as written; only the flag changes.
        Assert.Equal($$$"""{"format":{"type":"json_schema","name":"verdict","schema":{{{Optional}}},"strict":false}}""", Obj(http.LastBody)["text"]!.ToJsonString());
        ResponseWarning w = Assert.Single(r.Warnings, w => w.Code == "structured_output_not_enforced");
        Assert.Contains("note not listed in required", w.Message, StringComparison.Ordinal);
        Assert.Equal("responseFormat", w.Parameter);
    }

    [Fact]
    public async Task OpenAI_non_strict_is_sent_non_strict_without_a_warning()
    {
        (Runtime rt, Capture http) = OpenAI(OpenAIApi.Responses, ResponsesReply(Answer));
        AskResult r = await rt.AskAsync(Ask("gpt-5.4-nano", Format(Optional, strict: false)));
        Assert.False(Obj(http.LastBody)["text"]!["format"]!["strict"]!.GetValue<bool>());
        Assert.DoesNotContain(r.Warnings, w => w.Code.StartsWith("structured_output", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenAI_Chat_Completions_sends_json_schema_with_the_callers_strict_and_downgrades_like_Responses()
    {
        (Runtime rt, Capture http) = OpenAI(OpenAIApi.ChatCompletions, ChatReply(Answer));
        AskResult ok = await rt.AskAsync(Ask("gpt-5.4-nano", Format(Strict)));
        Assert.Equal($$$"""{"type":"json_schema","json_schema":{"name":"verdict","schema":{{{Strict}}},"strict":true}}""", Obj(http.LastBody)["response_format"]!.ToJsonString());
        Assert.DoesNotContain(ok.Warnings, w => w.Code.StartsWith("structured_output", StringComparison.Ordinal));

        AskResult down = await rt.AskAsync(Ask("gpt-5.4-nano", Format(Optional)));
        Assert.Equal($$$"""{"type":"json_schema","json_schema":{"name":"verdict","schema":{{{Optional}}},"strict":false}}""", Obj(http.LastBody)["response_format"]!.ToJsonString());
        Assert.Single(down.Warnings, w => w.Code == "structured_output_not_enforced");
    }

    [Fact]
    public async Task OpenAI_nested_objects_and_unsupported_keywords_are_found_too()
    {
        const string nested = """{"type":"object","properties":{"inner":{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]},"x":{"allOf":[{"type":"string"}]}},"required":["inner","x"],"additionalProperties":false}""";
        (Runtime rt, _) = OpenAI(OpenAIApi.Responses, ResponsesReply("{}"));
        AskResult r = await rt.AskAsync(Ask("gpt-5.4-nano", Format(nested)));
        ResponseWarning w = Assert.Single(r.Warnings, w => w.Code == "structured_output_not_enforced");
        Assert.Contains("/properties/inner: additionalProperties must be false", w.Message, StringComparison.Ordinal);
        Assert.Contains("'allOf' is not supported", w.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Anthropic_falls_back_for_a_recursive_schema_and_keeps_a_closed_nested_one_native()
    {
        const string recursive = """{"type":"object","properties":{"child":{"$ref":"#/$defs/node"}},"required":["child"],"additionalProperties":false,"$defs":{"node":{"type":"object","properties":{"next":{"$ref":"#/$defs/node"}},"required":[],"additionalProperties":false}}}""";
        (Runtime rt, Capture http) = Anthropic(AnthropicReply("{}"));
        AskResult r = await rt.AskAsync(Ask("claude-haiku-4-5", Format(recursive)));
        Assert.Contains("recursive schemas are not supported", Assert.Single(r.Warnings, w => w.Code == "structured_output_fallback").Message, StringComparison.Ordinal);
        Assert.Null(Obj(http.LastBody)["output_config"]);

        const string nested = """{"type":"object","properties":{"a":{"type":"object","properties":{"b":{"type":["string","null"],"format":"date"}},"required":["b"],"additionalProperties":false}},"required":["a"],"additionalProperties":false}""";
        AskResult ok = await rt.AskAsync(Ask("claude-haiku-4-5", Format(nested)));
        Assert.DoesNotContain(ok.Warnings, w => w.Code.StartsWith("structured_output", StringComparison.Ordinal));
        Assert.NotNull(Obj(http.LastBody)["output_config"]);
    }

    // ---- Gemini ----

    [Fact]
    public async Task Gemini_gets_the_schema_in_generationConfig()
    {
        (Runtime rt, Capture http) = Gemini(GeminiReply(Answer));
        AskResult r = await rt.AskAsync(Ask("gemini-3.8-flash", Format(Optional)));
        Assert.Equal(Answer, r.Text);
        JsonObject config = Obj(http.LastBody)["generationConfig"]!.AsObject();
        Assert.Equal("application/json", config["responseMimeType"]!.GetValue<string>());
        Assert.Equal(Optional, config["responseJsonSchema"]!.ToJsonString());
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public async Task Gemini_names_the_keywords_it_ignores_without_changing_the_schema()
    {
        const string withLength = """{"type":"object","properties":{"note":{"type":"string","minLength":2}},"required":["note"],"additionalProperties":false}""";
        (Runtime rt, Capture http) = Gemini(GeminiReply("""{"note":"hi"}"""));
        AskResult r = await rt.AskAsync(Ask("gemini-3.8-flash", Format(withLength)));
        Assert.Equal(withLength, Obj(http.LastBody)["generationConfig"]!["responseJsonSchema"]!.ToJsonString());
        ResponseWarning w = Assert.Single(r.Warnings);
        Assert.Contains("'minLength'", w.Message, StringComparison.Ordinal);
    }

    // ---- OpenAI-compatible ----

    [Fact]
    public async Task A_preset_with_json_schema_gets_it()
    {
        (Runtime rt, Capture http) = Preset("groq", ChatReply(Answer));
        AskResult r = await rt.AskAsync(Ask("groq:llama-3.3-70b-versatile", Format(Optional)));
        // A compatible server enforces its own rules, so the flag is the caller's.
        Assert.Equal($$$"""{"type":"json_schema","json_schema":{"name":"verdict","schema":{{{Optional}}},"strict":true}}""", Obj(http.LastBody)["response_format"]!.ToJsonString());
        Assert.DoesNotContain(r.Warnings, w => w.Code.StartsWith("structured_output", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_preset_with_only_json_mode_gets_json_mode_and_the_schema_in_the_system_prompt()
    {
        (Runtime rt, Capture http) = Preset("deepseek", ChatReply(Answer));
        AskResult r = await rt.AskAsync(Ask("deepseek:deepseek-chat", Format(Optional)));
        JsonObject body = Obj(http.LastBody);
        Assert.Equal("""{"type":"json_object"}""", body["response_format"]!.ToJsonString());
        JsonNode first = body["messages"]![0]!;
        Assert.Equal("system", first["role"]!.GetValue<string>());
        string system = first["content"]!.GetValue<string>();
        Assert.StartsWith("Answer with a single JSON value that conforms to the JSON Schema below. Output only the JSON, so that your whole reply parses as JSON as it is: no prose before or after it and no code fences (do not start with ```).\nSchema name: verdict\n", system, StringComparison.Ordinal);
        Assert.EndsWith(Optional, system, StringComparison.Ordinal);
        Assert.Single(r.Warnings, w => w.Code == "structured_output_fallback");
        Assert.Equal(Answer, r.Text);
    }

    [Fact]
    public async Task The_fallback_appends_to_the_callers_system_prompt()
    {
        (Runtime rt, Capture http) = Preset("deepseek", ChatReply(Answer));
        await rt.AskAsync(Ask("deepseek:deepseek-chat", Format(Optional)) with { System = "Be terse." });
        string system = Obj(http.LastBody)["messages"]![0]!["content"]!.GetValue<string>();
        Assert.StartsWith("Be terse.\n\nAnswer with a single JSON value", system, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_preset_with_neither_is_refused_before_anything_is_sent()
    {
        var user = CatalogLayer.FromYaml(CatalogLayer.User, """
            name: openai-compatible
            presets:
              deepseek:
                properties: { jsonMode: false }
            """);
        (Runtime rt, Capture http) = Preset("deepseek", ChatReply(Answer));
        rt.Catalog = rt.Catalog.WithLayer(user);
        UnsupportedParameterException e = await Assert.ThrowsAsync<UnsupportedParameterException>(() => rt.AskAsync(Ask("deepseek:deepseek-chat", Format(Optional))));
        Assert.Equal("responseFormat", e.Parameter);
        Assert.Empty(http.Bodies);
    }

    // ---- the Runtime surface ----

    [Fact]
    public async Task A_refusal_raises_RefusedException_with_a_schema_and_is_plain_text_without_one()
    {
        (Runtime rt, _) = Anthropic(Refusal);
        await Assert.ThrowsAsync<RefusedException>(() => rt.AskAsync(Ask("claude-haiku-4-5", Format(Optional))));

        (Runtime plain, _) = Anthropic(Refusal);
        AskResult r = await plain.AskAsync(new AskRequest { Model = "claude-haiku-4-5", Prompt = "x", MaxOutputTokens = 50 });
        Assert.Equal(FinishReason.Refusal, r.Finish);
    }

    [Fact]
    public async Task The_typed_ask_refuses_a_request_that_also_sets_a_format()
    {
        (Runtime rt, Capture http) = Anthropic(AnthropicReply(Answer));
        await Assert.ThrowsAsync<ArgumentException>(() => rt.AskAsync(Ask("claude-haiku-4-5", Format(Optional)), RunningJson.Default.Invoice));
        Assert.Empty(http.Bodies);
    }

    [Fact]
    public async Task Streaming_carries_the_format()
    {
        var http = new Capture(() => ResponsesStream(Answer));
        var p = new OpenAIProvider(new OpenAIOptions { ApiKey = new Secret("test-key"), HttpClient = new HttpClient(http), Catalog = OpenAIFx.Catalog, Retry = RetryPolicy.None }, TimeProvider.System, OpenAIApi.Responses);
        Runtime rt = Rt("openai", p);
        StreamingAnswer stream = rt.StreamAsync(Ask("gpt-5.4-nano", Format(Strict)));
        await foreach (StreamEvent _ in stream)
        {
        }

        AskResult r = await stream.Result;
        Assert.Equal(Answer, r.Text);
        JsonObject body = Obj(http.LastBody);
        Assert.True(body["stream"]!.GetValue<bool>());
        Assert.Equal("json_schema", body["text"]!["format"]!["type"]!.GetValue<string>());
        Assert.True(body["text"]!["format"]!["strict"]!.GetValue<bool>());
    }

    private static string ResponsesStream(string text)
    {
        string done = ResponsesReply(text);
        return "event: response.created\ndata: " + """{"type":"response.created","response":{"id":"resp_1","status":"in_progress","model":"gpt-5.4-nano"}}""" + "\n\n"
            + "event: response.output_item.added\ndata: " + """{"type":"response.output_item.added","output_index":0,"item":{"type":"message","id":"msg_1","role":"assistant","status":"in_progress","content":[]}}""" + "\n\n"
            + "event: response.output_text.delta\ndata: " + $$$"""{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":{{{Escape(text)}}}}""" + "\n\n"
            + "event: response.output_item.done\ndata: " + $$$"""{"type":"response.output_item.done","output_index":0,"item":{{{JsonNode.Parse(done)!["output"]![0]!.ToJsonString()}}}}""" + "\n\n"
            + "event: response.completed\ndata: " + $$$"""{"type":"response.completed","response":{{{done}}}}""" + "\n\n";
    }

    [Fact]
    public async Task A_chat_session_applies_the_format_to_each_turn()
    {
        (Runtime rt, Capture http) = Anthropic(AnthropicReply(Answer));
        using ChatSession chat = rt.Chat(Ask("claude-haiku-4-5", Format(Optional)));
        await chat.SendAsync("Give ok true, level 3, note hi.");
        Assert.Equal("json_schema", Obj(http.LastBody)["output_config"]!["format"]!["type"]!.GetValue<string>());
    }
}
