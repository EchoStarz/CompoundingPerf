using System.Reflection;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Services.Items;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S10 — Thread-safety hardening for three SPT cache services whose plain
/// (non-concurrent) collections are written at runtime while other threads read them.
///
/// <para>The pattern (still present in 4.1.6, source verified): a cache backed by
/// <c>Dictionary</c>/<c>HashSet</c>, populated lazily or appended on a miss, with either
/// no lock at all or a lock held only by the writer (which protects nothing — readers
/// racing a writer is the hazard). Ragfair offer generation prices items in parallel via
/// <c>HandbookHelper.GetTemplatePrice</c>, which WRITES on each miss, and
/// <c>ItemBaseClassService.ItemHasBaseClass</c> appends to its cache whenever an
/// un-hydrated template shows up mid-session.</para>
///
/// <para>The fix: each entry point that touches the unsafe collection runs under one
/// reentrant gate per service, taken in a Harmony prefix and released in a finalizer
/// (which also runs on exceptions). 4.0 did this with DI subclasses; 4.1 made the methods
/// non-virtual, so they're patched instead. Harmony detours the method bodies, which also
/// covers the services' internal calls — e.g. <c>InRoubles</c> → <c>GetTemplatePrice</c>
/// — that the 4.0 subclasses needed extra overrides for. No SPT logic is duplicated;
/// behavior is identical minus the data race.</para>
/// </summary>
public static class ThreadSafeCaches
{
    /// <summary>Shared kill-switch. While false every gate is a no-op.</summary>
    public static volatile bool IsEnabled;

    private static readonly object HandbookGate = new();
    private static readonly object FilterGate = new();

    /// <summary>ItemBaseClassService already locks its writer (<c>AddItemToCache</c>) with
    /// a private <see cref="Lock"/>. Readers take that SAME lock, so they're coherent with
    /// vanilla's writer rather than with a parallel lock of our own.</summary>
    private static readonly AccessTools.FieldRef<ItemBaseClassService, Lock>? BaseClassLock =
        AccessTools.Field(typeof(ItemBaseClassService), "_itemBaseClassesLock") is { } f && f.FieldType == typeof(Lock)
            ? AccessTools.FieldRefAccess<ItemBaseClassService, Lock>(f)
            : null;

    public static void Apply(ThreadSafeCachesOptions options, Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        if (!options.Enabled)
        {
            logger.Info("[CompoundingPerf/S10] thread-safe caches disabled in config");
            return;
        }

        var patched = 0;
        var missing = new List<string>();

        void Gate(Type type, string name, Type[]? args, string prefix, string finalizer)
        {
            MethodBase? m = name.StartsWith("get_")
                ? AccessTools.PropertyGetter(type, name[4..])
                : AccessTools.Method(type, name, args);
            if (m is null)
            {
                missing.Add($"{type.Name}.{name}");
                return;
            }
            harmony.Patch(m,
                prefix:    new HarmonyMethod(typeof(ThreadSafeCaches), prefix),
                finalizer: new HarmonyMethod(typeof(ThreadSafeCaches), finalizer));
            patched++;
        }

        // HandbookHelper: the lazy `??=` hydration getter + the miss-and-write price lookup.
        // Every other price/category reader goes through the getter or GetTemplatePrice.
        Gate(typeof(HandbookHelper), "get_HandbookPriceCache", null, nameof(EnterHandbook), nameof(ExitHandbook));
        Gate(typeof(HandbookHelper), nameof(HandbookHelper.GetTemplatePrice), [typeof(MongoId)], nameof(EnterHandbook), nameof(ExitHandbook));

        // ItemBaseClassService: hydrate (swaps the dictionary unlocked) + the lock-free readers.
        if (BaseClassLock is null)
        {
            missing.Add("ItemBaseClassService._itemBaseClassesLock");
        }
        else
        {
            Gate(typeof(ItemBaseClassService), nameof(ItemBaseClassService.HydrateItemBaseClassCache), [], nameof(EnterBaseClass), nameof(ExitBaseClass));
            Gate(typeof(ItemBaseClassService), nameof(ItemBaseClassService.ItemHasBaseClass), [typeof(MongoId), typeof(MongoId)], nameof(EnterBaseClass), nameof(ExitBaseClass));
            Gate(typeof(ItemBaseClassService), nameof(ItemBaseClassService.ItemHasBaseClass), [typeof(MongoId), typeof(IEnumerable<MongoId>)], nameof(EnterBaseClass), nameof(ExitBaseClass));
            Gate(typeof(ItemBaseClassService), nameof(ItemBaseClassService.GetItemBaseClasses), [typeof(MongoId)], nameof(EnterBaseClass), nameof(ExitBaseClass));
        }

        // ItemFilterService: plain HashSets with public append methods and lock-free readers.
        Gate(typeof(ItemFilterService), nameof(ItemFilterService.IsLootableItemBlacklisted), [typeof(MongoId)], nameof(EnterFilter), nameof(ExitFilter));
        Gate(typeof(ItemFilterService), nameof(ItemFilterService.IsItemBlacklisted), [typeof(MongoId)], nameof(EnterFilter), nameof(ExitFilter));
        Gate(typeof(ItemFilterService), nameof(ItemFilterService.AddItemToLootableBlacklistCache), [typeof(IEnumerable<MongoId>)], nameof(EnterFilter), nameof(ExitFilter));
        Gate(typeof(ItemFilterService), nameof(ItemFilterService.AddItemToBlacklistCache), [typeof(IEnumerable<MongoId>)], nameof(EnterFilter), nameof(ExitFilter));

        if (missing.Count > 0)
        {
            logger.Warning($"[CompoundingPerf/S10] not found (vanilla changed?), left ungated: {string.Join(", ", missing)}");
        }

        IsEnabled = true;
        logger.Success($"[CompoundingPerf/S10] thread-safe caches ACTIVE — {patched} entry points gated across HandbookHelper, ItemBaseClassService, ItemFilterService");
    }

    // __state records whether THIS call took the gate, so a runtime flip of IsEnabled
    // between prefix and finalizer can never unbalance the lock.

    public static void EnterHandbook(out bool __state)
    {
        __state = false;
        if (IsEnabled)
        {
            Monitor.Enter(HandbookGate, ref __state);
            TelemetryHub.Increment("s10.handbook.gated_calls");
        }
    }

    public static Exception? ExitHandbook(bool __state, Exception? __exception)
    {
        if (__state) Monitor.Exit(HandbookGate);
        return __exception;
    }

    public static void EnterBaseClass(ItemBaseClassService __instance, out bool __state)
    {
        __state = false;
        if (IsEnabled && BaseClassLock is not null)
        {
            BaseClassLock(__instance).Enter(); // System.Threading.Lock is reentrant
            __state = true;
        }
    }

    public static Exception? ExitBaseClass(ItemBaseClassService __instance, bool __state, Exception? __exception)
    {
        if (__state) BaseClassLock!(__instance).Exit();
        return __exception;
    }

    public static void EnterFilter(out bool __state)
    {
        __state = false;
        if (IsEnabled)
        {
            Monitor.Enter(FilterGate, ref __state);
        }
    }

    public static Exception? ExitFilter(bool __state, Exception? __exception)
    {
        if (__state) Monitor.Exit(FilterGate);
        return __exception;
    }
}
