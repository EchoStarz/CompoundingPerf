using System.Collections.Concurrent;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Dialog;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services.Commerce;

namespace CompoundingPerf.Features;

/// <summary>
/// S11 shared state — per-session dirty flags + last-real-save stamps.
///
/// <para><b>The problem (source-verified, still true in 4.1.6)</b>: vanilla's
/// <c>SaveProfileAsync</c> serializes the full profile to JSON and MD5-hashes it on every
/// periodic save tick, and only THEN compares hashes to skip the disk write. An idle
/// player pays multi-megabyte serialization + hashing every tick, forever, for nothing.</para>
///
/// <para><b>The fix</b>: skip the periodic save when we know nothing changed. "Know" is
/// conservative — a session is marked dirty by either of:</para>
/// <list type="number">
///   <item>any HTTP request from that session whose path is not on a small known-pure
///     list (keepalives, pings, notifier long-polls, static data). Unknown paths are
///     assumed mutating.</item>
///   <item>any <c>SaveServer.GetProfile(id)</c> lookup made while a non-pure request is
///     being handled — whoever's session sent it. This catches <i>cross-session</i>
///     changes, which are routine under FIKA: sending an item to another player's
///     mailbox, friend requests, flea bans from the chat bot, raid-end insurance
///     handling for other players. <c>SaveServer.GetProfiles()</c> under a non-pure
///     request marks every returned profile (FIKA's player-to-player chat writes the
///     recipient's mailbox through it).</item>
///   <item>any mail delivered via <c>MailSendService</c> marks the recipient — including
///     from outside routed requests (FIKA's web API send-item endpoints, timers).</item>
/// </list>
/// <para>Only the periodic tick ever skips (see <see cref="SaveServerPatches"/>); any
/// explicit <c>SaveProfileAsync</c> call always runs. A clean session still gets a real
/// save every <c>ForceSaveIntervalSeconds</c> to persist server-internal changes that
/// happen on timers rather than requests (hideout production, insurance returns) — that
/// interval is the worst-case window for purely passive changes.</para>
///
/// <para><b>Default must exceed the save tick.</b> SPT runs the periodic save every
/// <c>profileSaveIntervalInSeconds</c> (60s by default). If the force interval equals the
/// tick, a clean session is always "due" and never skips. The default is 300s.</para>
/// </summary>
public static class ProfileDirtyTracker
{
    public static volatile bool IsEnabled;
    public static volatile int ForceSaveIntervalSeconds = 300;

    private static readonly ConcurrentDictionary<MongoId, byte> Dirty = new();
    private static readonly ConcurrentDictionary<MongoId, DateTime> LastRealSaveUtc = new();

    /// <summary>True while a non-pure HTTP request is being handled (flows across awaits).
    /// Set by the HttpRouter patch, read by the GetProfile postfix.</summary>
    internal static readonly AsyncLocal<bool> InMutatingRequest = new();

    /// <summary>Paths that never mutate profile state. Everything NOT here dirties the
    /// session — conservative by construction. Prefix match for the notifier/ping families.</summary>
    private static readonly string[] PurePrefixes =
    [
        "/client/game/keepalive",
        "/client/notifier",
        "/notifierServer",
        "/launcher/ping",
        "/launcher/server",
        "/fika/update/ping",
        "/client/checkVersion",
        "/client/game/version",
        "/client/putMetrics",
        "/client/getMetricsConfig",
        "/singleplayer/settings",
        "/files/",
    ];

    public static void Configure(SaveDirtyTrackingOptions options, ISptLogger<CompoundingPerfMod> logger)
    {
        if (options.Enabled)
        {
            ForceSaveIntervalSeconds = Math.Max(10, options.ForceSaveIntervalSeconds);
            IsEnabled = true;
            logger.Success($"[CompoundingPerf/S11] save dirty-tracking ACTIVE — clean sessions skip periodic serialization (force-save every {ForceSaveIntervalSeconds}s; explicit saves never skipped)");
        }
        else
        {
            IsEnabled = false;
            logger.Info("[CompoundingPerf/S11] save dirty-tracking disabled in config");
        }
    }

    /// <summary>Installs the cross-session marker (rule 2 in the class doc).</summary>
    internal static void ApplyCrossSessionMarking(Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        var getProfile = AccessTools.Method(typeof(SaveServer), nameof(SaveServer.GetProfile), [typeof(MongoId)]);
        if (getProfile is null)
        {
            // Fail safe: without cross-session marking, skipping could miss changes made
            // to one player by another player's request. Turn the skip off.
            IsEnabled = false;
            logger.Warning("[CompoundingPerf/S11] SaveServer.GetProfile not found — dirty-tracking DISABLED (cannot see cross-session changes)");
            return;
        }
        harmony.Patch(getProfile, postfix: new HarmonyMethod(typeof(ProfileDirtyTracker), nameof(GetProfilePostfix)));

        // FIKA's player-to-player chat (its DialogueController.SendMessage override) takes
        // the whole profile map from GetProfiles() and writes the message straight into the
        // RECIPIENT's DialogueRecords — no GetProfile(id) call for the marker above to see.
        var getProfiles = AccessTools.Method(typeof(SaveServer), nameof(SaveServer.GetProfiles), []);
        if (getProfiles is null)
        {
            IsEnabled = false;
            logger.Warning("[CompoundingPerf/S11] SaveServer.GetProfiles not found — dirty-tracking DISABLED (cannot see cross-session changes)");
            return;
        }
        harmony.Patch(getProfiles, postfix: new HarmonyMethod(typeof(ProfileDirtyTracker), nameof(GetProfilesPostfix)));

        // Mail is the other cross-session write: every Send*ToPlayer funnels into
        // SendMessageToPlayer(SendMessageDetails), which appends to the recipient's
        // mailbox. It also runs OUTSIDE routed requests — FIKA's ASP.NET web API
        // (fika/api/senditem, senditemtoall) and timer-driven mail (insurance returns,
        // flea sales) — where the request-scoped markers above can't see it.
        var sendMail = AccessTools.Method(typeof(MailSendService), nameof(MailSendService.SendMessageToPlayer), [typeof(SendMessageDetails)]);
        if (sendMail is null)
        {
            IsEnabled = false;
            logger.Warning("[CompoundingPerf/S11] MailSendService.SendMessageToPlayer not found — dirty-tracking DISABLED (cannot see mail deliveries)");
            return;
        }
        harmony.Patch(sendMail, postfix: new HarmonyMethod(typeof(ProfileDirtyTracker), nameof(SendMailPostfix)));
    }

    public static void GetProfilePostfix(MongoId sessionId)
    {
        if (InMutatingRequest.Value)
        {
            MarkDirty(sessionId);
        }
    }

    /// <summary>A mutating request that enumerates every profile may write any of them.
    /// Background timers (e.g. vanilla's per-tick DialogueController.Update) aren't in a
    /// routed request, so they don't dirty everything.</summary>
    public static void GetProfilesPostfix(Dictionary<MongoId, SptProfile>? __result)
    {
        if (!InMutatingRequest.Value || __result is null)
        {
            return;
        }
        foreach (var id in __result.Keys)
        {
            MarkDirty(id);
        }
    }

    public static void SendMailPostfix(SendMessageDetails? messageDetails)
    {
        if (messageDetails is not null)
        {
            MarkDirty(messageDetails.RecipientId);
        }
    }

    public static bool IsPurePath(string path)
    {
        foreach (var pure in PurePrefixes)
        {
            if (path.StartsWith(pure, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // S2's static data endpoints are global reads — also pure.
        return ResponseCache.DefaultCacheablePaths.Contains(path);
    }

    /// <summary>Called for every routed request. Returns true when the request is
    /// non-pure (i.e. it may mutate profile state).</summary>
    public static bool MarkRequest(MongoId sessionId, string? path)
    {
        if (!IsEnabled || path is null || IsPurePath(path))
        {
            return false;
        }

        if (!sessionId.IsEmpty)
        {
            Dirty[sessionId] = 1;
        }
        return true;
    }

    public static void MarkDirty(MongoId sessionId)
    {
        if (IsEnabled && !sessionId.IsEmpty)
        {
            Dirty[sessionId] = 1;
        }
    }

    /// <summary>True when the save may be skipped: session is clean AND the last real
    /// save is fresher than the force interval.</summary>
    public static bool MaySkipSave(MongoId sessionId)
    {
        if (!IsEnabled)
        {
            return false;
        }

        if (Dirty.ContainsKey(sessionId))
        {
            return false;
        }

        if (!LastRealSaveUtc.TryGetValue(sessionId, out var last))
        {
            return false; // never actually saved through us — don't skip
        }

        return (DateTime.UtcNow - last).TotalSeconds < ForceSaveIntervalSeconds;
    }

    /// <summary>Called when a real save is about to run: clears the dirty flag and stamps
    /// the time. Clearing BEFORE the save body runs is deliberate — anything that dirties
    /// the session mid-save will be picked up by the NEXT tick rather than lost.</summary>
    public static void OnRealSaveStarting(MongoId sessionId)
    {
        Dirty.TryRemove(sessionId, out _);
        LastRealSaveUtc[sessionId] = DateTime.UtcNow;
    }
}
