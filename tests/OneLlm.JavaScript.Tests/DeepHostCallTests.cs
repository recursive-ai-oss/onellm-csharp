using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using OneLlm.Secrets;
using OneLlm.Tests.Support;
using OneLlm.Tools;

namespace OneLlm.JavaScript.Tests;

/// <summary>
/// Scripts that call a host function from as deep as the default call depth allows, in functions with many local variables that have been compiled
/// because they run hot. The application's code (its log, tools and secret store) uses 300 KB of stack here. When it ran on top of the script's
/// frames that overflowed the stack, which ends the test process rather than failing a test.
/// </summary>
[Collection("MemoryBombs")]
public class DeepHostCallTests
{
    private const int StackBytes = 300 * 1024;

    // Only the time limit differs from the defaults: the scripts make thousands of host calls, and what they test is depth, not speed.
    private static readonly TimeSpan Time = TimeSpan.FromSeconds(60);

    // Recurses to just under the default limit of 1,000 calls, with the host call on the way down and on the way back. The call is in the warm-up
    // too: only a function that was compiled with the call in it holds enough stack.
    private static string Deep(string call, int locals) =>
        $$"""
        function f(n) { var {{string.Join(",", Enumerable.Range(0, locals).Select(i => $"a{i}=n"))}}; {{call}} if (n <= 0) return 0;
          const x = f(n - 1); {{call}} return x + {{string.Join("+", Enumerable.Range(0, locals).Select(i => $"a{i}"))}}; }
        for (let i = 0; i < 800; i++) f(20);
        f(997);
        return 'done';
        """;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseStack()
    {
        Span<byte> bytes = stackalloc byte[StackBytes];
        bytes.Fill(1);
        Assert.Equal(1, bytes[bytes.Length / 2]);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(300)]
    public async Task An_application_log_that_uses_much_stack_can_be_called_from_deep_in_a_script(int locals)
    {
        var log = new StackHungryLog();
        await Ends(Deep("ctx.log('');", locals), Js.Context(log: log), new JsSandboxOptions { TimeLimit = Time });
        Assert.True(log.Lines > 0);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(300)]
    public async Task Application_tools_and_secret_stores_can_be_called_from_deep_in_a_script(int locals)
    {
        var registry = new ToolRegistry();
        var tool = new StackHungryTool();
        registry.Add(tool);
        var store = new StackHungrySecrets();
        var options = new JsSandboxOptions { TimeLimit = Time, TrustedHost = true, ResolveHostContext = _ => new JsHostContext { Tools = registry, Secrets = new SecretScope(store, ["s"]) } };
        await Ends(Deep("if (n % 20 === 19) { ctx.callTool('hungry', {}); ctx.secret('k'); }", locals), Js.Context(), options);
        Assert.True(tool.Calls > 0);
        Assert.True(store.Calls > 0);
    }

    // The library's own functions, with nothing of the application's behind them.
    [Theory]
    [InlineData("console.log({ a: [n, { b: 2 }] });")]
    [InlineData("ctx.addCost({ counter: 'c', quantity: 1, unitPrice: 0 });")]
    [InlineData("if (n % 500 === 499) ctx.readFile('a.txt');")]
    [InlineData("if (n % 500 === 499) ctx.writeFile('b.txt', 'x');")]
    [InlineData("if (n % 200 === 199) ctx.fetch(URL).catch(() => 0);")]
    public async Task The_librarys_own_functions_can_be_called_from_deep_in_a_script(string call)
    {
        using var dir = new Scratch();
        File.WriteAllText(Path.Combine(dir.Root, "a.txt"), "hi");
        using var server = new StubServer(_ => new StubResponse(200, "ok"));
        foreach (int locals in new[] { 3, 300 })
        {
            await Ends(
                Deep(call.Replace("URL", $"'{server.BaseUri}'", StringComparison.Ordinal), locals),
                Js.Context(Capabilities.Files(dir.Root) + Capabilities.Network("127.0.0.1")),
                new JsSandboxOptions { TimeLimit = Time, MaxCostLines = 100_000 });
        }
    }

    // The clock is the one thing of the application's that stays on the script's thread: script reads it through Date, the engine for the time limit.
    // After a fetch the script goes on on a thread-pool thread, whose stack is smaller on some systems.
    [Theory]
    [InlineData(3, false)]
    [InlineData(300, false)]
    [InlineData(3, true)]
    [InlineData(300, true)]
    public async Task An_application_clock_that_uses_much_stack_can_be_read_from_deep_in_a_script(int locals, bool afterFetch)
    {
        using var server = new StubServer(_ => new StubResponse(200, "ok"));
        var clock = new StackHungryClock();
        string wait = afterFetch ? $"await ctx.fetch('{server.BaseUri}');\n" : "";
        await Ends(wait + Deep("Date.now();", locals), Js.Context(Capabilities.Network("127.0.0.1"), clock), new JsSandboxOptions { TimeLimit = Time });
        Assert.True(clock.Reads > 0);
        Assert.Equal(afterFetch ? 1 : 0, server.Requests.Count);
    }

    [Fact]
    public async Task An_exception_from_the_applications_log_reaches_the_script_and_lines_keep_their_order()
    {
        var log = new StackHungryLog { FailOn = "bad" };
        JsRunResult r = await new JsSandbox().RunSnippetAsync("ctx.log('a'); let m; try { ctx.log('bad'); } catch (e) { m = e.message; } ctx.log('b'); return m;", null, Js.Context(log: log), Js.All);
        Assert.Equal("\"ctx.log: the host could not do that\"", r.Value!.ToJsonString());
        Assert.Equal(["a", "b"], log.Seen);
    }

    // A result or an error the caller can handle; which of the two depends on the depth the engine allows.
    private static async Task Ends(string code, ToolContext context, JsSandboxOptions options)
    {
        try
        {
            await new JsSandbox(options).RunSnippetAsync(code, null, context, Js.All, "snippet.js");
        }
        catch (JsSandboxException e)
        {
            Assert.True(e.Kind == JsSandboxFailure.Script, e.Message);
            Assert.Contains("RangeError", e.Message, StringComparison.Ordinal);
        }

        Assert.Equal("2", (await Js.Run("return 1 + 1;")).Value!.ToJsonString());
    }

    private sealed class StackHungryLog : IToolLog
    {
        public int Lines { get; private set; }

        public string? FailOn { get; init; }

        public List<string> Seen { get; } = [];

        public void Write(string toolCallId, ToolLogLevel level, string message)
        {
            UseStack();
            if (message == FailOn)
            {
                throw new InvalidOperationException("no");
            }

            Lines++;
            Seen.Add(message);
        }
    }

    private sealed class StackHungryTool : ITool
    {
        private int _calls;

        public int Calls => _calls;

        public ToolSpec Definition { get; } = new("hungry", "uses stack", new JsonObject { ["type"] = "object" });

        public ValueTask<ToolResult> InvokeAsync(JsonObject inputs, ToolContext context, CancellationToken cancellationToken)
        {
            UseStack();
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult(ToolResult.FromText("ok"));
        }
    }

    private sealed class StackHungrySecrets : ISecretStore
    {
        private int _calls;

        public int Calls => _calls;

        public ValueTask<Secret?> GetAsync(string ownerId, string name, CancellationToken cancellationToken = default)
        {
            UseStack();
            Interlocked.Increment(ref _calls);
            return ValueTask.FromResult<Secret?>(new Secret("value-of-it"));
        }
    }

    private sealed class StackHungryClock : TimeProvider
    {
        private int _reads;

        public int Reads => _reads;

        public override DateTimeOffset GetUtcNow()
        {
            UseStack();
            Interlocked.Increment(ref _reads);
            return base.GetUtcNow();
        }

        public override long GetTimestamp()
        {
            UseStack();
            return base.GetTimestamp();
        }
    }
}
