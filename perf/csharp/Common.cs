// Copyright (c) ZeroC, Inc.

using System.Diagnostics;
using System.Globalization;

namespace Perf;

internal sealed class Options
{
    internal string Host = "127.0.0.1";
    internal int Port;
    internal bool Tls;
    internal string Certs = "certs";
    internal int Payload;
    internal int Threads = 1;
    internal int Connections = 1;
    internal double Seconds = 1;
    internal double Warmup = 0.3;

    internal Options(string[] args)
    {
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i])
            {
                case "--host": Host = value; break;
                case "--port": Port = int.Parse(value); break;
                case "--tls": Tls = value != "0"; break;
                case "--certs": Certs = value; break;
                case "--payload": Payload = int.Parse(value); break;
                case "--threads": Threads = int.Parse(value); break;
                case "--connections": Connections = int.Parse(value); break;
                case "--seconds": Seconds = double.Parse(value, CultureInfo.InvariantCulture); break;
                case "--warmup": Warmup = double.Parse(value, CultureInfo.InvariantCulture); break;
                default: throw new ArgumentException($"unknown option {args[i]}");
            }
        }
    }
}

internal static class Client
{
    /// <summary>Closed loop: each of o.Threads concurrent loops issues its next call when the previous one returns.
    /// </summary>
    internal static async Task RunAsync(Options o, Func<int, Task> call)
    {
        using var ready = new CountdownEvent(o.Threads);
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long stop = 0;
        var samples = new List<float>[o.Threads];
        var loops = new Task[o.Threads];
        for (int i = 0; i < o.Threads; ++i)
        {
            int t = i;
            loops[t] = Task.Run(() => Loop(t));
        }
        ready.Wait();
        Console.WriteLine("START");
        long start = Stopwatch.GetTimestamp();
        stop = start + (long)(o.Seconds * Stopwatch.Frequency);
        go.SetResult();
        await Task.WhenAll(loops);
        double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Console.WriteLine("END");

        float[] all = [.. samples.SelectMany(s => s)];
        Array.Sort(all);
        float Percentile(double p) => all[Math.Min(all.Length - 1, (int)(p * all.Length))];
        Console.WriteLine(
            $"{{\"calls\":{all.Length},\"elapsed_s\":{elapsed:F6},\"p50_us\":{Percentile(0.5):F2},\"p99_us\":{Percentile(0.99):F2}}}");

        async Task Loop(int t)
        {
            long warmupEnd = Stopwatch.GetTimestamp() + (long)(o.Warmup * Stopwatch.Frequency);
            do
            {
                await call(t);
            }
            while (Stopwatch.GetTimestamp() < warmupEnd);
            var mine = new List<float>(1 << 16);
            samples[t] = mine;
            ready.Signal();
            await go.Task;
            long begin = Stopwatch.GetTimestamp();
            do
            {
                await call(t);
                long end = Stopwatch.GetTimestamp();
                mine.Add((float)Stopwatch.GetElapsedTime(begin, end).TotalMicroseconds);
                begin = end;
            }
            while (begin < stop);
        }
    }
}
