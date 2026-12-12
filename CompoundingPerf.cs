using System.Reflection;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Utils.Cloners;
using CompoundingPerf.Features;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf;

/// <summary>SPT 4.1 mod metadata. No package.json — this record replaces it.</summary>
public record ModMetadata : IModMetadata
{
    public string ModGuid    { get; init; } = CompoundingPerfMod.ModGuid;
    public string Name       { get; init; } = "CompoundingPerf";
    public string Author     { get; init; } = "EchoStarz";
    public SemanticVersioning.Version Version    { get; init; } = new("1.4.0");
    public SemanticVersioning.Range   SptVersion { get; init; } = new("~4.1.6");
    public string License { get; init; } = "MIT";
    public bool   HasPrepatcher { get; init; } = false;

    public List<string>?                                   Contributors      { get; init; }
    public List<string>?                                   Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>?   ModDependencies   { get; init; }
    public string? Url         { get; init; }
    public bool?   IsBundleMod { get; init; }
}

/// <summary>
/// Server-side entry for CompoundingPerf. Reads <c>config.json</c> and installs the
/// individual features.
///
/// <para><b>SPT 4.1 architecture</b>: 4.1 removed <c>Injectable.TypeOverride</c> and
/// sealed most core services (SaveServer, RagfairServer, RandomUtil, the websocket
/// handler…), so the 4.0 DI-subclass approach no longer exists. Every feature is now a
/// small Harmony patch that defers to vanilla whenever its flag is off. Harmony detours
/// the method body itself, so internal non-virtual call sites are covered too — which
/// is what the 4.0 build needed extra "backstop" patches for.</para>
///
/// <para>Runs at <see cref="OnLoadOrder.Preload"/> so every patch is live before SPT
/// loads profiles, starts the save timer, or initialises the flea market. None of the
/// features touch the database, so they don't need to wait for it.</para>
/// </summary>
[Injectable(TypePriority = OnLoadOrder.Preload + 1)]
public class CompoundingPerfMod(
    ISptLogger<CompoundingPerfMod> logger,
    ModHelper                      modHelper,
    ICloner                        cloner) : IOnLoad
{
    public const string ModGuid = "com.echostarz.compoundingperf";

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        try
        {
            var modPath = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
            var config  = modHelper.GetJsonDataFromFile<CompoundingPerfConfig>(modPath, "config.json");

            TelemetryHub.TimingEnabled = config.Telemetry.TimingEnabled;

#if BENCH
            // Dev benchmark builds only: server-side GC/counter sampler. Runs on BOTH
            // sides of an A/B (it tags each line with masterEnabled), so start it
            // before the master-switch bail below.
            Features.BenchRecorder.Start(logger, config.MasterEnabled);
#endif

            // Master A/B switch: when off, install nothing — the server is pure vanilla.
            if (!config.MasterEnabled)
            {
                logger.Warning("[CompoundingPerf] MASTER SWITCH OFF — all optimizations disabled (benchmark baseline mode). Flip MasterEnabled to true to re-enable.");
                return Task.CompletedTask;
            }

            var harmony = new Harmony(ModGuid);
            var s = config.Server;

            // S1 + S11 share one SaveServer patch set (coalescing and dirty-skip both sit
            // in front of SaveProfileAsync). Install it if either is on.
            ProfileSaveDebouncer.Apply(s.ProfileSaveDebouncer, logger);
            ProfileDirtyTracker.Configure(s.SaveDirtyTracking, logger);
            if (s.ProfileSaveDebouncer.Enabled || s.SaveDirtyTracking.Enabled)
            {
                SaveServerPatches.Apply(harmony, logger);
            }

            // S2 + S11 request marking share the HttpRouter patch.
            ResponseCache.Configure(s.ResponseCache);
            if (s.ResponseCache.Enabled || s.SaveDirtyTracking.Enabled)
            {
                ResponseCachePatch.Apply(harmony, logger);
            }
            logger.Info(s.ResponseCache.Enabled
                ? $"[CompoundingPerf/S2] response cache ACTIVE — {ResponseCache.DefaultCacheablePaths.Count} default paths + {s.ResponseCache.AdditionalPaths.Count} additional (string responses only; SPT 4.1 streams the large static payloads itself)"
                : "[CompoundingPerf/S2] response cache disabled in config");

            CalmRagfair.Apply(s.RagfairCalmUpdates, harmony, logger);                // S8
            FastCompression.Apply(s.FastCompression, harmony, logger);               // S9
            ThreadSafeCaches.Apply(s.ThreadSafeCaches, harmony, logger);             // S10
            IsolatedBotRandomisation.Apply(s.IsolatedBotRandomisation, cloner, harmony, logger); // S12
            CalmNotifier.Apply(s.CalmNotifier, harmony, logger);                     // S13

            // S6 (ThreadSafeRandom), S7 (ResponseSanitizer) and S13's websocket half were
            // fixed upstream in SPT 4.1 — their config keys are accepted but ignored.
            if (s.ThreadSafeRandom.Enabled || s.ResponseSanitizer.Enabled)
            {
                logger.Info("[CompoundingPerf] ThreadSafeRandom / ResponseSanitizer are no longer needed on SPT 4.1 (fixed upstream) — those config keys are ignored");
            }

            logger.Success("[CompoundingPerf] server-side features loaded");
        }
        catch (Exception ex)
        {
            logger.Error($"[CompoundingPerf] failed to load: {ex}");
        }
        return Task.CompletedTask;
    }
}
