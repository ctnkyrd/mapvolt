using System.Diagnostics;

namespace Mapvolt.Render.Tests;

/// <summary>
/// Runs work that might never end. A loop in Skia or in our code cannot be stopped from outside, and it fills native
/// memory faster than a test run ends, so this ends the whole process with a text.
/// </summary>
internal static class Guarded
{
    private const long MostMemory = 1L << 30;

    public static void Run(string name, Action action, int seconds = 20)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                error = e;
            }
        })
        {
            IsBackground = true,
        };
        var before = Environment.WorkingSet;
        var clock = Stopwatch.StartNew();
        thread.Start();
        while (!thread.Join(10))
        {
            var memory = Environment.WorkingSet - before;
            if (clock.Elapsed.TotalSeconds > seconds || memory > MostMemory)
            {
                Environment.FailFast(
                    $"'{name}' does not end: {clock.Elapsed.TotalSeconds:F1} s, {memory >> 20} MB more than before."
                );
            }
        }
        if (error is not null)
        {
            throw new InvalidOperationException(name, error);
        }
    }
}
