using System.Runtime.ExceptionServices;

namespace OneLlm.JavaScript;

/// <summary>
/// A thread of its own for the host's side of one run. A script can be close to the end of its stack when it calls a host function, and .NET cannot
/// catch a stack overflow, so the application's code (its log, tools, secret store, file and network rules) must not run on top of the script's
/// frames. The script's thread waits for each call, so order, results and exceptions are what a direct call gives. The thread starts at the first call.
/// </summary>
/// <remarks>One call at a time: the engine runs a script on one thread at a time, and only that thread calls.</remarks>
internal sealed class HostThread : IDisposable
{
    private readonly SemaphoreSlim _go = new(0);
    private readonly SemaphoreSlim _done = new(0);
    private Thread? _thread;
    private Action? _work;

    /// <summary>Runs <paramref name="work"/> on the host thread and returns its result. For async work the result is the task, as soon as the work first waits; it goes on on the thread pool.</summary>
    public T Call<T>(Func<T> work)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        ExecutionContext? flow = ExecutionContext.Capture();
        void Guarded()
        {
            try
            {
                result = work();
            }
            catch (Exception e)
            {
                error = ExceptionDispatchInfo.Capture(e);
            }
        }

        _work = flow is null ? Guarded : () => ExecutionContext.Run(flow, static run => ((Action)run!)(), (Action)Guarded);
        if (_thread is null)
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "OneLlm script host calls" };
            _thread.UnsafeStart();
        }

        _go.Release();
        _done.Wait();
        error?.Throw();
        return result;
    }

    public void Call(Action work) => Call<object?>(() =>
    {
        work();
        return null;
    });

    private void Loop()
    {
        while (true)
        {
            _go.Wait();
            if (_work is not { } work)
            {
                return;
            }

            _work = null;
            work();
            _done.Release();
        }
    }

    /// <summary>Ends the thread. Call once the engine's thread has ended, so no call is under way.</summary>
    public void Dispose()
    {
        // Without work the loop ends. The semaphores hold no system handles, so they need no disposal of their own.
        _go.Release();
    }
}
