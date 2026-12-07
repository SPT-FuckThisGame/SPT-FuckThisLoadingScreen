# Patch targets

Every Harmony patch, reflected member and IL edit that FTLS applies, grouped by feature. Target build: EFT 0.16.9.40743 (module `cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7`, pinned as `SupportedModuleId` in `Plugin.cs`). Names are `Namespace.Type` as found in `Assembly-CSharp`. Lookups by string (`find("...")`, `AccessTools.Field`) fail at startup with a logged error if the target is missing, so a stale name shows up as a skipped feature rather than a crash.

Patch kinds: `prefix`, `postfix`, `finalizer`, `transpiler`. Priorities are given where the code sets them; the default is `Normal`.

Update this file in the same change as any patch, reflection lookup or IL edit.

## Startup and raid flow (`Plugin.cs`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `EFT.TarkovApplication` | `LocalGameMatching` (2 params) | prefix, postfix, finalizer | Loading scope, frame cap, priority |
| `EFT.TarkovApplication` | `NetworkGameMatching` (2 params) | prefix, postfix, finalizer | Loading scope |
| `EFT.TarkovApplication` | `GameReconnect` (5 params) | prefix, postfix, finalizer | Loading scope |
| `EFT.TarkovApplication` | `LoadMapAndData` (4 params) | prefix, postfix, finalizer | Map load scope |
| `EFT.Utilities.ClientMetricsEvents` | constructor | postfix | Metrics hook (`MetricsCreated`) |
| `EFT.Utilities.ClientMetricsEvents` | `SetGameStarted` (0 params) | postfix | Game-started marker (`GameStarted`) |

## Loading priority and scheduling

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `EFT.LoadScenesFromPresetOperation` | `Execute` (two overloads, 7 params) | prefix | Bounded scene activation (`PresetPrefix`) |
| `EFT.LoadScenesFromPresetOperation` | `ParallelLoadCoroutine` (2 params) | prefix, postfix, finalizer | Scheduling (`Scheduling`) |
| `EFT.AssetsManager.AssetsManager` | `LoadScene` (5 params) | prefix | Scene load (`ScenePrefix`) |
| `EFT.BaseLocalGame<EftGamePlayerOwner>` | `SpawnLoot` (1 param, `Task`) | prefix, postfix, finalizer | Loot launch priority (`LootLaunch`) |
| `EFT.ObjectsFactory` | `LoadBundlesAndCreatePools` (6 params; first is `pools`) | prefix, postfix, finalizer | Loot bundle priority (`LootBundles`) |

## Bot profile preload (`BotProfilePreloadDelay`)

Reduces the fixed 500 ms initial batch waits in the bot profile loader to 1 ms.

- Reflects `BotProfileClient.LoadBots`, its state machine `MoveNext`, and private fields `_startProfilesLoaded` and `_backupLoader`.
- Transpiler rewrites the `Task.Delay(int)` call in the state machine. Labels on `CodeInstruction` are preserved.
- Counters: `BotPreloadDelaysReduced`, `BotPreloadDelayNominalSavedMs` (see CHANGELOG 1.1.0).

## Raid job scheduler budget (`RaidJobBudget`)

Caps EFT's job scheduler continuation budget while a raid runs. No Harmony patch; the value is written once per change from `Plugin.Update`. Verified 2026-11-29 on 0.16.9.40743.

- Reflects `Diz.Jobs.JobScheduler.FrameTicks` (public `long` get/set; EFT's loop budget is `FrameTicks / 2`), `Comfort.Common.Singleton<Diz.Jobs.JobScheduler>.Instantiated`/`Instance`.
- Raid gate: `EFT.InGameStatus.InRaid` (static `bool`, set in `TarkovApplication.GamePrepare`, cleared in `OnGameEnd`) and `Singleton<EFT.GameWorld>.Instantiated`, excluding the FTLS loading run (`LoadingPolicy.IsLoading`, ends at `ClientMetricsEvents.SetGameStarted`).
- EFT rewrites `FrameTicks` in `JobScheduler.SetTargetFrameRate` (from `GraphicsSettingsController.ChangeFramerate`); the rewritten value becomes the one restored.

## Bot debug data cache (`BotDebugDataCache`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `DebugBotData` | `Load` (static, 0 params, returns `DebugBotData`) | prefix (`LoadPrefix`, `Priority.Last`, skipping) | Probe `DebugBotData.txt` once per process; skip `Load` while it is absent (native result: null) |

## Job scheduler window log (`SchedulerWindowLog`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `Diz.Jobs.JobScheduler` | `LateUpdate` (0 params) | prefix (`Priority.First`), postfix (`Priority.Last`) | Times the per-frame continuation run; one summary line per busy window under Debug / Logging |

## Audio (`PolicyHooks`, `AudioTranspiler`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `Audio.SpatialSystem.AudioBakeDataReader` | `get_HasReachedMaxIterationsPerFrame` (0 params) | transpiler (`AudioTranspiler`) | Larger reader batches; the batch size is read from `PolicyHooks.EffectiveAudioBatchSize` |

## Background clip loading (`BackgroundClipLoading`)

Writes the native `loadInBackground` flag of an audio clip right before it is played, so a load that the play triggers is asynchronous. Managed signatures verified against EFT 0.16.9.40743 / Unity 2022.3.43f1 (`UnityEngine.AudioModule`, `UnityEngine.CoreModule`) by decompilation; native offsets from `UnityPlayer.dll` with PDB symbols (KB `unityplayer-native/audioclip-lazy-load-blocks-play.md`).

| Target | Members | Kinds | Reached from |
| --- | --- | --- | --- |
| `UnityEngine.AudioSource` | `Play(double)` (private extern instance, `InternalCall`) | prefix (`PlayPrefix`, default priority, non-skipping) | `PlayScheduled(double)`, `PlayDelayed(float)` |
| `UnityEngine.AudioSource` | `PlayHelper(AudioSource, ulong)` (private static extern, `InternalCall`) | prefix (`PlayHelperPrefix`) | `Play()`, `Play(ulong)`, `PlayClipAtPoint` (via `audioSource.Play()`) |
| `UnityEngine.AudioSource` | `PlayOneShotHelper(AudioSource, AudioClip, float)` (private static extern, `InternalCall`) | prefix (`PlayOneShotPrefix`) | both `PlayOneShot` overloads |

- Why these hooks: they are the only managed entry points into `AudioSource::Play`, where Unity calls `SampleClip::LoadAudioData` synchronously when the clip's load state is 0 (Unloaded). A prefix runs after the clip is known and before that call. HarmonyX patches icalls through `NativeDetourMethodPatcher` (KB `modding-platform/harmonyx-patching-behaviour-on-eft-mono.md`), and a native detour is not affected by managed inlining. Plays run at most a few hundred times per second, so the per-play cost is the point: the prefixes only read the clip's `m_CachedPtr` and two native bytes. `__runOriginal` is honoured: when an earlier prefix skipped the play nothing is done.
- Reflected: `UnityEngine.Object.m_CachedPtr` (`IntPtr`, private instance field, `AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>`); `AudioSource.clip` (extern getter, used for the two `AudioSource` hooks); `AudioClip.loadInBackground`, `AudioClip.preloadAudioData` (extern getters, one-time layout and write cross-checks); in debug mode also `AudioClip.loadState`, `name`, `length`, `channels`, `frequency`.
- Native layout of the clip object (Unity `SampleClip`, reached through `m_CachedPtr`), from `UnityPlayer.dll` in this build:
  - `+0x5d`: `loadInBackground` (`AudioClip_Get_Custom_PropLoadInBackground` 0x1d7260). `SampleClip::CalculateFMODMode` (0xbd4b00) adds `FMOD_NONBLOCKING` (0x10000) when it is set.
  - `+0x5c`: `preloadAudioData` (0x1d7120); read only, for the layout cross-check.
  - `+0x44`: tracked-music marker. When non-zero `CalculateFMODMode` ignores `+0x5d` (warns, blocks), so those clips are skipped.
- Eligible clip: `m_CachedPtr != 0`, `+0x44 == 0`, `+0x5d == 0`; the byte is then set to 1. The flag only affects loads that start afterwards; a clip that is already loaded or loading keeps its mode until its data is loaded again.
- Self-check: on the first clip, the managed `loadInBackground` and `preloadAudioData` must agree with raw reads at `+0x5d` and `+0x5c`, and after the first write `loadInBackground` must read `true`; otherwise the feature restores the byte, logs one error and stays off. In the Unity 2022.3.43f1 *Editor* the layout does not match (`+0x5d` reads non-zero while `loadInBackground` is `false`), so the validation harness only checks the consistency of both outcomes.
- Not done: no bulk flagging (for example `Resources.FindObjectsOfTypeAll<AudioClip>()` at raid start). It would allocate an array of every clip and walk all of them, a hitch of its own, and the hooks already flag a clip before its first play.
- Not covered: clips loaded by native code without a managed play (`playOnAwake` sources, `AudioClip.LoadAudioData()` called from script) keep their asset setting.
- Debug (Debug / Logging only): counters of flagged clips, plays per hook and plays at load state `Unloaded`/`Loading`; a summary line at most every 10 s while plays happen, and one rate-limited sample (clip name, length, channels, frequency, `loadInBackground`) per 2 s.
- UNVERIFIED in game: that the three prefixes fire in the player, and that Unity defers a play of a clip that is still loading in the background until the load finishes (not traced natively). The debug summary shows the per-hook play counts and how many plays met an `Unloaded`/`Loading` clip.

## Weapon sound preload (`WeaponSoundPreload`)

Queues the background load of every clip of a weapon when its sound player is initialised. Verified by decompilation against EFT 0.16.9.40743 (module `cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7`, pinned through `SupportedModuleId`). Depends on `BackgroundClipLoading` (see above): a clip is loaded only when `BackgroundClipLoading.Prepare` accepted it, which means the native flag is set and its layout self-check passed. `AudioSource::Play` reaches the same native `SampleClip::LoadAudioData` that `AudioClip.LoadAudioData()` calls, so with the flag set the explicit load behaves like the first play would. Without the flag it would be synchronous, so nothing is loaded then.

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `WeaponSoundPlayer` (global namespace, token `06003F46`, public override of `BaseSoundPlayer.Init`) | `Init(EFT.BifacialTransform)` | postfix (`InitPostfix`, default priority, honours `__runOriginal`) | Preload weapon sounds |

- Why this target: every weapon path reaches it once per component init (`FirearmController.InitSoundPlayer` for the local player and bots, `ObservedPlayerHandsController.CreateObjectItem` for observed players and Fika, the underbarrel container). It runs before `FirearmController.InitSoundPlayer` assigns `IsSilenced`, so silenced and unsilenced banks are both loaded. The method is non-generic.
- Reflected fields (resolved in `Resolve`; a missing or differently typed one throws `MissingFieldException` with the full name; each read through a cached `AccessTools.FieldRefAccess<object, object>`):
  - `WeaponSoundPlayer`: public `Body`, `Tail`, `Doublet`, `BodySilenced`, `TailSilenced`, `DoubletSilenced` (all `EFT.SoundBank`); private `_aimingSoundsBank` (`Audio.Data.SoundBankWithSettings`) and `_verticalMountSounds` (`EFT.SoundBank`).
  - `BaseSoundPlayer`: public `AdditionalSounds` (`List<BaseSoundPlayer.SoundElement>`); `SoundElement.SoundClips` (`AudioClip[]`).
  - `EFT.SoundBank.Environments` (`EFT.EnvironmentVariety[]`), `EnvironmentVariety.Clips` (`EFT.DistanceVarity[]`), `DistanceVarity.Clips` (`AudioClip[]`); `SoundBankWithSettings.Clips` (`List<AudioClip>`). The element types are looked up from the field types, not by name.
- Traversal does not allocate: the element types are classes, so their arrays are read as `object[]`; `AdditionalSounds` is read through `IList`. Each clip costs `Prepare` (field read plus up to three byte reads) and one `loadState` icall; a clip that is not `Unloaded` is skipped. Pooled components that are re-initialised repeat this walk and find everything loaded.
- Debug (Debug / Logging only): counters of weapons initialised, clips seen and clips queued, a summary line at most every 10 s, and one rate-limited sample per 2 s with the component's GameObject name, its clip count and how many were newly queued.
- UNVERIFIED in game: that the explicit `AudioClip.LoadAudioData()` is asynchronous after the flag is set (the KB note derives the async flag of `LoadBaseSound` from the tracker/stream bits, not `+0x5d`; the plays' load path is the same call, but that is not traced for an explicit load). If it turns out synchronous, the stall moves from the first shot to the weapon draw.

## Memory diagnostics (`InGameMemoryManagement`, `MemoryTranspiler`, `PolicyHooks.MeasureMemory`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `InGameMemoryManagement` | `GetTotalAllocatedMemoryGB` (0 params) | native measure | Non-collecting diagnostic query |
| `InGameMemoryManagement` | `Collect` (5 params) | transpiler (`MemoryTranspiler`) | Non-collecting diagnostic query; the native call to `MeasureMemory` replaces the collecting one |

## Scene bundles and bounded scenes

- `SceneBundleHooks`:
  - Reflects `EFT.AssetsManager.BundlesManager`: `LoadBundleAsync(string, bool)`, properties `DownloadingUrl` and `Manifest`, fields `_bundles` and `_loadBundleOperations`. Also reflects `SPT.Custom.Utils.BundleManager.Bundles`.
  - Reflects `EFT.AssetsManager.AssetsManager+LoadSceneOperation`: declared method `Coroutine` (6 params) and its `MoveNext` state machine (transpiler at `Priority.Last`). The `sceneName` field is read from the coroutine's declaring type.
  - Feature: Skip Built-In Scene Bundle Probes.
- `BoundedScenes`:
  - Patches `EFT.LoadScenesFromPresetOperation.DirectLoadCoroutine` (prefix).
  - Reflects `EFT.AssetsManager.IAssetsManager`, `EFT.ResourceKey`, `EFT.AssetsManager.LoadSceneOperation`, `EFT.AssetsManagerExtension.LoadScene`. Field access is compiled with `Expression`.
  - Feature: Bounded As-Ready Scene Activation, Scene In-Flight Limit.

## Streamable bundle redirection (`StreamingBundlePatch`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `UnityEngine.AssetBundle` | `LoadFromFileAsync(string)` | prefix at `Priority.Last` | Streamable texture index substitution. Runs after Rupture's `ClothingBundleHooks` prefix, which returns `false` for staged bundles. |

Startup gate (`Plugin.PumpStreamableGate`, `GameMipStreaming`; verified against EFT 0.16.9.40743): the patch and its background index scan are armed only after EFT has loaded its settings, and not at all when

- BepInEx has loaded `com.fika.headless` (soft dependency for load order only; Fika.Headless's `SettingsPatch` sets `MipStreaming` to false), or
- the loaded setting is false: `Comfort.Common.Singleton<EFT.Settings.SettingsManager>.Instance.Graphics` (field) `.Settings` (field on `SettingsManager.SettingsWithProvider<GraphicsSettingsGroup>`) `.MipStreaming` (`Bsg.GameSettings.GameSetting<bool>` field on `EFT.Settings.Graphics.GraphicsSettingsGroup`) `.Value`. `Plugin.Update` polls `Singleton<SettingsManager>.Instantiated` until it is true; `SettingsManager.InstantiateSingleton` creates the singleton only after `Load`, so the value is the loaded one.

The live object is read instead of `Graphics.ini` because SPT's `SaveSettingsToSptFolderPatch` (SPT.Custom) redirects `SettingsManager.SettingsFolderPath` to `SPT_Runtime/user/sptSettings`; the `%APPDATA%` file is the live EFT client's. EFT applies a changed `MipStreaming` live (`GraphicsSettingsController` binding → `QualitySettings.streamingMipmapsActive`), but the gate decides once per process, so item textures are marked only after a restart.

## Spawn zones (`SpawnZoneHooks`)

| Target | Members | Kinds | Feature |
| --- | --- | --- | --- |
| `EFT.Game.Spawning.SpawnPointsCollection` | `CreateFromScene` (2 params), `FixSpawns` (4 params; `zones` is `BotZone[]`) | prefix, postfix | Scoped spawn zone lookup |
| `EFT.Game.Spawning.SpawnPointMarker` | `Create` (2 params; `GameObject`) | transpiler | Replaces the native `FindUnityObjectsOfType<BotZone>()` call with the scoped lookup (`FindZones`) |

## Mip streaming

### Decal result synchronization (`DecalResultSynchronization`)

- `TextureQuadTree`: `UpdateTextureRequestedMipMapLevel` (0 params) prefix/finalizer/transpiler (reader guard); `WorkThread(object)` transpiler (worker guard).
- Field refs by name: `updatedDuringFrame`, `requestedMipMapLevel`, `pixelsHBuf`, `pixelsVBuf`, `closestDist`.
- Feature: Synchronize Decal Results.

### Decal texture-array resync (`DecalTextureArrayResync`)

- `StaticDeferredDecalDrawInstance`: field `_materials`; `CreateTextureArray`.
- Feature: Resync Decal Texture Arrays.

### Decal mip probes (`DecalMipProbe`, diagnostic)

- `StaticDeferredDecalRenderer`: `UpdateBuffer(Camera)` (prefix/finalizer), `UpdateInstancesBuffers` (prefix/finalizer).
- `StaticDeferredDecalDrawInstance`: `UpdateBuffers` (postfix).
- `TextureQuadTree`: `UpdateTextureRequestedMipMapLevel` (prefix/postfix/finalizer); fields `_texture`, `_results`, `DropResultsAfterFramesCount`, `MipOffset`, `updateParamsLock`, `_updateParams`, `ThreadResults` nested type, and `WorkThread`.
- Used only when Write Hideout Research Reports is on.

### Hideout decal probes (`HideoutDecalProbes`, diagnostic)

- `TextureQuadTree`: `Dispose()` (transpiler; `Monitor.Enter/Exit` and `Thread.Join` are rewritten to probe calls); `WorkThread(object)` (prefix/finalizer/transpiler). Field `_trees` (count property), `_workThreads`, `_terminateToken`.
- Used only when Write Hideout Research Reports is on.

### Texture worker teardown (`TextureWorkerTeardown`)

- `StaticDeferredDecalRenderer.ClearTree` (0 params): prefix at `Priority.Last`, transpiler (`GuardClearTree`).
- Fields: `_texturesQuadTrees` (renderer); `_trees` (HashSet of `TextureQuadTree`), `_workThreads` (`Thread`), `_terminateTokenSource`, `_terminateToken` (`TextureQuadTree`).
- Feature: Stop Texture Worker Before Teardown.

### Icon mip lifetimes (`IconMipLifetime`)

- `ItemIconCreator`: fields `requests` (int), `mipBudget` (float); `RenderModel` (2 params; prefix/postfix/finalizer); `RequestMipZero` (1 param); `ResetRequestedMip`.
- `EFT.PlayerIcons.PlayerIconCreator`: `RenderModel` (2 params); `CompleteRender`, `WaitForRender` (postfix); field `_containerIsBusy`.
- `IconCreatorGraphicsSettings`: fields `_requests`, `_mipBudget`, `_textures2d`; `RequestMipZero`, `RequestMipZeroFast` (prefix); `Prepare`, `Restore` (prefix).
- `EFT.Settings.Graphics.GraphicsSettingsController`: `IncreaseMemoryBudgetForIcon`, `RestoreMemoryBudget` (prefix); `RefreshStreamingMemoryBudget` (postfix); static fields `MipStreamingMemoryBudget` (float), `StreamingMipmapsMaxLevelReduction` (int).
- `EFT.CameraControl.CameraManager`: `IncreaseStreamingMipMapBias` (prefix); static `instance`; field `_streamingController`.
- `IconCreatorBase<Item, ItemIcon>` (closed base of `ItemIconCreator`): fields `_memoryCacheIndex` (`Dictionary<int, ItemIcon>`), `_isIconCreating` (bool); `CaptureSpriteOfModel` (3 params; prefix, postfix, finalizer). The method lives on a generic base, so the patch applies to the shared reference-type code; both hooks act only for the item creator of the current render scope.
- `IconCreatorBase<Item, ItemIcon>.RenderModelResult`: field `sprite` (`Sprite`).
- `IconsHash.GetItemHash(Item)` (static, int); `ItemIcon.Sprite` (property); `EFT.InventoryLogic.Item.Prefab` (`ResourceKey`, field `path`).
- Icon mip requests target `Texture2D.activeMipmapLimit` (clamped to the mip chain) instead of EFT's mip 0, for requested and minimum levels; cleanup restores only values that still equal the level this render wrote.
- Recovery (verified against EFT 0.16.9.40743): destroyed textures count as loaded during the mip wait; a render that fails or returns no sprite removes its own sprite-less `_memoryCacheIndex` entry (only if still the same object); a throwing capture inside a cache fill clears `_isIconCreating`. With Debug / Logging, renders running longer than 10 s are reported once with their stage, and item render stage timings are summarised once a batch of renders drains (at most every 5 s while renders continue).
- Feature: Release Icon Mip Requests.

### Icon mip probes (`IconMipProbe`, diagnostic)

- `ItemIconCreator`, `IconCreatorGraphicsSettings`, `EFT.PlayerIcons.PlayerIconCreator`: `RequestMipZero` and `RequestMipZeroFast` prefixes and render-start probes, registered by `HideoutResearch` (see the table in the Hideout research section). Diagnostic only; used when Write Hideout Research Reports is on.

### Mip budget accounting (`MipBudgetAccounting`)

- `EFT.Settings.Graphics.GraphicsSettingsController`: static field `MipStreamingMemoryBudget`; `RefreshStreamingMemoryBudget(Vector4, int?)` postfix at `Priority.Last`.
- Features: Account For Nonstreaming Textures, Streaming Budget Override (`BaseBudget` stays EFT's selected value; `EffectiveBudget` is the override when it is above 0).

### Streaming budget measurement (`StreamingBudgetGame`)

No patches; every member is bound once at startup (EFT 0.16.9.40743) and read on the main thread.

| Target | Member | Use |
| --- | --- | --- |
| `EFT.CameraControl.CameraManager` | static field `instance` (not the `Instance` property, which creates a manager when none exists) | The manager whose `_vramWrapper` is set by `SetCamera`; null means no sample |
| `EFT.CameraControl.CameraManager` | `GetVRamUsage(out ulong totalVRam, out ulong localBudget, out ulong localCurrentUsage)` | DXGI VRAM query, bound as a closed delegate and rebuilt only when `instance` changes. Returns zeros when `_vramWrapper` is null, which the measurement treats as unavailable |
| `EFT.InGameStatus` | static bool `InRaid` | Set in `TarkovApplication.GamePrepare`, cleared in `OnGameEnd`; also true while the raid loads |
| `Comfort.Common.Singleton<EFT.GameWorld>` | static `Instantiated`, `Instance` | Together with `InRaid`: a raid with a live world |
| `EFT.GameWorld` | `LocationId` (string) | Map name for the result; falls back to the active scene name when empty |
| `EFT.Settings.Graphics.GraphicsSettingsController` | static float `MipStreamingMemoryBudget` | EFT's selected map budget when accounting is not active |

Unity counters read per sample: `Texture.desiredTextureMemory`, `nonStreamingTextureMemory`, `currentTextureMemory`; `QualitySettings.streamingMipmapsActive`.

### Mip residency policy (`MipResidencyPolicy`)

- `GraphicsSettingsController.RefreshStreamingMemoryBudget`: transpiler (`Guard`) and postfix (`Refreshed`).
- Uses `Texture.set_streamingTextureDiscardUnusedMips` for Retain Unused Streamed Mips.

### Texture quality with streaming (`TextureQualityWithStreaming`, experimental)

- `EFT.Settings.Graphics.GraphicsSettingsController.ChangeTexturesQuality(bool, int)`: postfix.
- `EFT.Settings.Graphics.GraphicsSettingsGroup.TextureQualityToMipBias(int)`: read for the mip-bias calculation.
- Feature: Apply Texture Quality With Streaming.

## Hideout research (`HideoutResearch`, diagnostic)

Active only when **Debug / Write Hideout Research Reports** is on and the game is restarted.

| Target | Members | Kinds | Probe key |
| --- | --- | --- | --- |
| `EFT.TarkovApplication` | nested `HideoutController` | (reflection) | — |
| `EFT.Hideout.HideoutRepresentation` | `SetHideoutData` (2 params) | prefix/postfix | `hideout.apply-data-customization` |
| `EFT.ClientBackendSession` | `FlushOperationQueue` (0 params) | prefix/postfix | `backend.flush-operations` |
| `EFT.ModernLoadScenesFromPreset` | (scene load) | prefix/postfix | — |
| `EFT.BaseLocalGame<EFT.HideoutPlayerOwner>` | (hideout game) | prefix/postfix | — |
| `EFT.HideoutGame` | `vmethod_3` (18 params) | prefix/postfix | `hideout.player-create` |
| `EFT.ObjectsFactory` | `LoadBundlesAndCreatePools` (6 params) | prefix/postfix | `resources.bundles-pools` |
| `ItemIconCreator` | `RequestMipZero` (1), `RenderModel` (2, start) | prefix, postfix | `icons.item-mip-zero`, `icons.item-render` |
| `EFT.PlayerIcons.PlayerIconCreator` | `RenderModel` (2, start) | prefix, postfix | `icons.player-render` |
| `IconCreatorGraphicsSettings` | `RequestMipZero` (1), `RequestMipZeroFast` (1) | prefix, postfix | `icons.player-mip-zero`, `icons.player-mip-zero-fast` |
| `EFT.Hideout.HideoutAreaStashController` | `UpdateStash` (1) | prefix/postfix | `customization.update-stash` |
| `EFT.Hideout.HideoutCustomizationItemsInstaller` | (install) | prefix/postfix | — |
| `StaticDeferredDecalRenderer` | (decal renderer) | prefix/postfix | — |
| `TextureQuadTree` | `Dispose` (0) | prefix/postfix | `decals.texture-tree.dispose` |
| `StaticDeferredDecalQuadTree` | `Dispose` (0) | prefix/postfix | `decals.render-tree.dispose` |
| `StaticDeferredDecalDrawInstance` | (draw) | prefix/postfix | — |
| `UnityEngine.SceneManagement.SceneManager` | `LoadSceneAsync(string, LoadSceneMode)` | prefix/postfix | — |

Patched through `Hook(...)` with prefix at `Priority.First` and postfix or finalizer at `Priority.Last`. Probe names and parameter counts above come from the `Add(...)` calls in `HideoutResearch.cs`.

## Validation harness

`tests/FuckThisLoadingScreen.Validation/` (run by `scripts/Test.ps1`) is the Unity 2022.3.43f1 batch harness. It checks the game signatures and runtime behaviour that the patches above depend on; it does not install into the game.

## Not verified in this pass

- `LoadingFrameCap` (`Loading Frame Cap Override`, `Loading Frame Limit`): patch targets not re-read per file in this pass.
- `PolicyHooks` (`AccessTools.Method` for `AssetBundle` and `AudioBakeData` calls): listed only where the grep showed a call site.
- `SceneBundleHooks.Bind` and the `LoadSceneOperation` coroutine signature: confirmed by name, not by IL.
- Rupture `ClothingBundleHooks.Install` (in the Rupture repository, `src/Rupture/Clothing/`) patches the same `LoadFromFileAsync(string)` overload with the default priority. Its prefix returns `false` for staged bundles.
