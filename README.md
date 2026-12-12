# CompoundingPerf

A performance mod for [SPT](https://www.sp-tarkov.com/) 4.1.6 that stacks several small, independent server-side optimizations under one config. Each feature is individually toggleable, designed to coexist with other mods, and held to one rule: **a feature ships only if its cost is bounded by construction** — nothing that could blow up on a heavily-modded install.

Since 1.3 the mod is **server-only**: it ships no BepInEx plugin and never touches your game client.

## What it does

| Feature | Default | What you get |
|---|---|---|
| **ProfileSaveDebouncer** (S1) | on | Coalesces rapid-fire profile saves. At most one save in flight plus one trailing per profile; the trailing save always captures the latest state, so nothing is ever lost — duplicate work just gets merged. |
| **ResponseCache** (S2) | on | Caches static-after-load HTTP endpoints (item DB, handbook, hideout recipes, globals…). First request runs the full router chain; repeats serve from memory. On SPT 4.1 the largest of these are already streamed by SPT itself and pass through untouched. |
| **RagfairCalmUpdates** (S8) | on | Vanilla forces a blocking, compacting full GC every time enough flea offers expire — a recurring stall. This reproduces the expiry sequence exactly, minus the forced collect. |
| **FastCompression** (S9) | on | Vanilla zlib-compresses every response at `SmallestSize` (slowest). `Fastest` is several times cheaper in CPU for a few percent larger payloads that only cross localhost/LAN. |
| **ThreadSafeCaches** (S10) | on | Serializes access to three SPT caches whose plain collections are written at runtime while other threads read them (handbook prices, item base classes, item blacklists). Pure correctness fix. |
| **SaveDirtyTracking** (S11) | on | Skips the periodic profile save entirely when the session is provably clean — vanilla serializes and hashes the full profile every tick even when idle. Any non-pure request marks the session dirty, so player-driven changes can never be skipped. |
| **IsolatedBotRandomisation** (S12) | on | Fixes a vanilla bug: night-raid equipment modifiers are written into shared bot config — they compound per generated bot, persist across raids until restart, and race across parallel bot generation. Every bot now gets a private copy. |
| **CalmNotifier** (S13) | on | The `/notify` long-poll releases its thread between checks instead of pinning one thread-pool thread per connected client with `Thread.Sleep`. Most valuable for FIKA hosts. |

Retired on SPT 4.1 because SPT fixed them upstream: **ThreadSafeRandomUtil** (S6 — `RandomUtil` now uses the thread-safe `RandomNumberGenerator`), **ResponseSanitizer** (S7 — `ClearString` is now a single scan), and the websocket-send half of S13 (sockets are snapshotted under the lock and sent asynchronously behind a per-socket gate). Their config keys are still accepted and ignored.

Earlier features that didn't survive honest testing were removed rather than shipped disabled: background loot pre-generation, shader pre-warming, post-raid GC — and, in 1.3, the log-filtering pair (S3/C4: dropped close to nothing on default setups, and suppressing other mods' in-raid logs makes everyone else's bug reports worse — community feedback was right) plus a route-dispatch memoization (S14) that changed a launcher response under FIKA in a way we couldn't fully explain. A perf feature that can't prove it's behavior-neutral doesn't ship.

## How it works

SPT 4.1 removed the DI `TypeOverride` mechanism the 4.0 builds relied on and sealed or de-virtualized most of the services involved, so every feature is now a small, targeted Harmony patch (prefix/postfix/finalizer, plus one transpiler for S8 that swaps a single `GC.Collect` call). Each patch defers to vanilla whenever its flag is off, and because Harmony detours the method body itself, internal call sites inside SPT are covered too. Patches use HarmonyX 2.16.1, the same version SPT 4.1.6 ships.

Compatibility is explicit: per-session endpoints (profile, quests, flea search) are never cached, and every patch target is looked up at boot — if SPT changed a method, that feature logs a warning and stays off instead of silently degrading.

## Compatibility

- Built against SPT 4.1.6 (`SPTushonka.Server.Core` 4.1.6 — the same build as the shipped server, commit `731d7a2`).
- Works with FIKA 2.4.6. No FIKA route is cached, and none of FIKA's own patches touch a method this mod patches. S11's dirty tracking also sees FIKA's cross-player writes: chat messages (written via `SaveServer.GetProfiles()`), friend and flea-ban changes, and items sent from the FIKA web API (`fika/api/senditem`, `senditemtoall`) or the chat bot.
- Designed to coexist with other mods: narrow patches that call through to vanilla, per-session endpoints never cached.

## Install

Drop the release archive onto your SPT folder, or manually:

- `CompoundingPerf.dll` + `config.json` → `SPT_Runtime/user/mods/CompoundingPerf/`

Every feature has an `Enabled` flag — flip any of them without touching the rest. `MasterEnabled: false` disables every optimization at once for A/B comparisons.

## Building from source

Server targets `net10.0` against the `SPTushonka.Server.Core` 4.1.6 NuGet packages (the 4.1 package IDs; the assemblies inside are still `SPTarkov.*`); the client project exists only for dev benchmark builds (`-p:Bench=true` compiles an in-raid frame-stats recorder; release builds contain nothing and are not shipped). Set `-p:SptRoot=<path>` to your SPT install root (the folder containing `SPT_Runtime\`); pass `-p:SkipDeploy=true` to build without deploying to a live install.

```
dotnet build CompoundingPerf.csproj -c Release
dotnet test tests/CompoundingPerf.Tests.csproj -c Release
```

Every server build writes a ready-to-install `dist/CompoundingPerf-<version>.zip` (`SPT_Runtime/user/mods/CompoundingPerf/` containing the DLL and `config.json`), then deletes `bin/` and `obj/`. Pass `-p:CleanBuildOutput=false` to keep them and skip the zip; the test project and the `scripts/` already do this, since they read from `bin/`.

The unit-test suite covers the save-coalescer state machine (including its trailing-edge no-state-loss guarantee), the dirty-tracking save-skip rules, the cache whitelist, the telemetry hub, and the frame-stats math.

## License

MIT — see [LICENSE](LICENSE).
