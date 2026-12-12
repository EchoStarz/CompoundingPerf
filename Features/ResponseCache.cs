using System.Collections.Concurrent;
using HarmonyLib;
using Microsoft.AspNetCore.Http;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Routers;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S2 — caches responses for a whitelist of endpoints whose payloads are static after
/// server load. Repeat requests skip the router → static-router → callback chain.
///
/// <para><b>Cacheability rules</b>: a request is cacheable iff its path is in
/// <see cref="DefaultCacheablePaths"/> (or the user's AdditionalPaths), its body is
/// empty/whitespace, AND the router produced a plain <c>string</c>.</para>
///
/// <para><b>SPT 4.1 note</b>: 4.1 now returns the large static payloads (items,
/// handbook, globals, settings, customization, hideout areas/recipes, locations, trader
/// settings) as a <c>StreamedJsonBody</c> that serializes the live data straight to the
/// response stream instead of building one giant string. Those pass through untouched:
/// caching the wrapper would save nothing, and caching its bytes would mean
/// re-implementing SPT's response envelope. The paths stay listed because they are
/// still pure reads for S11, and they get cached automatically if a future SPT
/// version returns strings for them again.</para>
///
/// <para><b>Other-mod compatibility</b>: the first request for a cacheable path runs the
/// full vanilla chain, so other mods' patches and router changes are captured in the
/// cached response.</para>
/// </summary>
public static class ResponseCache
{
    /// <summary>
    /// Paths whose responses are static after server load. Conservative list — every
    /// entry is a global-data endpoint (same response for every session).
    /// </summary>
    public static readonly HashSet<string> DefaultCacheablePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/client/items",
        "/client/items/templates",
        "/client/handbook/templates",
        "/client/globals",
        "/client/customization",
        "/client/languages",
        "/client/locale/en",
        "/client/menu/locale/en",
        "/client/settings",
        "/client/hideout/areas",
        "/client/hideout/production/recipes",
        "/client/hideout/qte/list",
        "/client/locations",
        "/client/trading/api/traderSettings",
        "/client/prestige/list",
    };

    // Case-insensitive to match the whitelist — case variants share one entry.
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> _activePaths = DefaultCacheablePaths;
    public static volatile bool IsEnabled;

    public static void Configure(ResponseCacheOptions options)
    {
        Cache.Clear();
        _activePaths = DefaultCacheablePaths;
        if (options.AdditionalPaths is { Count: > 0 })
        {
            _activePaths = new HashSet<string>(DefaultCacheablePaths, StringComparer.OrdinalIgnoreCase);
            foreach (var p in options.AdditionalPaths)
            {
                _activePaths.Add(p);
            }
        }
        IsEnabled = options.Enabled;
    }

    public static bool IsCacheable(string? path, string? body) =>
        path is not null && string.IsNullOrWhiteSpace(body) && _activePaths.Contains(path);

    public static bool TryGet(string path, out string response) => Cache.TryGetValue(path, out response!);

    /// <summary>Stores only non-empty string responses — error responses are typically
    /// empty and would poison the cache; streamed bodies are never cached.</summary>
    public static void Store(string path, object? response)
    {
        if (response is string { Length: > 0 } s)
        {
            Cache.TryAdd(path, s);
        }
    }

    public static int CachedEntryCount => Cache.Count;
}

/// <summary>
/// Patch on <see cref="HttpRouter.GetResponseObjectAsync"/> — the single entry point
/// every routed SPT request passes through. Serves S2 (cache) and S11 (dirty marking).
/// </summary>
public static class ResponseCachePatch
{
    public static void Apply(Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        var target = AccessTools.Method(typeof(HttpRouter), nameof(HttpRouter.GetResponseObjectAsync));
        if (target is null)
        {
            logger.Warning("[CompoundingPerf/S2+S11] HttpRouter.GetResponseObjectAsync not found — response cache and request dirty-marking NOT applied");
            ResponseCache.IsEnabled = false;
            ProfileDirtyTracker.IsEnabled = false; // can't see requests → skipping would be unsafe
            return;
        }
        harmony.Patch(target,
            prefix:  new HarmonyMethod(typeof(ResponseCachePatch), nameof(Prefix)),
            postfix: new HarmonyMethod(typeof(ResponseCachePatch), nameof(Postfix)));
    }

    public static bool Prefix(HttpRequest req, MongoId sessionID, string body, ref ValueTask<object> __result, out string? __state)
    {
        __state = null;
        var path = req.Path.Value;

        // S11: flag the requester, and remember for the rest of this request's async
        // flow whether it may mutate — GetProfile lookups made under it mark their
        // target session dirty too (cross-session changes; see ProfileDirtyTracker).
        ProfileDirtyTracker.InMutatingRequest.Value = ProfileDirtyTracker.MarkRequest(sessionID, path);

        if (!ResponseCache.IsEnabled || !ResponseCache.IsCacheable(path, body))
        {
            return true;
        }

        if (ResponseCache.TryGet(path!, out var cached))
        {
            TelemetryHub.Increment("s2.response_cache.hits");
            __result = new ValueTask<object>(cached);
            return false;
        }

        TelemetryHub.Increment("s2.response_cache.misses");
        __state = path;
        return true;
    }

    public static void Postfix(ref ValueTask<object> __result, string? __state)
    {
        if (__state is not null)
        {
            __result = StoreWhenDone(__result, __state);
        }
    }

    private static async ValueTask<object> StoreWhenDone(ValueTask<object> pending, string path)
    {
        var response = await pending;
        ResponseCache.Store(path, response);
        return response;
    }
}
