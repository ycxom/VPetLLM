using System.Windows;
using System.Windows.Threading;
using VPetLLM.Utils.System;

namespace VPetLLM.PerfChecks;

internal static class LogChecks
{
    public static int Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var ui = app.Dispatcher;
        int posts = 0;
        ui.Hooks.OperationPosted += (_, args) =>
        {
            if (args.Operation.Priority != DispatcherPriority.ApplicationIdle) Interlocked.Increment(ref posts);
        };
        void Drain() => ui.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
        string[] Lines() => Logger.Logs.Select(line => line[(line.IndexOf("] ", StringComparison.Ordinal) + 2)..]).ToArray();

        try
        {
            Logger.Logs.CollectionChanged += (_, _) => ui.VerifyAccess();
            Logger.Log("before clear");
            Logger.Clear();
            Parallel.For(0, 4, worker =>
            {
                for (int i = 0; i < 128; i++) Logger.Log($"{worker}:{i}");
            });
            Drain();
            var lines = Lines();
            if (lines.Length != 512) throw new Exception("log count after concurrent writes");
            for (int worker = 0; worker < 4; worker++)
                if (!lines.Where(x => x.StartsWith($"{worker}:"))
                    .SequenceEqual(Enumerable.Range(0, 128).Select(i => $"{worker}:{i}")))
                    throw new Exception("log order changed");

            posts = 0;
            int Burst()
            {
                Logger.Clear();
                for (int i = 0; i < 512; i++) Logger.Log("UI batch " + i);
                Drain();
                if (Logger.Logs.Count != 512 || !Logger.Logs[^1].EndsWith("UI batch 511"))
                    throw new Exception("lost final log or missed clear");
                return Logger.Logs.Count;
            }
            Burst();
            Console.WriteLine($"UI dispatcher posts for clear + 512 logs: {posts}");
            ChatBench.Measure("UI log burst/512", 3, Burst);

            for (int i = 0; i < 5000; i++) Logger.Log(i.ToString());
            Drain();
            lines = Lines();
            if (lines.Length is < 950 or > 1000 ||
                !lines.SequenceEqual(Enumerable.Range(5000 - lines.Length, lines.Length).Select(i => i.ToString())))
                throw new Exception("log limit or retained tail");
            Logger.Clear();
            Drain();
            if (Logger.Logs.Count != 0) throw new Exception("pending clear lost");
            return 0;
        }
        finally { app.Shutdown(); }
    }
}
