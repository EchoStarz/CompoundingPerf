using System.Runtime.CompilerServices;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Servers;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S1 (save coalescing) + S11 (dirty-skip) — Harmony patches on the sealed SPT 4.1
/// <see cref="SaveServer"/>.
///
/// <para><b>What vanilla 4.1.6 does</b>: <c>SaveProfileAsync</c> takes a per-profile
/// <c>SemaphoreSlim</c>, then serializes the full profile, MD5-hashes it, and writes it
/// only if the hash changed. The semaphore serializes concurrent saves, but every queued
/// waiter still pays a full serialize + hash, and an idle profile pays it on every
/// periodic tick.</para>
///
/// <para><b>S1</b>: concurrent requests for the same profile collapse into at most one
/// in-flight save plus one trailing save (<see cref="SaveCoalescer{TKey,TResult}"/>). The
/// trailing save starts after the in-flight one finishes and serializes the latest
/// in-memory state, so no mutation is ever dropped.</para>
///
/// <para><b>S11</b>: during the <i>periodic</i> save tick (<c>SaveServer.SaveAsync</c>),
/// a session that <see cref="ProfileDirtyTracker"/> can prove clean is skipped outright.
/// Explicit <c>SaveProfileAsync</c> calls from anywhere else — logout, raid end, prestige,
/// FIKA's API/chat-bot/headless code — are a direct "something changed" signal and are
/// never skipped.</para>
///
/// <para><b>Calling the original</b>: the coalescer needs to run vanilla's body. A
/// <c>[ThreadStatic]</c> bypass flag makes the prefix step aside for exactly that one
/// synchronous re-entry (no reverse patch of an async method).</para>
/// </summary>
public static class SaveServerPatches
{
    [ThreadStatic] private static bool _bypass;

    /// <summary>True for the duration of the periodic <c>SaveAsync</c> tick, flowing
    /// across its awaits. Only saves issued under it are eligible for the S11 skip.</summary>
    private static readonly AsyncLocal<bool> InPeriodicTick = new();

    private static readonly ConditionalWeakTable<SaveServer, SaveCoalescer<MongoId, long>> Coalescers = new();

    public static void Apply(Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        var saveAsync   = AccessTools.Method(typeof(SaveServer), nameof(SaveServer.SaveAsync), [typeof(CancellationToken)]);
        var saveProfile = AccessTools.Method(typeof(SaveServer), nameof(SaveServer.SaveProfileAsync), [typeof(MongoId), typeof(CancellationToken)]);
        if (saveAsync is null || saveProfile is null)
        {
            logger.Warning("[CompoundingPerf/S1+S11] SaveServer.SaveAsync/SaveProfileAsync not found — save coalescing and dirty-skip NOT applied");
            return;
        }

        harmony.Patch(saveAsync,
            prefix:  new HarmonyMethod(typeof(SaveServerPatches), nameof(SaveAsyncPrefix)),
            postfix: new HarmonyMethod(typeof(SaveServerPatches), nameof(SaveAsyncPostfix)));
        harmony.Patch(saveProfile,
            prefix:  new HarmonyMethod(typeof(SaveServerPatches), nameof(SaveProfilePrefix)));

        ProfileDirtyTracker.ApplyCrossSessionMarking(harmony, logger);
    }

    // The flag is set synchronously before vanilla's state machine starts, so its first
    // await captures an ExecutionContext with the flag on. The postfix restores the
    // caller's value as soon as the kickoff returns, so it never leaks to the caller.
    public static void SaveAsyncPrefix(out bool __state)
    {
        __state = InPeriodicTick.Value;
        InPeriodicTick.Value = true;
    }

    public static void SaveAsyncPostfix(bool __state)
    {
        InPeriodicTick.Value = __state;
    }

    public static bool SaveProfilePrefix(SaveServer __instance, MongoId sessionID, ref Task<long> __result)
    {
        if (_bypass)
        {
            return true; // our own call into vanilla — run the original body
        }

        // S11: periodic tick + provably clean + recent real save → skip entirely.
        // Vanilla also returns 0 for profiles it declines to save.
        if (InPeriodicTick.Value && ProfileDirtyTracker.MaySkipSave(sessionID))
        {
            TelemetryHub.Increment("s11.profile_save.skipped_clean");
            __result = Task.FromResult(0L);
            return false;
        }

        if (!ProfileSaveDebouncer.IsEnabled)
        {
            // S1 off: vanilla save, but S11 still needs the "real save happened" stamp.
            ProfileDirtyTracker.OnRealSaveStarting(sessionID);
            return true;
        }

        TelemetryHub.Increment("s1.profile_save.requested");
        var coalescer = Coalescers.GetValue(__instance,
            server => new SaveCoalescer<MongoId, long>(id => InvokeOriginalSave(server, id)));
        __result = coalescer.RequestSave(sessionID);
        return false;
    }

    private static Task<long> InvokeOriginalSave(SaveServer server, MongoId sessionID)
    {
        TelemetryHub.Increment("s1.profile_save.executed");
        // Clear the dirty flag BEFORE the save body runs — mutations landing mid-save
        // re-dirty the session and get persisted by the next tick rather than lost.
        ProfileDirtyTracker.OnRealSaveStarting(sessionID);

        _bypass = true;
        try
        {
            // A coalesced save can serve several callers, so it isn't tied to any one
            // caller's token: once started it runs to completion (durability first).
            return server.SaveProfileAsync(sessionID, CancellationToken.None);
        }
        finally
        {
            _bypass = false;
        }
    }
}
