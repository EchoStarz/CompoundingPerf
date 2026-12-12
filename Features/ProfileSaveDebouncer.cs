using SPTarkov.Common.Models.Logging;

namespace CompoundingPerf.Features;

/// <summary>
/// S1 control surface — just a kill-switch flag. The actual coalescing lives in the
/// <see cref="SaveServerPatches"/> prefix on <c>SaveServer.SaveProfileAsync</c>, which
/// reads <see cref="IsEnabled"/> on every call.
/// </summary>
public static class ProfileSaveDebouncer
{
    /// <summary>When true, <c>SaveProfileAsync</c> routes through the trailing-edge
    /// coalescer. When false, calls pass straight through to vanilla. Read on every save
    /// call — flipping this at runtime is safe.</summary>
    public static volatile bool IsEnabled = false;

    public static void Apply(ProfileSaveDebouncerOptions options, ISptLogger<CompoundingPerfMod> logger)
    {
        if (options.Enabled)
        {
            IsEnabled = true;
            logger.Success("[CompoundingPerf/S1] profile-save coalescer ACTIVE — trailing-edge semantics");
        }
        else
        {
            IsEnabled = false;
            logger.Info("[CompoundingPerf/S1] profile-save coalescer disabled in config — SaveServer behaves as built-in");
        }
    }
}
