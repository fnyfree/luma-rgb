global using Luma.Core;
global using Luma.Core.Hardware;
global using static Luma.Tests.Check;
using System.Diagnostics;

namespace Luma.Tests;

internal static class Program
{
    private static async Task<int> Main()
    {
        var cases = new List<(string Name, Func<Task> Body)>();
        void Add(string name, Action run) => cases.Add((name, () => { run(); return Task.CompletedTask; }));
        void AddAsync(string name, Func<Task> run) => cases.Add((name, run));
        Colors.Register(Add);
        Schedules.Register(Add);
        Files.Register(Add);
        Hardware.Register(Add, AddAsync);
        OpenRgbChecks.Register(Add, AddAsync);
        Add("Every motherboard index entry matches its transport, USB ID, SDK zone layout and modes", BoardIndex.Verify);
        Add("Published direct USB lists exactly match the product filters for each vendor", UsbIndex.Verify);
        EneChecks.Register(Add);
        TrccChecks.Register(Add);
        Worker.Register(AddAsync);

        int failed = 0;
        var time = Stopwatch.StartNew();
        foreach (var test in cases)
        {
            try
            {
                await test.Body().WaitAsync(TimeSpan.FromSeconds(15));
                Console.WriteLine($"PASS  {test.Name}");
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"FAIL  {test.Name}: {e}");
                failed++;
            }
        }
        Console.WriteLine($"{cases.Count - failed}/{cases.Count} passed in {time.ElapsedMilliseconds} ms.");
        return failed == 0 ? 0 : 1;
    }
}

internal static class Check
{
    internal static void True(bool value, string? message = null,
        [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(value))] string? expression = null)
    {
        if (!value) throw new InvalidOperationException(message ?? expression);
    }

    internal static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected [{expected}], got [{actual}].");
    }

    internal static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    internal static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
