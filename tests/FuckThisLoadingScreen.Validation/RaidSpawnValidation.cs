using System;
using System.Reflection;
using FuckThisLoadingScreen;
using HarmonyLib;

internal static class RaidSpawnValidation
{
    private const long Native = 80000, Cap = 20000;

    internal static void Run(Action<bool, string> check)
    {
        JobBudget(check);
        DebugDataPrefix(check);
        WindowLog(check);
    }

    private static void WindowLog(Action<bool, string> check)
    {
        var log = new SchedulerWindowLog();
        string summary = null;
        for (int i = 0; i < 60; i++)
            check(log.Frame(0.001f, 10f, false) == null, "Quiet frames build the baseline without output");
        for (int i = 0; i < 20 && summary == null; i++)
            summary = log.Frame(4f, 20f, true);
        for (int i = 0; i < SchedulerWindowLog.QuietFrames && summary == null; i++)
            summary = log.Frame(0.001f, 10f, true);
        check(summary != null && summary.Contains("cap on, 20 frames (0.4 s), 20 busy") && summary.Contains("avg 4.00 p95 4.00 max 4.00") &&
            summary.Contains("frame ms avg 20.0 p95 20.0, 10.0 before"), "A busy window is summarised once, trailing quiet frames excluded: " + summary);
        summary = null;
        for (int i = 0; i < 5; i++)
            summary = summary ?? log.Frame(4f, 20f, false);
        for (int i = 0; i < SchedulerWindowLog.QuietFrames; i++)
            summary = summary ?? log.Frame(0.001f, 10f, false);
        check(summary == null, "A window with fewer busy frames than the minimum is not logged");
        for (int i = 0; i < 12; i++)
            log.Frame(2f, 15f, i % 2 == 0);
        for (int i = 0; i < SchedulerWindowLog.QuietFrames && summary == null; i++)
            summary = log.Frame(0.001f, 10f, false);
        check(summary != null && summary.Contains("cap mixed"), "A window spanning a cap toggle reports mixed");
    }

    private static void JobBudget(Action<bool, string> check)
    {
        long ticks = Native;
        bool ready = true;
        int writes = 0;
        var budget = new RaidJobBudget(() => ready, () => ticks, value => { ticks = value; writes++; });
        check(RaidJobBudget.TicksForBudget(1f) == 20000, "A 1 ms loop budget is 2 ms of scheduler FrameTicks");

        budget.Pump(false, Cap);
        check(ticks == Native && writes == 0 && !budget.Applied, "Outside a raid the scheduler budget stays native");
        budget.Pump(true, Cap);
        check(ticks == Cap && budget.Applied && budget.NativeTicks == Native, "In raid the cap replaces the native budget");
        budget.Pump(true, Cap);
        check(writes == 1, "A held cap is not rewritten every frame");
        budget.Pump(true, 10000);
        check(ticks == 10000 && budget.NativeTicks == Native, "A changed budget setting applies without losing the native value");
        budget.Pump(false, 10000);
        check(ticks == Native && !budget.Applied, "Leaving the raid restores the native budget");

        budget.Pump(true, Cap);
        ticks = 160000; // EFT's SetTargetFrameRate after the player lowers the frame limit.
        budget.Pump(true, Cap);
        check(ticks == Cap && budget.NativeTicks == 160000, "A native rewrite during the raid becomes the value to restore");
        budget.Pump(true, 200000);
        check(ticks == 160000 && !budget.Applied, "A cap above the native budget restores native and holds nothing");
        budget.Pump(true, Cap);
        ticks = 12345; // Written by someone else while capped, below the cap.
        budget.Pump(true, Cap);
        check(ticks == 12345 && !budget.Applied, "A foreign value below the cap is left alone");

        ticks = Native;
        budget.Pump(true, Cap);
        ticks = 55555;
        budget.Restore();
        check(ticks == 55555 && !budget.Applied, "Restore never overwrites a value it did not write");
        ticks = Native;
        budget.Pump(true, Cap);
        ready = false;
        budget.Pump(true, Cap);
        check(!budget.Applied, "A missing scheduler drops the held cap");
        budget.Restore();
        check(ticks == Cap, "Restore without a scheduler writes nothing");
    }

    private static void DebugDataPrefix(Action<bool, string> check)
    {
        int probes = 0;
        bool present = false, enabled = true;
        try
        {
            BotDebugDataCache.Reset();
            BotDebugDataCache.Exists = path => { probes++; check(path == BotDebugDataCache.FileName, "Cache probes the native relative path"); return present; };
            check(BotDebugDataCache.LoadPrefix(true), "Without the setting the native Load runs");
            BotDebugDataCache.Enabled = () => enabled;
            check(!BotDebugDataCache.LoadPrefix(true) && !BotDebugDataCache.LoadPrefix(true) && probes == 1, "An absent file is probed once and Load is skipped after that");
            check(!BotDebugDataCache.LoadPrefix(false), "An earlier skipping prefix stays skipped");
            enabled = false;
            check(BotDebugDataCache.LoadPrefix(true) && probes == 1, "Turning the setting off restores the native per-call Load");
            BotDebugDataCache.Reset();
            BotDebugDataCache.Exists = path => { probes++; return present; };
            BotDebugDataCache.Enabled = () => true;
            present = true;
            check(BotDebugDataCache.LoadPrefix(true) && BotDebugDataCache.LoadPrefix(true) && probes == 2, "A present file always loads natively");
        }
        finally { BotDebugDataCache.Reset(); }
    }

    internal static void Installed(Action<bool, string> check, Func<string, Type> find)
    {
        Guid module = find("EFT.TarkovApplication").Module.ModuleVersionId;
        RaidJobBudget budget = RaidJobBudget.Bind(find, module);
        check(budget.InRaid != null && !budget.InRaid(), "Installed scheduler and raid state bind; no raid runs in the fixture");
        try { RaidJobBudget.Bind(find, Guid.Empty); check(false, "Wrong scheduler module must fail"); }
        catch (NotSupportedException) { }

        var harmony = new Harmony("ftls.botdebugdata.installed");
        int probes = 0;
        try
        {
            BotDebugDataCache.Install(harmony, find, module);
            BotDebugDataCache.Exists = path => { probes++; return false; };
            BotDebugDataCache.Enabled = () => true;
            MethodInfo load = AccessTools.DeclaredMethod(find("DebugBotData"), "Load", Type.EmptyTypes);
            check(load.Invoke(null, null) == null && load.Invoke(null, null) == null && probes == 1,
                "Installed DebugBotData.Load returns the native null for an absent file and probes once");
        }
        finally
        {
            harmony.UnpatchSelf();
            BotDebugDataCache.Reset();
        }
    }
}
