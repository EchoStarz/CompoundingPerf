using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Servers;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S8 — removes the forced full GC from flea-offer expiry.
///
/// <para>Vanilla 4.1.6's private <c>RagfairServer.ProcessExpiredFleaOffers</c> still ends
/// with <c>GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true,
/// compacting: true)</c>: a forced, blocking, compacting full collection that runs every
/// time enough offers have expired, for the life of the server. On large heaps that is a
/// recurring multi-hundred-millisecond stall for every connected player.</para>
///
/// <para>The 4.0 build re-implemented the whole expiry sequence in a DI subclass. 4.1
/// sealed <c>RagfairServer</c>, so this is now a transpiler that swaps that single
/// <c>GC.Collect</c> call for <see cref="MaybeCollect"/>. Everything else in the method
/// stays vanilla's own IL, and with the flag off the original collect still runs.</para>
/// </summary>
public static class CalmRagfair
{
    public static volatile bool IsEnabled;

    /// <summary>Number of call sites the transpiler rewrote (expected: 1).</summary>
    public static int ReplacedCallSites { get; private set; }

    private static readonly MethodInfo GcCollect = AccessTools.Method(typeof(GC), nameof(GC.Collect),
        [typeof(int), typeof(GCCollectionMode), typeof(bool), typeof(bool)]);

    private static readonly MethodInfo Replacement = AccessTools.Method(typeof(CalmRagfair), nameof(MaybeCollect));

    public static MethodBase? TargetMethod() =>
        AccessTools.Method(typeof(RagfairServer), "ProcessExpiredFleaOffers");

    public static void Apply(RagfairCalmUpdatesOptions options, Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        if (!options.Enabled)
        {
            logger.Info("[CompoundingPerf/S8] calm ragfair updates disabled in config");
            return;
        }

        var target = TargetMethod();
        if (target is null)
        {
            logger.Warning("[CompoundingPerf/S8] RagfairServer.ProcessExpiredFleaOffers not found — calm ragfair updates NOT applied");
            return;
        }

        harmony.Patch(target, transpiler: new HarmonyMethod(typeof(CalmRagfair), nameof(Transpiler)));
        if (ReplacedCallSites != 1)
        {
            logger.Warning($"[CompoundingPerf/S8] expected 1 forced GC.Collect in ProcessExpiredFleaOffers, found {ReplacedCallSites} — vanilla changed; feature inert");
            return;
        }

        IsEnabled = true;
        logger.Success("[CompoundingPerf/S8] calm ragfair updates ACTIVE — offer expiry runs without vanilla's forced blocking GC");
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var count = 0;
        foreach (var ins in instructions)
        {
            if (ins.Calls(GcCollect))
            {
                // Same signature, same stack shape — labels/blocks on the instruction are kept.
                ins.opcode = OpCodes.Call;
                ins.operand = Replacement;
                count++;
            }
            yield return ins;
        }
        ReplacedCallSites = count;
    }

    /// <summary>Drop-in for vanilla's <c>GC.Collect(int, GCCollectionMode, bool, bool)</c>.</summary>
    public static void MaybeCollect(int generation, GCCollectionMode mode, bool blocking, bool compacting)
    {
        if (!IsEnabled)
        {
            GC.Collect(generation, mode, blocking, compacting);
            return;
        }
        TelemetryHub.Increment("s8.ragfair.forced_gc_skipped");
    }
}
