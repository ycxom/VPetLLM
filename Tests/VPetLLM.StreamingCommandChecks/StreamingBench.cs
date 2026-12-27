using System.Diagnostics;
using System.Runtime.CompilerServices;
using VPetLLM.Handlers.Core;

internal static class StreamingBench
{
    public static async Task RunAsync()
    {
        var host = (VPetLLM.VPetLLM)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.VPetLLM));
        host.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
        Console.WriteLine("AddChunk only, median of 7 runs, allocations on the feeding thread");
        foreach (var (length, chunkSize, tagged) in new[]
        {
            (256, 1, true), (4096, 1, true), (4096, 8, true), (4096, 1, false)
        })
        {
            var body = new string('语', length);
            var text = tagged ? $"<|say_begin|>\"{body}\", happy<|say_end|>" : body;
            var chunks = Enumerable.Range(0, (text.Length + chunkSize - 1) / chunkSize)
                .Select(i => text.Substring(i * chunkSize, Math.Min(chunkSize, text.Length - i * chunkSize)))
                .ToArray();
            var elapsed = new double[7];
            var allocated = new long[7];
            for (int run = -2; run < elapsed.Length; run++)
            {
                int count = 0;
                string? command = null;
                await using var parser = new StreamingCommandProcessor(value =>
                {
                    count++;
                    command = value;
                    return Task.CompletedTask;
                }, host);
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                foreach (string chunk in chunks) parser.AddChunk(chunk);
                double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                await parser.CompleteAsync().WaitAsync(TimeSpan.FromSeconds(5));
                if (parser.GetFullText() != text || count != (tagged ? 1 : 0) || (tagged && command != text))
                    throw new Exception("Incorrect command output in benchmark");
                if (run < 0) continue;
                elapsed[run] = us;
                allocated[run] = bytes;
            }
            Array.Sort(elapsed);
            Array.Sort(allocated);
            Console.WriteLine($"{(tagged ? "say" : "plain")} body={length} chunk={chunkSize}  {elapsed[3]:F1} us  {allocated[3]} B");
        }
    }
}
