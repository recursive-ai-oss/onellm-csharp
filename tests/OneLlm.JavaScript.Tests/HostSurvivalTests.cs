using System.Diagnostics;
using System.Text.Json.Nodes;
using OneLlm.Tests.Support;
using OneLlm.Tools;

namespace OneLlm.JavaScript.Tests;

/// <summary>
/// Short scripts that, on OneEcma before 1.5.0, ended the whole process with a stack overflow, which .NET cannot catch, or kept a thread busy long
/// after the time limit. They run with the default options. A regression here does not fail one test: it ends the test process.
/// </summary>
[Collection("MemoryBombs")]
public class HostSurvivalTests
{
    // A prototype cycle overflowed a stack of any size; the others needed the smaller stack of a thread-pool or Windows thread.
    private const string ErrorCycle = "var a = new Error(), b = new Error(); Object.setPrototypeOf(a, b); Object.setPrototypeOf(b, a); a.x;";

    public static readonly (string Name, string Code)[] Crashers =
    [
        ("cycle-error", ErrorCycle),
        ("cycle-typed-array", "var a = new Uint8Array(1), b = new Uint8Array(1); Object.setPrototypeOf(a, b); Object.setPrototypeOf(b, a); a.x;"),
        ("error-message-chain", "var e = new Error('x'); for (var i = 0; i < 20000; i++) { var n = new Error(); n.message = e; e = n; } return String(e.stack).length;"),
        ("generator-self", "function* g() { g().next(); } g().next();"),
        ("generator-nested", "function* g(n) { if (n) yield* g(n - 1); else yield 1; } return g(500).next().value;"),
        ("iterator-helpers", "var it = [1].values(); for (var i = 0; i < 5000; i++) it = it.map(x => x); return it.next().value;"),
        ("instanceof-bound", "var f = function () {}; for (var i = 0; i < 5000; i++) f = f.bind(); return ({}) instanceof f;"),
        ("proto-chain-errors", "var o = {}; for (var i = 0; i < 20000; i++) o = Object.setPrototypeOf(new Error(), o); return typeof o.missing;"),
        ("proto-chain-typed-arrays", "var o = {}; for (var i = 0; i < 20000; i++) o = Object.setPrototypeOf(new Uint8Array(0), o); return typeof o.missing;"),
        ("destructuring", "var " + string.Concat(Enumerable.Repeat("{a:", 4000)) + "x" + new string('}', 4000) + " = {};"),
    ];

    public static IEnumerable<TheoryDataRow<string, bool>> CrasherNames() =>
        from c in Crashers
        from afterWait in new[] { false, true }
        select new TheoryDataRow<string, bool>(c.Name, afterWait);

    // Each of these may finish or fail, as long as the caller sees one or the other and can go on. A script starts on a thread of its own and,
    // after a wait, may go on on a thread-pool thread, so both are run.
    [Theory]
    [MemberData(nameof(CrasherNames))]
    public async Task A_script_that_ended_the_process_now_ends_in_a_result_or_an_error(string name, bool afterWait)
    {
        string code = Crashers.First(c => c.Name == name).Code;
        try
        {
            if (afterWait)
            {
                using var server = new StubServer(_ => new StubResponse(200, "go"));
                await Js.Run($"if ((await ctx.fetch('{server.BaseUri}')).text !== 'go') return; " + code, Capabilities.Network("127.0.0.1"));
            }
            else
            {
                await Js.Run(code);
            }
        }
        catch (JsSandboxException e)
        {
            Assert.NotEqual(JsSandboxFailure.Busy, e.Kind);
        }

        await StillWorks();
    }

    [Fact]
    public async Task A_prototype_cycle_is_a_script_error_with_its_position()
    {
        JsSandboxException e = await Assert.ThrowsAsync<JsSandboxException>(() => Js.Run(ErrorCycle));
        Assert.Equal(JsSandboxFailure.Script, e.Kind);
        Assert.Contains("Cyclic __proto__ value", e.Message, StringComparison.Ordinal);
        Assert.Equal(1, e.Line);
        await StillWorks();
    }

    // The engine stops these within milliseconds, so the reason must be the nesting, not the time limit.
    [Theory]
    [InlineData("generator-self")]
    [InlineData("generator-nested")]
    public async Task Nesting_too_deep_through_generators_is_reported_as_nesting(string name)
    {
        JsSandboxException e = await Assert.ThrowsAsync<JsSandboxException>(() => Js.Run(Crashers.First(c => c.Name == name).Code));
        Assert.Equal(JsSandboxFailure.Script, e.Kind);
        Assert.StartsWith("The script nested too many calls through built-in functions (callbacks, getters, generators or proxies).", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("seconds", e.Message, StringComparison.Ordinal);
        await StillWorks();
    }

    [Fact]
    public async Task The_run_javascript_tool_gives_the_model_an_error_result()
    {
        ToolResult r = await ToolInvoker.InvokeAsync(JsTools.RunJavaScript(), new JsonObject { ["code"] = ErrorCycle }, Js.Context(), CancellationToken.None);
        Assert.True(r.IsError);
        Assert.Contains("Cyclic __proto__ value", Js.Text(r), StringComparison.Ordinal);
        await StillWorks();
    }

    [Fact]
    public async Task A_tool_file_that_does_it_while_loading_is_a_bad_definition()
    {
        using var dir = new Scratch();
        string file = Path.Combine(dir.Root, "bad.js");
        File.WriteAllText(file, "export const tool = { description: 'x' };\nexport function invoke() {}\n" + ErrorCycle);
        BadDefinitionException e = Assert.Throws<BadDefinitionException>(() => JsTools.Load(file));
        Assert.Contains("Cyclic __proto__ value", e.Message, StringComparison.Ordinal);
        await StillWorks();
    }

    // Each call costs next to no fuel, so only the clock can stop the loop. The caller always got its answer in time, because the host stops waiting;
    // what went on for minutes was the engine's thread, which kept a core and one of the limiter's slots.
    [Fact]
    public async Task A_loop_of_slow_built_ins_stops_at_the_time_limit_and_frees_its_thread()
    {
        long start = Stopwatch.GetTimestamp();
        JsSandboxException e = await Assert.ThrowsAsync<JsSandboxException>(() => Js.Run("var a = new Array(300000).fill(0); for (;;) Reflect.ownKeys(a);"));
        Assert.Equal(JsSandboxFailure.Time, e.Kind);
        while (JsSandbox.AbandonedRunsStillRunning > 0 && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(50);
        }

        Assert.Equal(0, JsSandbox.AbandonedRunsStillRunning);
    }

    private static async Task StillWorks() => Assert.Equal("2", (await Js.Run("return 1 + 1;")).Value!.ToJsonString());
}
