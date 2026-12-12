using System.Runtime.CompilerServices;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Ws;
using SPTarkov.Server.Core.Services.Server;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S13 — calm <c>/notify</c> long-poll.
///
/// <para>Vanilla 4.1.6's <c>NotifierController.NotifyAsync</c> still runs
/// <c>Task.Factory.StartNew</c> + <c>Thread.Sleep(300)</c> in a loop for up to 15 seconds,
/// pinning one thread-pool thread per connected client near-permanently (the EFT client
/// re-polls immediately after each response). With N FIKA players that's N pinned
/// threads doing nothing, and thread-pool starvation delays every other request.</para>
///
/// <para>This prefix keeps the exact same observable behavior — 300ms poll interval, 15s
/// timeout, same default-notification fallback — but uses <c>await Task.Delay</c>, which
/// releases the thread between polls.</para>
///
/// <para>The 4.0 build also replaced the websocket send path (S13a). SPT 4.1 fixed all of
/// that upstream — sockets snapshotted under the lock, one serialization per message,
/// async sends behind a per-socket gate — so only the long-poll half remains.</para>
/// </summary>
public static class CalmNotifier
{
    public static volatile bool IsEnabled;

    // NotifierController takes its dependencies via a primary constructor; the compiler
    // stores them in these generated fields.
    private static readonly AccessTools.FieldRef<NotifierController, NotificationService>? NotificationServiceRef =
        TryFieldRef<NotificationService>("<notificationService>P");

    private static readonly AccessTools.FieldRef<NotifierController, NotifierHelper>? NotifierHelperRef =
        TryFieldRef<NotifierHelper>("<notifierHelper>P");

    private const int PollInterval = 300;   // vanilla NotifierController.PollInterval
    private const int Timeout = 15000;      // vanilla NotifierController.Timeout

    public static void Apply(CalmNotifierOptions options, Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        if (!options.Enabled)
        {
            logger.Info("[CompoundingPerf/S13] calm notifier disabled in config");
            return;
        }

        var target = AccessTools.Method(typeof(NotifierController), nameof(NotifierController.NotifyAsync),
            [typeof(MongoId), typeof(CancellationToken)]);
        if (target is null || NotificationServiceRef is null || NotifierHelperRef is null)
        {
            logger.Warning("[CompoundingPerf/S13] NotifierController layout changed — calm notifier NOT applied");
            return;
        }

        harmony.Patch(target, prefix: new HarmonyMethod(typeof(CalmNotifier), nameof(NotifyPrefix)));
        IsEnabled = true;
        logger.Success("[CompoundingPerf/S13] calm notifier ACTIVE — /notify long-polls release their threads between checks");
    }

    public static bool NotifyPrefix(NotifierController __instance, MongoId sessionId, CancellationToken cancellationToken,
        ref Task<List<WsNotificationEvent>> __result)
    {
        if (!IsEnabled)
        {
            return true;
        }

        TelemetryHub.Increment("s13.notifier.polls");
        __result = PollAsync(NotificationServiceRef!(__instance), NotifierHelperRef!(__instance), sessionId, cancellationToken);
        return false;
    }

    private static async Task<List<WsNotificationEvent>> PollAsync(
        NotificationService notificationService, NotifierHelper notifierHelper, MongoId sessionId, CancellationToken cancellationToken)
    {
        // Vanilla hands the token to Task.Factory.StartNew, so an already-cancelled
        // request yields a cancelled task — mirror that.
        cancellationToken.ThrowIfCancellationRequested();

        var counter = 0;
        while (counter < Timeout)
        {
            if (notificationService.Has(sessionId))
            {
                var messages = notificationService.Get(sessionId);
                notificationService.UpdateMessageOnQueue(sessionId, []);
                return messages;
            }

            counter += PollInterval;
            // Releases the thread — vanilla pins it with Thread.Sleep. If the request is
            // aborted mid-poll we stop early instead of polling for a client that's gone.
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return [notifierHelper.GetDefaultNotification()];
    }

    private static AccessTools.FieldRef<NotifierController, T>? TryFieldRef<T>(string name)
    {
        var field = AccessTools.Field(typeof(NotifierController), name);
        return field is not null && field.FieldType == typeof(T)
            ? AccessTools.FieldRefAccess<NotifierController, T>(field)
            : null;
    }
}
