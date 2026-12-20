using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Knife.DeferredDecals;
using MeshCombineStudio;
using UltimateWater;
using UltimateWater.Internal;
using UnityEngine;
using UnityEngine.AzureSky;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;
using LightmapSettings = UnityEngine.LightmapSettings;

namespace RaftDedicated
{
    /// <summary>
    /// CPU and memory optimizations for headless dedicated server mode.
    /// Completely inactive when -dedicated / RAFT_DEDICATED=1 is not set.
    /// Preserves all physics, colliders, buoyancy (CPU wave spectrum), AI, quests, and saves.
    /// </summary>
    [HarmonyPatch]
    public static class HeadlessPerformancePatches
    {
        private static bool IsActive => Plugin.ServerConfig != null && Plugin.ServerConfig.Enabled;
        private static bool LowMemory => IsActive && Plugin.ServerConfig.LowMemoryMode;

        /// <summary>
        /// Updated on the main thread so background UltimateWater threads can sleep without touching UnityEngine.Time.
        /// </summary>
        public static volatile bool IsSimulationPaused;

        private static DateTime _lastMemoryTrimUtc = DateTime.MinValue;
        private static int _strippedLandmarkCount;
        private static int _skippedMeshCombiners;

        // Cached reflection accessors for UltimateWater.Internal.WaterAsynchronousTasks
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, bool> F_WaterRun =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, bool>("_Run");
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, List<WaterSample>> F_WaterComputations =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, List<WaterSample>>("_Computations");
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, int> F_WaterComputationIndex =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, int>("_ComputationIndex");
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, List<WaterTileSpectrum>> F_WaterFFTSpectra =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, List<WaterTileSpectrum>>("_FFTSpectra");
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, int> F_WaterFFTSpectrumIndex =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, int>("_FFTSpectrumIndex");
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, float> F_WaterFFTTimeStep =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, float>("_FFTTimeStep");
        private static readonly AccessTools.FieldRef<WaterAsynchronousTasks, Exception> F_WaterThreadException =
            AccessTools.FieldRefAccess<WaterAsynchronousTasks, Exception>("_ThreadException");

        private static readonly Action<WaterSample, bool> M_WaterSampleComputationStep =
            CreateWaterSampleDelegate();

        private static Action<WaterSample, bool> CreateWaterSampleDelegate()
        {
            var mi = AccessTools.Method(typeof(WaterSample), "ComputationStep", new[] { typeof(bool) });
            if (mi == null) return null;
            return (Action<WaterSample, bool>)Delegate.CreateDelegate(typeof(Action<WaterSample, bool>), mi);
        }

        /// <summary>
        /// Enforces minimal rendering/texture/shadow quality settings for headless mode to minimize RAM and CPU.
        /// </summary>
        public static void ApplyHeadlessQualitySettings()
        {
            if (!LowMemory) return;

            try
            {
                if (QualitySettings.GetQualityLevel() != 0)
                    QualitySettings.SetQualityLevel(0, false);

                QualitySettings.masterTextureLimit = 4;
                QualitySettings.shadows = ShadowQuality.Disable;
                QualitySettings.shadowCascades = 0;
                QualitySettings.shadowDistance = 0f;
                QualitySettings.antiAliasing = 0;
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
                QualitySettings.realtimeReflectionProbes = false;
                QualitySettings.softParticles = false;
                QualitySettings.pixelLightCount = 0;
                QualitySettings.lodBias = 0.01f;
                QualitySettings.skinWeights = SkinWeights.OneBone;
                QualitySettings.particleRaycastBudget = 0;
                QualitySettings.asyncUploadBufferSize = 2;
                QualitySettings.vSyncCount = 0;

                SkyManager.ReflectionMode = ReflectionType.None;
                Cheat.ForceReflectionsOff = true;

                var activeScene = SceneManager.GetActiveScene();
                if (activeScene.IsValid() && activeScene.isLoaded
                    && LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 0)
                    LightmapSettings.lightmaps = Array.Empty<LightmapData>();

                if (WaterQualitySettings.Instance != null && WaterQualitySettings.Instance.GetQualityLevel() != 0)
                    WaterQualitySettings.Instance.SetQualityLevel(0);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[Perf] Partial ApplyHeadlessQualitySettings warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Disables pure render-only components on a hierarchy without destroying them (avoiding NREs in game scripts).
        /// Preserves all Colliders, TerrainColliders, Rigidbodies, NavMesh, AI, Quest and Network components.
        /// </summary>
        public static void StripVisualComponents(GameObject root)
        {
            if (!LowMemory || root == null) return;

            try
            {
                var renderers = root.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] != null)
                        renderers[i].enabled = false;
                }

                var lights = root.GetComponentsInChildren<Light>(true);
                for (int i = 0; i < lights.Length; i++)
                {
                    if (lights[i] != null)
                        lights[i].enabled = false;
                }

                var probes = root.GetComponentsInChildren<ReflectionProbe>(true);
                for (int i = 0; i < probes.Length; i++)
                {
                    if (probes[i] != null)
                        probes[i].enabled = false;
                }

                var lods = root.GetComponentsInChildren<LODGroup>(true);
                for (int i = 0; i < lods.Length; i++)
                {
                    if (lods[i] != null)
                        lods[i].enabled = false;
                }

                var particles = root.GetComponentsInChildren<ParticleSystem>(true);
                for (int i = 0; i < particles.Length; i++)
                {
                    var ps = particles[i];
                    if (ps == null) continue;
                    ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    var emission = ps.emission;
                    emission.enabled = false;
                    var main = ps.main;
                    main.maxParticles = 0;
                }

                var terrains = root.GetComponentsInChildren<Terrain>(true);
                for (int i = 0; i < terrains.Length; i++)
                {
                    var t = terrains[i];
                    if (t == null) continue;
                    t.drawHeightmap = false;
                    t.drawTreesAndFoliage = false;
                    t.detailObjectDistance = 0f;
                    t.treeDistance = 0f;
                    t.basemapDistance = 0f;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[Perf] StripVisualComponents warning on '{root.name}': {ex.Message}");
            }
        }

        /// <summary>
        /// Strips render-only components on all root objects of the active scene and clears lightmaps.
        /// </summary>
        public static void StripSceneVisuals(Scene scene)
        {
            if (!LowMemory || !scene.IsValid() || !scene.isLoaded) return;

            try
            {
                var roots = scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                    StripVisualComponents(roots[i]);

                if (LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 0)
                    LightmapSettings.lightmaps = Array.Empty<LightmapData>();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[Perf] StripSceneVisuals warning on '{scene.name}': {ex.Message}");
            }
        }

        /// <summary>
        /// Safely unloads GPU-only / non-gameplay native assets (non-readable Texture2D/Cubemap, AudioClip,
        /// and non-collider visual Meshes) while strictly preserving every MeshCollider mesh and readable asset.
        /// </summary>
        public static void UnloadVisualAssets()
        {
            if (!LowMemory) return;

            int unloadedTextures = 0;
            int unloadedCubemaps = 0;
            int unloadedAudio = 0;
            int unloadedMeshes = 0;

            try
            {
                // 1. Whitelist every mesh used by any MeshCollider (including inactive landmarks)
                var colliderMeshes = new HashSet<Mesh>();
                var colliders = Resources.FindObjectsOfTypeAll<MeshCollider>();
                for (int i = 0; i < colliders.Length; i++)
                {
                    var mc = colliders[i];
                    if (mc != null && mc.sharedMesh != null)
                        colliderMeshes.Add(mc.sharedMesh);
                }

                // 2. Dereference visual-only MeshFilters on landmark scenes (never touch MeshColliders or prefabs)
                int sceneCount = SceneManager.sceneCount;
                for (int s = 0; s < sceneCount; s++)
                {
                    var scene = SceneManager.GetSceneAt(s);
                    if (!scene.IsValid() || !scene.isLoaded) continue;
                    bool isMainOrMenu = scene.name == Raft_Network.GameSceneName || scene.name == Raft_Network.MenuSceneName;
                    if (isMainOrMenu) continue;

                    var roots = scene.GetRootGameObjects();
                    for (int r = 0; r < roots.Length; r++)
                    {
                        var filters = roots[r].GetComponentsInChildren<MeshFilter>(true);
                        for (int i = 0; i < filters.Length; i++)
                        {
                            var mf = filters[i];
                            if (mf != null && mf.sharedMesh != null && !colliderMeshes.Contains(mf.sharedMesh))
                                mf.sharedMesh = null;
                        }

                        var skinned = roots[r].GetComponentsInChildren<SkinnedMeshRenderer>(true);
                        for (int i = 0; i < skinned.Length; i++)
                        {
                            var smr = skinned[i];
                            if (smr != null && smr.sharedMesh != null && !colliderMeshes.Contains(smr.sharedMesh))
                                smr.sharedMesh = null;
                        }
                    }
                }

                // 3. Unload non-readable GPU-only Texture2Ds (cannot be read by C# gameplay code)
                var textures = Resources.FindObjectsOfTypeAll<Texture2D>();
                for (int i = 0; i < textures.Length; i++)
                {
                    var tex = textures[i];
                    if (tex == null || tex.isReadable) continue;
                    if (tex.width < 32 && tex.height < 32) continue;
                    Resources.UnloadAsset(tex);
                    unloadedTextures++;
                }

                // 4. Unload non-readable Cubemaps
                var cubemaps = Resources.FindObjectsOfTypeAll<Cubemap>();
                for (int i = 0; i < cubemaps.Length; i++)
                {
                    var cube = cubemaps[i];
                    if (cube == null || cube.isReadable) continue;
                    Resources.UnloadAsset(cube);
                    unloadedCubemaps++;
                }

                // 5. Unload Unity AudioClips (headless server has no audio output)
                var clips = Resources.FindObjectsOfTypeAll<AudioClip>();
                for (int i = 0; i < clips.Length; i++)
                {
                    var clip = clips[i];
                    if (clip == null) continue;
                    Resources.UnloadAsset(clip);
                    unloadedAudio++;
                }

                // 6. Unload non-readable visual-only Meshes not referenced by any MeshCollider
                var meshes = Resources.FindObjectsOfTypeAll<Mesh>();
                for (int i = 0; i < meshes.Length; i++)
                {
                    var mesh = meshes[i];
                    if (mesh == null || mesh.isReadable || colliderMeshes.Contains(mesh)) continue;
                    Resources.UnloadAsset(mesh);
                    unloadedMeshes++;
                }

                Plugin.Log?.LogInfo(
                    $"[Perf] Unloaded visual assets: Tex2D={unloadedTextures}, Cubemap={unloadedCubemaps}, " +
                    $"AudioClip={unloadedAudio}, VisualMesh={unloadedMeshes} (ProtectedColliderMeshes={colliderMeshes.Count})");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[Perf] UnloadVisualAssets warning: {ex.Message}");
            }
        }

        /// <summary>
        /// Returns a concise Unity/Mono native memory breakdown for the 'mem' RCON command.
        /// </summary>
        public static string GetMemoryBreakdownReport()
        {
            const double MB = 1024.0 * 1024.0;
            long ws = 0;
            try { ws = Process.GetCurrentProcess().WorkingSet64; } catch { }
            long unityAlloc = Profiler.GetTotalAllocatedMemoryLong();
            long unityRes = Profiler.GetTotalReservedMemoryLong();
            long monoUsed = Profiler.GetMonoUsedSizeLong();
            long monoHeap = Profiler.GetMonoHeapSizeLong();

            double SumType<T>(out int count) where T : UnityEngine.Object
            {
                var arr = Resources.FindObjectsOfTypeAll<T>();
                count = arr.Length;
                long bytes = 0;
                for (int i = 0; i < arr.Length; i++)
                {
                    if (arr[i] != null)
                        bytes += Profiler.GetRuntimeMemorySizeLong(arr[i]);
                }
                return bytes / MB;
            }

            double texMb = SumType<Texture2D>(out int texCount);
            double meshMb = SumType<Mesh>(out int meshCount);
            double audioMb = SumType<AudioClip>(out int audioCount);
            double animMb = SumType<AnimationClip>(out int animCount);
            double matMb = SumType<Material>(out int matCount);
            double shaderMb = SumType<Shader>(out int shaderCount);
            double terrainMb = SumType<UnityEngine.TerrainData>(out int terrainCount);

            return $"Memory Breakdown:\n" +
                   $"  Process WorkingSet: {ws / MB:F0} MB | Unity Alloc: {unityAlloc / MB:F0} MB / Reserved: {unityRes / MB:F0} MB\n" +
                   $"  Mono Used: {monoUsed / MB:F0} MB / Heap: {monoHeap / MB:F0} MB | GC: {GC.GetTotalMemory(false) / MB:F0} MB\n" +
                   $"  Texture2D:     {texMb:F1} MB ({texCount})\n" +
                   $"  Mesh:          {meshMb:F1} MB ({meshCount})\n" +
                   $"  AudioClip:     {audioMb:F1} MB ({audioCount})\n" +
                   $"  AnimationClip: {animMb:F1} MB ({animCount})\n" +
                   $"  TerrainData:   {terrainMb:F1} MB ({terrainCount})\n" +
                   $"  Material:      {matMb:F1} MB ({matCount})\n" +
                   $"  Shader:        {shaderMb:F1} MB ({shaderCount})";
        }

        /// <summary>
        /// Unloads unused Unity native assets and triggers managed GC, throttled to prevent stalls.
        /// </summary>
        public static void RequestMemoryTrim(string reason, bool force = false)
        {
            if (!IsActive || !Plugin.ServerConfig.IdleGcEnabled) return;

            DateTime now = DateTime.UtcNow;
            if (!force && (now - _lastMemoryTrimUtc).TotalSeconds < 300.0)
                return;

            _lastMemoryTrimUtc = now;
            try
            {
                var activeScene = SceneManager.GetActiveScene();
                if (LowMemory && activeScene.IsValid() && activeScene.isLoaded
                    && LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 0)
                    LightmapSettings.lightmaps = Array.Empty<LightmapData>();

                if (LowMemory)
                    UnloadVisualAssets();

                Resources.UnloadUnusedAssets();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                Plugin.Log?.LogInfo($"[Perf] Memory trim triggered ({reason}). StrippedLandmarks={_strippedLandmarkCount}, SkippedMeshCombiners={_skippedMeshCombiners}");
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[Perf] Memory trim warning: {ex.Message}");
            }
        }

        // =========================================================================
        // 1. CRITICAL CPU FIX: UltimateWater background busy-wait spin loops
        // =========================================================================

        /// <summary>
        /// Replaces WaterAsynchronousTasks.RunSamplingTask which otherwise spins at 100% of a CPU core
        /// 24/7 whenever _Computations.Count > 0 (even after all WaterSamples finish or Time.timeScale == 0).
        /// </summary>
        [HarmonyPatch(typeof(WaterAsynchronousTasks), "RunSamplingTask")]
        [HarmonyPrefix]
        private static bool WaterAsynchronousTasks_RunSamplingTask_Prefix(WaterAsynchronousTasks __instance)
        {
            if (!IsActive || M_WaterSampleComputationStep == null) return true;

            try
            {
                ref bool run = ref F_WaterRun(__instance);
                List<WaterSample> computations = F_WaterComputations(__instance);
                ref int compIndex = ref F_WaterComputationIndex(__instance);

                bool didWorkInSweep = false;

                while (run)
                {
                    if (IsSimulationPaused)
                    {
                        didWorkInSweep = false;
                        Thread.Sleep(50);
                        continue;
                    }

                    WaterSample sample = null;
                    bool wrapped = false;

                    lock (computations)
                    {
                        int count = computations.Count;
                        if (count != 0)
                        {
                            if (compIndex >= count)
                            {
                                compIndex = 0;
                                wrapped = true;
                            }
                            sample = computations[compIndex++];
                            if (compIndex >= count)
                            {
                                compIndex = 0;
                                wrapped = true;
                            }
                        }
                    }

                    if (sample == null)
                    {
                        didWorkInSweep = false;
                        Thread.Sleep(15);
                        continue;
                    }

                    if (!sample.Finished)
                    {
                        lock (sample)
                        {
                            if (!sample.Finished)
                            {
                                M_WaterSampleComputationStep(sample, false);
                                didWorkInSweep = true;
                            }
                        }
                    }

                    if (wrapped)
                    {
                        if (!didWorkInSweep)
                            Thread.Sleep(8);
                        didWorkInSweep = false;
                    }
                }
            }
            catch (Exception ex)
            {
                F_WaterThreadException(__instance) = ex;
            }

            return false;
        }

        /// <summary>
        /// Throttles WaterAsynchronousTasks.RunFFTTask when simulation is paused and reduces idle polling wakeups
        /// from 333 Hz (3ms sleep) to ~66 Hz (15ms sleep) while preserving full 0.2s CPU FFT wave physics.
        /// </summary>
        [HarmonyPatch(typeof(WaterAsynchronousTasks), "RunFFTTask")]
        [HarmonyPrefix]
        private static bool WaterAsynchronousTasks_RunFFTTask_Prefix(WaterAsynchronousTasks __instance)
        {
            if (!IsActive) return true;

            try
            {
                ref bool run = ref F_WaterRun(__instance);
                List<WaterTileSpectrum> fftSpectra = F_WaterFFTSpectra(__instance);
                ref int fftIndex = ref F_WaterFFTSpectrumIndex(__instance);
                ref float fftTimeStep = ref F_WaterFFTTimeStep(__instance);

                var cpuFFT = new CpuFFT();
                var stopwatch = new Stopwatch();
                bool slowedOnce = false;

                while (run)
                {
                    if (IsSimulationPaused)
                    {
                        stopwatch.Reset();
                        Thread.Sleep(100);
                        continue;
                    }

                    WaterTileSpectrum tile = null;
                    lock (fftSpectra)
                    {
                        if (fftSpectra.Count != 0)
                        {
                            if (fftIndex >= fftSpectra.Count)
                                fftIndex = 0;

                            if (fftIndex == 0)
                            {
                                if ((float)stopwatch.ElapsedMilliseconds > fftTimeStep * 900f)
                                {
                                    if (slowedOnce)
                                        fftTimeStep += 0.05f;
                                    else
                                        slowedOnce = true;
                                }
                                else
                                {
                                    slowedOnce = false;
                                    if (fftTimeStep > 0.2f)
                                        fftTimeStep -= 0.001f;
                                }
                                stopwatch.Reset();
                                stopwatch.Start();
                            }

                            tile = fftSpectra[fftIndex++];
                        }
                    }

                    if (tile == null)
                    {
                        stopwatch.Reset();
                        Thread.Sleep(25);
                        continue;
                    }

                    bool didWork = false;
                    SpectrumResolver resolver = tile.WindWaves?.SpectrumResolver;
                    if (resolver == null)
                    {
                        Thread.Sleep(15);
                        continue;
                    }

                    int recentIdx = tile.RecentResultIndex;
                    int prevIdx = (recentIdx + 2) % tile.ResultsTiming.Length;
                    int nextIdx = (recentIdx + 1) % tile.ResultsTiming.Length;
                    float recentTime = tile.ResultsTiming[recentIdx];
                    float prevTime = tile.ResultsTiming[prevIdx];
                    float nextTime = tile.ResultsTiming[nextIdx];
                    float lastFrameTime = resolver.LastFrameTime;

                    if (prevTime <= lastFrameTime || nextTime > lastFrameTime)
                    {
                        float loopDuration = tile.WindWaves.LoopDuration;
                        float targetTime = loopDuration != 0f
                            ? Mathf.Round((recentTime % loopDuration + 0.2f) / 0.2f) * 0.2f
                            : (!(nextTime > lastFrameTime)
                                ? Mathf.Max(recentTime, lastFrameTime) + fftTimeStep
                                : lastFrameTime + fftTimeStep);

                        if (targetTime != nextTime)
                        {
                            cpuFFT.Compute(tile, targetTime, nextIdx);
                            tile.ResultsTiming[nextIdx] = targetTime;
                            didWork = true;
                        }
                        tile.RecentResultIndex = nextIdx;
                    }

                    if (!didWork)
                    {
                        stopwatch.Reset();
                        Thread.Sleep(15);
                    }
                }
            }
            catch (Exception ex)
            {
                F_WaterThreadException(__instance) = ex;
            }

            return false;
        }

        // =========================================================================
        // 2. GPU Water Spectrum Blits (eliminates 377+ Graphics.Blit errors & RTs)
        //    SpectrumResolverCPU (buoyancy/waves) remains 100% intact.
        // =========================================================================

        [HarmonyPatch(typeof(SpectrumResolver), "RenderTotalOmnidirectionalSpectrum")]
        [HarmonyPrefix]
        private static bool SpectrumResolver_RenderTotalOmnidirectionalSpectrum_Prefix()
        {
            return !IsActive;
        }

        [HarmonyPatch(typeof(SpectrumResolver), "RenderDirectionalSpectrum")]
        [HarmonyPrefix]
        private static bool SpectrumResolver_RenderDirectionalSpectrum_Prefix()
        {
            return !IsActive;
        }

        [HarmonyPatch(typeof(SpectrumResolver), nameof(SpectrumResolver.RenderHeightSpectrumAt))]
        [HarmonyPrefix]
        private static bool SpectrumResolver_RenderHeightSpectrumAt_Prefix(ref Texture __result)
        {
            if (!IsActive) return true;
            __result = null;
            return false;
        }

        [HarmonyPatch(typeof(SpectrumResolver), nameof(SpectrumResolver.RenderNormalsSpectrumAt))]
        [HarmonyPrefix]
        private static bool SpectrumResolver_RenderNormalsSpectrumAt_Prefix(ref Texture __result)
        {
            if (!IsActive) return true;
            __result = null;
            return false;
        }

        [HarmonyPatch(typeof(SpectrumResolver), nameof(SpectrumResolver.RenderDisplacementsSpectraAt))]
        [HarmonyPrefix]
        private static bool SpectrumResolver_RenderDisplacementsSpectraAt_Prefix(out Texture height, out Texture displacement)
        {
            height = null;
            displacement = null;
            return !IsActive;
        }

        [HarmonyPatch(typeof(SpectrumResolver), nameof(SpectrumResolver.RenderCompleteSpectraAt))]
        [HarmonyPrefix]
        private static bool SpectrumResolver_RenderCompleteSpectraAt_Prefix(out Texture height, out Texture normal, out Texture displacement)
        {
            height = null;
            normal = null;
            displacement = null;
            return !IsActive;
        }

        // =========================================================================
        // 3. CRITICAL MEMORY FIX: Skip visual-only MeshCombiner across 38 landmarks
        // =========================================================================

        [HarmonyPatch(typeof(MeshCombiner), "Start")]
        [HarmonyPrefix]
        private static bool MeshCombiner_Start_Prefix(MeshCombiner __instance)
        {
            if (!LowMemory || __instance == null || __instance.addMeshColliders) return true;
            _skippedMeshCombiners++;
            return false;
        }

        [HarmonyPatch(typeof(MeshCombiner), nameof(MeshCombiner.ManuallyCombine_RAFT))]
        [HarmonyPrefix]
        private static bool MeshCombiner_ManuallyCombine_RAFT_Prefix(MeshCombiner __instance)
        {
            if (!LowMemory || __instance == null || __instance.addMeshColliders) return true;
            _skippedMeshCombiners++;
            return false;
        }

        [HarmonyPatch(typeof(MeshCombiner), nameof(MeshCombiner.CombineAll))]
        [HarmonyPrefix]
        private static bool MeshCombiner_CombineAll_Prefix(MeshCombiner __instance)
        {
            if (!LowMemory || __instance == null || __instance.addMeshColliders) return true;
            _skippedMeshCombiners++;
            return false;
        }

        // =========================================================================
        // 4. Landmark & Scene Visual Stripping (keeps Colliders/AI/Quests intact)
        // =========================================================================

        [HarmonyPatch(typeof(SceneLoader), "OnSceneActivate")]
        [HarmonyPostfix]
        private static void SceneLoader_OnSceneActivate_Postfix(Scene scene)
        {
            if (!LowMemory || !scene.IsValid()) return;
            var roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
                StripVisualComponents(roots[i]);

            _strippedLandmarkCount++;
            if (LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 0)
                LightmapSettings.lightmaps = Array.Empty<LightmapData>();
        }

        // =========================================================================
        // 5. Render-Only Subsystems (ReflectionProbeUpdater, VolumetricLight, Decals, Sky)
        // =========================================================================

        [HarmonyPatch(typeof(ReflectionProbeUpdater), "Awake")]
        [HarmonyPrefix]
        private static bool ReflectionProbeUpdater_Awake_Prefix() => !IsActive;

        [HarmonyPatch(typeof(ReflectionProbeUpdater), "Update")]
        [HarmonyPrefix]
        private static bool ReflectionProbeUpdater_Update_Prefix() => !IsActive;

        [HarmonyPatch(typeof(VolumetricLightRenderer), "Awake")]
        [HarmonyPrefix]
        private static bool VolumetricLightRenderer_Awake_Prefix() => !IsActive;

        [HarmonyPatch(typeof(VolumetricLightRenderer), "OnEnable")]
        [HarmonyPrefix]
        private static bool VolumetricLightRenderer_OnEnable_Prefix() => !IsActive;

        [HarmonyPatch(typeof(VolumetricLightRenderer), "OnDisable")]
        [HarmonyPrefix]
        private static bool VolumetricLightRenderer_OnDisable_Prefix() => !IsActive;

        [HarmonyPatch(typeof(VolumetricLightRenderer), "Update")]
        [HarmonyPrefix]
        private static bool VolumetricLightRenderer_Update_Prefix() => !IsActive;

        [HarmonyPatch(typeof(VolumetricLightRenderer), nameof(VolumetricLightRenderer.OnPreRender))]
        [HarmonyPrefix]
        private static bool VolumetricLightRenderer_OnPreRender_Prefix() => !IsActive;

        [HarmonyPatch(typeof(VolumetricLightRenderer), nameof(VolumetricLightRenderer.OnRenderImage))]
        [HarmonyPrefix]
        private static bool VolumetricLightRenderer_OnRenderImage_Prefix() => !IsActive;

        [HarmonyPatch(typeof(DeferredDecalsManager), nameof(DeferredDecalsManager.AddOrUpdateDecal))]
        [HarmonyPrefix]
        private static bool DeferredDecalsManager_AddOrUpdateDecal_Prefix() => !IsActive;

        [HarmonyPatch(typeof(AzureSkyController), "InitializeShaderUniforms")]
        [HarmonyPrefix]
        private static bool AzureSkyController_InitializeShaderUniforms_Prefix() => !IsActive;

        [HarmonyPatch(typeof(AzureSkyController), "UpdateShaderUniforms")]
        [HarmonyPrefix]
        private static bool AzureSkyController_UpdateShaderUniforms_Prefix() => !IsActive;

        [HarmonyPatch(typeof(AzureSkyController), "Start")]
        [HarmonyPostfix]
        private static void AzureSkyController_Start_Postfix(AzureSkyController __instance)
        {
            if (!IsActive || __instance == null) return;
            try
            {
                if (__instance.options != null)
                {
                    __instance.options.useReflectionProbe = 0;
                    __instance.options.particlesMode = 0;
                }
                if (__instance.rainParticle != null)
                    __instance.rainParticle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (__instance.snowParticle != null)
                    __instance.snowParticle.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                if (__instance.reflectionProbe != null)
                    __instance.reflectionProbe.enabled = false;
            }
            catch { }
        }

        // =========================================================================
        // 6. Prevent GraphicsSettingsBox from reverting headless QualitySettings / FPS
        // =========================================================================

        [HarmonyPatch(typeof(GraphicsSettingsBox), nameof(GraphicsSettingsBox.Load))]
        [HarmonyPostfix]
        private static void GraphicsSettingsBox_Load_Postfix()
        {
            if (!IsActive) return;
            ApplyHeadlessQualitySettings();
            int target = Plugin.Controller != null ? Plugin.Controller.ActiveTargetFps : Plugin.ServerConfig.TargetFps;
            GameManager.targetFrameRate = target;
            Application.targetFrameRate = target;
        }

        [HarmonyPatch(typeof(GraphicsSettingsBox), nameof(GraphicsSettingsBox.OnQualityChange))]
        [HarmonyPrefix]
        private static bool GraphicsSettingsBox_OnQualityChange_Prefix() => !LowMemory;

        [HarmonyPatch(typeof(GraphicsSettingsBox), nameof(GraphicsSettingsBox.OnTextureQualityChange))]
        [HarmonyPrefix]
        private static bool GraphicsSettingsBox_OnTextureQualityChange_Prefix() => !LowMemory;

        [HarmonyPatch(typeof(GraphicsSettingsBox), nameof(GraphicsSettingsBox.OnReflectionsChange))]
        [HarmonyPrefix]
        private static bool GraphicsSettingsBox_OnReflectionsChange_Prefix() => !LowMemory;

        [HarmonyPatch(typeof(GraphicsSettingsBox), nameof(GraphicsSettingsBox.OnFPSCapChange))]
        [HarmonyPrefix]
        private static bool GraphicsSettingsBox_OnFPSCapChange_Prefix() => !IsActive;

        [HarmonyPatch(typeof(GraphicsSettingsBox), "ApplyVolumetricLightingProperties")]
        [HarmonyPrefix]
        private static bool GraphicsSettingsBox_ApplyVolumetricLightingProperties_Prefix() => !IsActive;
    }
}
