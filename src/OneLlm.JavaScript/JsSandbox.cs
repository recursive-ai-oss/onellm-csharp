using System.Text.Json;
using System.Text.Json.Nodes;
using OneLlm.Tools;
using OneLlm.Tools.Builtins;
using RecursiveAI.OneEcma;
using RecursiveAI.OneEcma.Diagnostics;
using RecursiveAI.OneEcma.Syntax;
using RecursiveAI.OneEcma.Text;

namespace OneLlm.JavaScript;

/// <summary>
/// Runs JavaScript on OneEcma under limits, with nothing reachable but <c>ctx</c> and <c>console</c>. One sandbox object holds only options and
/// may be shared; every run builds its own engine, so no state, global or promise survives from one call to the next.
/// </summary>
/// <remarks>
/// <para>What a script can do is exactly what the engine gives it (the ECMAScript built-ins) plus <c>ctx</c>:
/// <c>ctx.log</c>, <c>ctx.readFile</c> / <c>ctx.writeFile</c> (declared <c>fileRead</c> / <c>fileWrite</c> and granted by the host, symlinks resolved),
/// <c>ctx.fetch</c> (declared <c>network</c> and allowed by the egress policy, redirects re-checked) and <c>ctx.addCost</c>.
/// By default there is no <c>require</c>, <c>process</c>, <c>import</c> of other files, timers or environment.
/// Opting into <see cref="JsSandboxOptions.TrustedHost"/> bypasses grants and adds process execution, relative modules and registry calls; it is not a security sandbox.</para>
/// <para>Limits: steps, allocation volume, call depth, string length and wall-clock time, all from <see cref="JsSandboxOptions"/>.
/// The engine has no per-run cap on live memory; the allocation budget bounds bytes requested over the run, which stops allocation bombs
/// but is a looser bound than a resident-set limit.</para>
/// </remarks>
public sealed class JsSandbox
{
    /// <summary>Creates a sandbox.</summary>
    /// <param name="options">The limits and switches, or null for the defaults.</param>
    /// <param name="timeProvider">The clock used when a tool file is loaded and its top level runs. Runs use the clock of the <see cref="ToolContext"/> they are given. Default: the system clock.</param>
    public JsSandbox(JsSandboxOptions? options = null, TimeProvider? timeProvider = null)
    {
        Options = options ?? new JsSandboxOptions();
        _loadClock = timeProvider ?? TimeProvider.System;
    }

    private readonly TimeProvider _loadClock;

    /// <summary>The limits and switches every run uses.</summary>
    public JsSandboxOptions Options { get; }

    /// <summary>
    /// Runs a snippet as the body of an async function: <c>await</c> and <c>return</c> work at the top level, declarations vanish with the call,
    /// and <c>input</c> and <c>ctx</c> are in scope.
    /// </summary>
    /// <param name="code">The JavaScript source.</param>
    /// <param name="input">A JSON value made available as <c>input</c>; null leaves <c>input</c> undefined.</param>
    /// <param name="context">The call's context: its grants, clock, log and cost sink.</param>
    /// <param name="allowed">The capabilities the snippet may use. The host's grants in <paramref name="context"/> still apply on top.</param>
    /// <param name="fileName">The name used in reports, for example <c>snippet.js</c>.</param>
    /// <param name="cancellationToken">Cancels the run; the engine stops at its next step.</param>
    /// <returns>What the snippet returned and printed.</returns>
    /// <exception cref="JsSandboxException">The code did not parse, threw, or hit a limit.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public Task<JsRunResult> RunSnippetAsync(string code, JsonNode? input, ToolContext context, ToolCapability allowed, string fileName = "snippet.js", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(context);
        return RunAsync(
            null,
            fileName,
            input,
            hasInput: true,
            context,
            allowed,
            null,
            async (engine, token) =>
            {
                JsValue promise = engine.EvaluateAsyncBody(code, fileName, token);
                return await engine.AwaitAsync(promise, token);
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs a module's top level once and reads what it exports: which of <paramref name="functions"/> are functions, and the value of the
    /// export called <paramref name="dataExport"/> as JSON (null when absent). Used when a tool, hook or decider file is loaded.
    /// </summary>
    internal (JsonNode? Data, HashSet<string> Functions) Inspect(string source, string fileName, string? dataExport, params string[] functions) =>
        InspectOwned(source, fileName, null, dataExport, functions);

    /// <summary>As above, owned by <paramref name="owner"/> (whoever asked for the load) for the limiter: a load takes a general slot like a run.</summary>
    internal (JsonNode? Data, HashSet<string> Functions) InspectOwned(string source, string fileName, string? owner, string? dataExport, params string[] functions)
    {
        JsRunLimiter.Lease lease = (Options.Limiter ?? JsRunLimiter.Shared).EnterAsync(_loadClock, "load:" + (owner ?? fileName), null, RunClass.Load, CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            return InspectLeased(source, fileName, dataExport, functions, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private (JsonNode? Data, HashSet<string> Functions) InspectLeased(string source, string fileName, string? dataExport, string[] functions, JsRunLimiter.Lease lease)
    {
        // Loading runs the file's top level, which is script too: it gets the same guard as a run (time limit, fuel and memory limits, and the host
        // giving up on it when it does not stop), so a file with an infinite loop cannot hang the loader.
        TimeSpan time = Options.TimeLimit;
        var scope = new RunScope(Options, lease);
        // A script spins on the thread that runs it, so it gets a thread of its own: on the thread pool, a handful of busy scripts would hold every pool
        // thread (the pool adds one every half second or so) and starve the host's other work, including the hooks and deciders the limiter keeps slots for.
        Task<(JsonNode?, HashSet<string>)> work = Task.Factory.StartNew(() => InspectCore(source, fileName, dataExport, functions, time, scope), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        bool done;
        try
        {
            done = work.Wait(time + AbandonGrace);
        }
        catch (AggregateException e) when (e.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            throw;
        }

        if (!done)
        {
            scope.Close();
            Abandon(work);
            throw new JsSandboxException(JsSandboxFailure.Time, $"{fileName}: The file's top level ran out of time and did not stop when asked; the host stopped waiting for it.", fileName);
        }

        return work.Result;
    }

    private (JsonNode? Data, HashSet<string> Functions) InspectCore(string source, string fileName, string? dataExport, string[] functions, TimeSpan time, RunScope scope)
    {
        using var timeout = new CancellationTokenSource(time, _loadClock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, scope.Token);
        scope.RunToken = linked.Token;
        scope.CancelRun = linked.Cancel;
        var host = new SandboxHost(_loadClock, Options, new HostModule(fileName, source), new OutputBuffer(1024), scope);
        ScriptEngine engine = CreateEngine(host, null, null, time);
        try
        {
            JsValue ns = engine.EvaluateModule(fileName, linked.Token);
            JsRealm realm = engine.MainRealm;
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (string f in functions)
            {
                if (JsRealm.IsCallable(realm.Get(ns.AsObject!, f)))
                {
                    found.Add(f);
                }
            }

            if (dataExport is null)
            {
                return (null, found);
            }

            JsValue value = realm.Get(ns.AsObject!, dataExport);
            if (value.IsUndefined)
            {
                return (null, found);
            }

            JsValue stringify = realm.Get(realm.Get(realm.Global, "JSON").AsObject!, "stringify");
            string? json = JsonBridge.Stringify(realm, stringify, value);
            try
            {
                return (json is null ? null : JsonNode.Parse(json), found);
            }
            catch (JsonException)
            {
                throw new JsSandboxException(JsSandboxFailure.Result, $"{fileName}: the exported value is nested more than 64 levels deep.", fileName);
            }
        }
        catch (Exception e) when (e is JsException or JsLimitException or OperationCanceledException)
        {
            throw MapFailure(e, scope, fileName, CancellationToken.None);
        }
        finally
        {
            scope.Close();
            scope.ReleaseLease();
            scope.Dispose();
        }
    }

    /// <summary>Calls an exported function of a module with JSON arguments (and, when asked, <c>ctx</c> as the last one) and returns what it returned.</summary>
    internal Task<JsRunResult> CallAsync(string source, string fileName, string function, IReadOnlyList<JsonNode?> args, bool passCtx, ToolContext context, ToolCapability declared, TimeSpan? limit, CancellationToken cancellationToken, bool undefinedAsNull = false, RunClass runClass = RunClass.General) =>
        RunAsync(
            new HostModule(fileName, source),
            fileName,
            null,
            hasInput: false,
            context,
            declared,
            limit,
            async (engine, token) =>
            {
                JsRealm realm = engine.MainRealm;
                JsValue ns = engine.EvaluateModule(fileName, token);
                JsValue fn = realm.Get(ns.AsObject!, function);
                if (!JsRealm.IsCallable(fn))
                {
                    throw new BadDefinitionException($"the module does not export a function named '{function}'.", fileName);
                }

                var values = new List<JsValue>(args.Count + 1);
                foreach (JsonNode? a in args)
                {
                    values.Add(JsonBridge.ToJs(realm, a));
                }

                if (passCtx)
                {
                    values.Add(realm.Get(realm.Global, "ctx"));
                }

                JsValue result = engine.Call(fn, JsValue.Undefined, values.ToArray(), token);
                return await engine.AwaitAsync(result, token);
            },
            cancellationToken,
            undefinedAsNull,
            runClass);

    private ScriptEngine CreateEngine(SandboxHost host, HostEnv? env, JsonNode? input, TimeSpan limit, bool hasInput = false)
    {
        return new ScriptEngine(new ScriptEngineOptions
        {
            Host = host,
            Limits = new EngineLimits
            {
                Fuel = Options.Fuel,
                MaxAllocatedBytes = Options.MaxAllocatedBytes,
                WallClockMs = limit.TotalMilliseconds,
                MaxCallDepth = Options.MaxCallDepth,
                MaxStringLength = Options.MaxStringLength,
            },
            Configure = engine => env?.Install(engine, input, hasInput),
            // Failed runs are explained by replaying them with tracing (value origins, "did you mean"). OneEcma 1.1.0 gives that replay a
            // deterministic work budget, so a hostile script cannot turn its own failure into unbounded work; before 1.1.0 this had to be off.
            ExplainErrors = true,
        });
    }

    // How long past the time limit the host waits for the engine to stop by itself (which gives the richer report) before it gives up on it.
    private static readonly TimeSpan AbandonGrace = TimeSpan.FromMilliseconds(250);

    private static long s_abandoned;
    private static int s_abandonedRunning;

    /// <summary>
    /// How many runs, in this process, the host stopped waiting for because the engine did not return when the time limit passed (or the caller
    /// cancelled). Counts since process start.
    /// </summary>
    /// <remarks>
    /// The engine checks the clock between steps. One very long built-in operation (for example multiplying two huge BigInts) is a single step, so
    /// the engine cannot stop it. The caller gets its <see cref="JsSandboxFailure.Time"/> failure at once and the engine's result, if it ever
    /// arrives, is discarded, but the thread keeps using a CPU core until OneEcma interrupts the operation. A rising count means scripts are
    /// doing that: lower <see cref="JsSandboxOptions.TimeLimit"/> does not help, only refusing the script does.
    /// </remarks>
    public static long AbandonedRuns => Interlocked.Read(ref s_abandoned);

    /// <summary>How many of the abandoned runs (<see cref="AbandonedRuns"/>) are still executing on a thread right now.</summary>
    public static int AbandonedRunsStillRunning => Volatile.Read(ref s_abandonedRunning);

    // The engine computes on the thread that calls it, so the run starts on the thread pool: a caller that awaits a script (a tool in a parallel
    // batch, a caller that cancels) is never blocked by it. The host also races the run against the time limit and the caller's token, so a
    // script that never reaches a step boundary cannot hold the caller either.
    private async Task<JsRunResult> RunAsync(
        HostModule? module,
        string fileName,
        JsonNode? input,
        bool hasInput,
        ToolContext context,
        ToolCapability declared,
        TimeSpan? limit,
        Func<ScriptEngine, CancellationToken, Task<JsValue>> body,
        CancellationToken cancellationToken,
        bool undefinedAsNull = false,
        RunClass runClass = RunClass.General)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan time = EffectiveTime(limit);

        // Bound the runs together: a free slot within the limiter's wait, or a Busy failure.
        JsRunLimiter.Lease lease = await (Options.Limiter ?? JsRunLimiter.Shared).EnterAsync(context.TimeProvider, context.InstanceId, context.CallerInstanceId, runClass, cancellationToken).ConfigureAwait(false);
        var scope = new RunScope(Options, lease);
        Task<JsRunResult> core;
        try
        {
            // Dedicated thread for the synchronous part (everything until the script first waits), for the reason given at Inspect.
            core = Task.Factory.StartNew(() => RunCoreAsync(module, fileName, input, hasInput, context, declared, limit, body, undefinedAsNull, scope, cancellationToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        }
        catch
        {
            scope.Close();
            lease.Dispose();
            throw;
        }

        // Whatever way the run ends for the caller (a result, a failure, cancellation, or the host giving up), it is closed before the caller sees it,
        // so nothing the script still has pending can act for it afterwards.
        try
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task deadline = Task.Delay(time + AbandonGrace, context.TimeProvider, raceCts.Token);
            if (await Task.WhenAny(core, deadline).ConfigureAwait(false) == core)
            {
                await raceCts.CancelAsync().ConfigureAwait(false);
                return await core.ConfigureAwait(false);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                // The engine sees the same token at its next step; give it a moment to stop by itself before it is written off.
                if (await Task.WhenAny(core, Task.Delay(AbandonGrace, context.TimeProvider)).ConfigureAwait(false) == core)
                {
                    return await core.ConfigureAwait(false);
                }

                scope.Close();
                Abandon(core);
                throw new OperationCanceledException(cancellationToken);
            }

            scope.Close();
            Abandon(core);
            throw new JsSandboxException(JsSandboxFailure.Time, $"{fileName}: The script ran out of time and did not stop when asked; the host stopped waiting for it.", fileName);
        }
        finally
        {
            scope.Close();
        }
    }

    private static void Abandon(Task core)
    {
        Interlocked.Increment(ref s_abandoned);
        Interlocked.Increment(ref s_abandonedRunning);
        // Whatever the engine eventually returns or throws is discarded; reading Exception keeps it from surfacing as unobserved.
        _ = core.ContinueWith(
            static t =>
            {
                _ = t.Exception;
                Interlocked.Decrement(ref s_abandonedRunning);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Turns TypeScript into the JavaScript the engine runs by erasing types in place (spaces, same lines and columns), so reports and errors point
    /// into the <c>.ts</c> file. Only erasable syntax is accepted.
    /// </summary>
    /// <exception cref="BadDefinitionException">The source uses syntax that cannot be erased (an enum, a namespace with values, a constructor parameter property,
    /// <c>import x = require</c>, an angle-bracket cast) or has a syntax error; the message names the construct and carries file, line and column.</exception>
    internal static string StripTypes(string source, string fileName)
    {
        TypeStripResult r = ScriptEngine.StripTypes(source, new TypeStripOptions { FileName = fileName, Module = true });
        if (r.Success)
        {
            return r.Code!;
        }

        Diagnostic d = r.Diagnostics.First(x => x.Severity == Severity.Error);
        LinePosition pos = d.Source.GetPosition(d.PrimarySpan.Start);
        throw new BadDefinitionException(d.Headline + (d.Help.Count > 0 ? " (" + d.Help[0] + ")" : ""), fileName, pos.Line, pos.Column);
    }

    private TimeSpan EffectiveTime(TimeSpan? limit) => limit is { } l && l < Options.TimeLimit ? l : Options.TimeLimit;

    private async Task<JsRunResult> RunCoreAsync(
        HostModule? module,
        string fileName,
        JsonNode? input,
        bool hasInput,
        ToolContext context,
        ToolCapability declared,
        TimeSpan? limit,
        Func<ScriptEngine, CancellationToken, Task<JsValue>> body,
        bool undefinedAsNull,
        RunScope scope,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunCoreInnerAsync(module, fileName, input, hasInput, context, declared, limit, body, undefinedAsNull, scope, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // The engine's thread is done: close the run (cancels a fetch the script left unawaited), give the slot back and release the source.
            scope.Close();
            scope.ReleaseLease();
            scope.Dispose();
        }
    }

    private async Task<JsRunResult> RunCoreInnerAsync(
        HostModule? module,
        string fileName,
        JsonNode? input,
        bool hasInput,
        ToolContext context,
        ToolCapability declared,
        TimeSpan? limit,
        Func<ScriptEngine, CancellationToken, Task<JsValue>> body,
        bool undefinedAsNull,
        RunScope scope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TimeSpan time = EffectiveTime(limit);

        // The time limit is the host's: it also stops a script that is waiting on ctx.fetch, which burns no engine steps.
        using var timeout = new CancellationTokenSource(time, context.TimeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token, scope.Token);
        var output = new OutputBuffer(Options.MaxOutputChars);
        var host = new SandboxHost(context.TimeProvider, Options, module, output, scope);
        scope.RunToken = linked.Token;
        scope.CancelRun = linked.Cancel;
        var env = new HostEnv(context, declared, Options, output, scope);
        ScriptEngine engine = CreateEngine(host, env, input, time, hasInput);
        JsRealm realm = engine.MainRealm;

        // Take the engine's own JSON.stringify before any script runs, so a script that replaces JSON cannot change how results are read.
        JsValue stringify = realm.Get(realm.Get(realm.Global, "JSON").AsObject!, "stringify");
        try
        {
            JsValue value = await body(engine, linked.Token);
            if (value.IsUndefined)
            {
                return new JsRunResult(null, false, env.Scrub(output.ToString()));
            }

            string? json = JsonBridge.Stringify(realm, stringify, value, undefinedAsNull ? JsonBridge.NullForUndefined(realm) : default);
            if (json is null)
            {
                return new JsRunResult(null, false, env.Scrub(output.ToString()));
            }

            if (json.Length > Options.MaxResultChars)
            {
                throw new JsSandboxException(JsSandboxFailure.Result, $"The result is {json.Length} characters of JSON; the limit is {Options.MaxResultChars}.", fileName);
            }

            JsonNode? parsed;
            try
            {
                parsed = env.ScrubNode(JsonNode.Parse(json));
            }
            catch (JsonException)
            {
                // System.Text.Json refuses nesting past 64 levels.
                throw new JsSandboxException(JsSandboxFailure.Result, $"{fileName}: the result is nested more than 64 levels deep.", fileName);
            }

            return new JsRunResult(parsed, true, env.Scrub(output.ToString()));
        }
        catch (Exception e) when (e is JsException or JsLimitException or OperationCanceledException)
        {
            JsSandboxException failure = MapFailure(e, scope, fileName, cancellationToken);
            throw env.NeedsRedaction ? new JsSandboxException(failure.Kind, env.Scrub(failure.Message), failure.File, failure.Line, failure.Column) : failure;
        }
        catch (InvalidOperationException e) when (e.Message.StartsWith("Internal engine error", StringComparison.Ordinal))
        {
            // The engine reports a host failure inside a run, such as running out of memory, this way.
            JsSandboxFailure kind = e.InnerException is OutOfMemoryException ? JsSandboxFailure.Memory : JsSandboxFailure.Script;
            throw new JsSandboxException(kind, $"{fileName}: the engine stopped the script ({(e.InnerException is OutOfMemoryException ? "out of memory" : "internal error")}).", fileName, 0, 0, e);
        }
    }

    // A failure the host caused (memory growth, the limiter's budget) is reported as such; anything else is the engine's.
    private JsSandboxException MapFailure(Exception e, RunScope scope, string fileName, CancellationToken caller)
    {
        if (!caller.IsCancellationRequested)
        {
            switch (scope.Tripped)
            {
                case TripReason.Memory:
                    return new JsSandboxException(JsSandboxFailure.Memory, $"{fileName}: The script made the host hold more than {Options.MaxHostAllocatedBytes} bytes of memory.", fileName, 0, 0, e);
                case TripReason.Budget:
                    return new JsSandboxException(JsSandboxFailure.Busy, $"{fileName}: The scripts running together hold more memory than the host allows; this one was stopped.", fileName, 0, 0, e);
            }
        }

        return Translate(e, fileName, caller);
    }

    private JsSandboxException Translate(Exception e, string fileName, CancellationToken caller)
    {
        // Callers cancel with OperationCanceledException; everything else becomes a positioned JsSandboxException.
        if (e is OperationCanceledException || (e is JsLimitException { Kind: LimitKind.Cancelled } && caller.IsCancellationRequested))
        {
            caller.ThrowIfCancellationRequested();
            return Failure(JsSandboxFailure.Time, null, "The script ran out of time.", fileName, e);
        }

        if (e is JsLimitException limit)
        {
            JsSandboxFailure kind = limit.Kind switch
            {
                LimitKind.Fuel => JsSandboxFailure.Fuel,
                LimitKind.Memory => JsSandboxFailure.Memory,
                LimitKind.NativeDepth => JsSandboxFailure.Script,
                _ => JsSandboxFailure.Time,
            };
            string what = limit.Kind switch
            {
                LimitKind.Fuel => $"The script used more than {Options.Fuel} steps.",
                LimitKind.Memory => $"The script allocated more than {Options.MaxAllocatedBytes} bytes.",
                LimitKind.NativeDepth => "The script nested too many calls through built-in functions (callbacks, getters, generators or proxies).",
                LimitKind.Cancelled => "The script ran out of time.",
                _ => $"The script ran longer than {Options.TimeLimit.TotalSeconds:0.###} seconds.",
            };
            return Failure(kind, limit.Report, what, fileName, e);
        }

        var js = (JsException)e;
        bool syntax = js.Report is { Kind: "SyntaxError" };
        return Failure(syntax ? JsSandboxFailure.Syntax : JsSandboxFailure.Script, js.Report, js.Message, fileName, e);
    }

    private static JsSandboxException Failure(JsSandboxFailure kind, Diagnostic? report, string fallback, string fileName, Exception inner)
    {
        if (report is null)
        {
            return new JsSandboxException(kind, $"{fileName}: {fallback}", fileName, 0, 0, inner);
        }

        LinePosition pos = report.Source.GetPosition(report.PrimarySpan.Start);
        string text = DiagnosticRenderer.Render(report, new RenderOptions { Compact = true }).TrimEnd();
        // Limits state the budget first, then the report of where the script was.
        string message = inner is JsLimitException ? $"{fallback}\n{text}" : text;
        return new JsSandboxException(kind, message, fileName, pos.Line, pos.Column, inner);
    }
}
