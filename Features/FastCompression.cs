using System.IO.Compression;
using System.Reflection;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Servers.Http;
using CompoundingPerf.Telemetry;

namespace CompoundingPerf.Features;

/// <summary>
/// S9 — configurable response compression level.
///
/// <para>Vanilla 4.1.6 compresses every response with <c>CompressionLevel.SmallestSize</c>,
/// zlib's slowest setting, in two places: <c>SptHttpListener.SendZlibJsonAsync</c> (string
/// responses) and the new <c>SendStreamedJsonAsync</c> (the large streamed payloads). That's
/// a poor trade on SPT's localhost (or LAN, under FIKA) connections: for multi-megabyte
/// payloads SmallestSize costs several times the CPU of Fastest to save single-digit
/// percent of bytes. The EFT client's inflater doesn't care which level the deflater used.</para>
///
/// <para>A transpiler on both async state machines swaps vanilla's
/// <c>new ZLibStream(stream, level)</c> for <see cref="CreateZLibStream"/>. Status code,
/// headers, session cookie, chunking and serialization all stay vanilla's own IL.</para>
/// </summary>
public static class FastCompression
{
    public static volatile bool IsEnabled;

    /// <summary>Level applied when enabled. Set from config at load.</summary>
    public static volatile CompressionLevel Level = CompressionLevel.Fastest;

    /// <summary>Number of ZLibStream constructions rewritten (expected: 1 per method).</summary>
    public static int ReplacedCallSites { get; private set; }

    private static readonly ConstructorInfo ZLibCtor = AccessTools.Constructor(typeof(ZLibStream), [typeof(Stream), typeof(CompressionLevel)]);
    private static readonly MethodInfo Factory = AccessTools.Method(typeof(FastCompression), nameof(CreateZLibStream));

    public static readonly string[] TargetMethodNames = ["SendZlibJsonAsync", "SendStreamedJsonAsync"];

    /// <summary>The compiler-generated MoveNext of each async target (where the IL lives).</summary>
    public static IEnumerable<(string name, MethodInfo? moveNext)> TargetMethods() =>
        TargetMethodNames.Select(n =>
        {
            var m = AccessTools.Method(typeof(SptHttpListener), n);
            return (n, m is null ? null : AccessTools.AsyncMoveNext(m));
        });

    public static void Apply(FastCompressionOptions options, Harmony harmony, ISptLogger<CompoundingPerfMod> logger)
    {
        if (!options.Enabled)
        {
            logger.Info("[CompoundingPerf/S9] fast response compression disabled in config");
            return;
        }

        Level = ParseLevel(options.Level);
        var patched = 0;
        foreach (var (name, moveNext) in TargetMethods())
        {
            if (moveNext is null)
            {
                logger.Warning($"[CompoundingPerf/S9] SptHttpListener.{name} not found — that path keeps vanilla compression");
                continue;
            }

            var before = ReplacedCallSites;
            harmony.Patch(moveNext, transpiler: new HarmonyMethod(typeof(FastCompression), nameof(Transpiler)));
            if (ReplacedCallSites == before)
            {
                logger.Warning($"[CompoundingPerf/S9] no ZLibStream construction found in SptHttpListener.{name} — that path keeps vanilla compression");
                continue;
            }
            patched++;
        }

        if (patched == 0)
        {
            return;
        }

        IsEnabled = true;
        logger.Success($"[CompoundingPerf/S9] fast response compression ACTIVE — zlib level {Level} (vanilla: SmallestSize) on {patched}/{TargetMethodNames.Length} send paths");
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var ins in instructions)
        {
            if (ins.opcode == System.Reflection.Emit.OpCodes.Newobj && Equals(ins.operand, ZLibCtor))
            {
                // newobj ZLibStream(Stream, CompressionLevel) → call CreateZLibStream(Stream, CompressionLevel):
                // identical stack in, identical type out.
                ins.opcode = System.Reflection.Emit.OpCodes.Call;
                ins.operand = Factory;
                ReplacedCallSites++;
            }
            yield return ins;
        }
    }

    public static ZLibStream CreateZLibStream(Stream stream, CompressionLevel vanillaLevel)
    {
        if (!IsEnabled)
        {
            return new ZLibStream(stream, vanillaLevel);
        }
        TelemetryHub.Increment("s9.compression.responses");
        return new ZLibStream(stream, Level);
    }

    public static CompressionLevel ParseLevel(string? s) => s?.ToLowerInvariant() switch
    {
        "optimal"       => CompressionLevel.Optimal,
        "nocompression" => CompressionLevel.NoCompression,
        "smallestsize"  => CompressionLevel.SmallestSize,
        _               => CompressionLevel.Fastest,
    };
}
