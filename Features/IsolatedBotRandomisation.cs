using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Helpers.Bot;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Utils.Cloners;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S12 — Harmony postfix on <c>BotHelper.GetBotRandomizationDetails</c> that returns a
/// defensive clone instead of vanilla's live reference into the shared <c>BotConfig</c>.
///
/// <para><b>The vanilla bug (still present in 4.1.6, source verified)</b>: on night
/// raids, <c>BotInventoryGenerator.GenerateAndAddEquipmentToBot</c> applies nighttime
/// equipment-mod modifiers by writing them back into the object
/// <c>GetBotRandomizationDetails</c> returned — which is the live config record shared
/// by every bot, every raid, for the server's lifetime. Three consequences:</para>
/// <list type="number">
///   <item><b>Compounding</b> — the modifier is ADDED once per generated bot
///     (<c>newWeight = modifier + currentValue</c>), so chances drift toward the 0/100
///     clamp bounds as the raid generates more bots.</item>
///   <item><b>Persistence</b> — the mutation is never reverted; one night raid leaves
///     the modifiers baked into config for every later raid, day or night, until
///     server restart.</item>
///   <item><b>Data race</b> — bots are generated in parallel, so those writes are
///     concurrent read-modify-writes on a plain <c>Dictionary</c>.</item>
/// </list>
///
/// <para><b>The fix</b>: every caller gets its own clone. The nighttime adjustment then
/// applies exactly once per bot to that bot's private copy — the evident intent of the
/// code — nothing persists across raids, and there is no shared object to race on.</para>
///
/// <para>4.0 did this with a DI subclass; in 4.1 the method is no longer virtual, so it
/// is a postfix. A postfix detours the method body itself, so every caller
/// (<c>BotInventoryGenerator</c>, <c>BotEquipmentModGenerator</c>,
/// <c>BotEquipmentFilterService</c>) is covered.</para>
/// </summary>
public static class IsolatedBotRandomisation
{
    /// <summary>Kill-switch. While false, vanilla behavior (shared reference) applies.</summary>
    public static volatile bool IsEnabled;

    private static ICloner? _cloner;

    public static void Apply(IsolatedBotRandomisationOptions options, ICloner cloner, Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        if (!options.Enabled)
        {
            logger.Info("[CompoundingPerf/S12] isolated bot randomisation disabled in config");
            return;
        }

        var target = AccessTools.Method(typeof(BotHelper), nameof(BotHelper.GetBotRandomizationDetails),
            [typeof(int), typeof(EquipmentFilters)]);
        if (target is null)
        {
            logger.Warning("[CompoundingPerf/S12] BotHelper.GetBotRandomizationDetails not found — isolated bot randomisation NOT applied");
            return;
        }

        _cloner = cloner;
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(IsolatedBotRandomisation), nameof(Postfix)));
        IsEnabled = true;
        logger.Success("[CompoundingPerf/S12] isolated bot randomisation ACTIVE — nighttime modifiers no longer compound, persist, or race on shared config");
    }

    public static void Postfix(ref RandomisationDetails? __result)
    {
        if (!IsEnabled || __result is null || _cloner is null)
        {
            return;
        }

        TelemetryHub.Increment("s12.randomisation.clones");
        __result = _cloner.Clone(__result);
    }
}
