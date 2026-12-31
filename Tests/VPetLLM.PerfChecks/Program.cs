namespace VPetLLM.PerfChecks;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--bench-chat"])
            return ChatBench.Run();
        if (args is ["--bench-reply"])
            return ChatBench.CompleteReply();
        if (args is ["--bench-dispatch"])
            return ChatBench.Dispatch();
        if (args is ["--bench-loopback"])
            return ChatBench.Loopback();
        if (args is ["--bench-matched"])
            return ChatBench.Loopback(matched: true) | ChatBench.Loopback(streaming: true, matched: true);
        if (args is ["--bench-http"])
            return ChatBench.Loopback(transportOnly: true);
        if (args is ["--bench-stream"])
            return ChatBench.Loopback(streaming: true);
        if (args is ["--bench-shop"])
            return ShopChecks.Run();
        if (args is ["--purchase", var promptPath])
            return PurchaseChecks.Run(promptPath);
        if (args is ["--bench-log"])
#if WINDOWS
            return LogChecks.Run();
#else
            throw new PlatformNotSupportedException("The dispatcher log benchmark requires the WPF build. For Avalonia use Compare.ps1 -MatchedOnly.");
#endif
        if (args is ["--idle"])
            return IdleChecks.Run();
#if !WINDOWS
        if (args is ["--quota-ui"])
            return QuotaWindowChecks.Run();
#endif
        if (args is ["--protocols"])
            return ProtocolChecks.RunAsync().GetAwaiter().GetResult();
        if (args.Length == 2 && args[0] == "--bench")
            return Bench.Run(args[1]);
        if (args.Length == 2 && args[0] == "--bench-settings")
            return SettingsBench.Run(args[1]);
        if (args.Length == 3 && args[0] == "--golden")
            return Golden.Run(args[1], args[2]);
        if (args.Length == 2 && args[0] == "--diff")
            return Differential.Run(args[1]) | FanOutChecks.Run();

        return Differential.Run(null) | FanOutChecks.Run();
    }
}
