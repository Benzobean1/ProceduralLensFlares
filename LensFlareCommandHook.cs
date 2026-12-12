using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProceduralLensFlares
{
    // =========================================================================
    // ProceduralLensFlares v1.0.1 — CommandBuffer Flare & Additive Sun Pipeline
    // =========================================================================
    public class LensFlareCommandHook : MonoBehaviour
    {
        private ProceduralLensFlareController _controller;
        private Camera _camera;
        private Material _material;
        private CommandBuffer _cmd;
        private CommandBuffer _sunCmd;
        private bool _isPlanetariumCam;

        public bool IsCameraActive = true;

        private RenderTexture _adaptedExposureRT;
        private bool _readbackPending;
        private float _lastReadbackTime;

        private bool _isRegistered;
        private bool _isSunRegistered;
        private CameraEvent _registeredEvent = CameraEvent.AfterHaloAndLensFlares;
        private int _lastWidth = -1;
        private int _lastHeight = -1;
        private int _lastDebugMode = -1;
        private bool _lastFlaresEnabled;

        private readonly List<WorldLightingPolisher.ScattererSunDrawEntry> _sunEntries =
            new List<WorldLightingPolisher.ScattererSunDrawEntry>();
        private readonly MaterialPropertyBlock _sunMPB = new MaterialPropertyBlock();

        // Uniform Property IDs
        private static readonly int ID_CameraTexelSize = Shader.PropertyToID("_CameraTexelSize");
        private static readonly int ID_QuarterTexelSize = Shader.PropertyToID("_QuarterTexelSize");
        private static readonly int ID_DeltaTime = Shader.PropertyToID("_DeltaTime");
        private static readonly int ID_Threshold = Shader.PropertyToID("_Threshold");
        private static readonly int ID_SoftKnee = Shader.PropertyToID("_SoftKnee");
        private static readonly int ID_MaxLuminance = Shader.PropertyToID("_MaxLuminance");
        private static readonly int ID_AutoAdaptStrength = Shader.PropertyToID("_AutoAdaptStrength");
        private static readonly int ID_AdaptResponse = Shader.PropertyToID("_AdaptResponse");
        private static readonly int ID_AdaptSpeedUp = Shader.PropertyToID("_AdaptSpeedUp");
        private static readonly int ID_AdaptSpeedDown = Shader.PropertyToID("_AdaptSpeedDown");
        private static readonly int ID_MinAutoThreshold = Shader.PropertyToID("_MinAutoThreshold");
        private static readonly int ID_MaxAutoThreshold = Shader.PropertyToID("_MaxAutoThreshold");
        private static readonly int ID_ReferenceLuminance = Shader.PropertyToID("_ReferenceLuminance");
        private static readonly int ID_SpaceCoverageFloor = Shader.PropertyToID("_SpaceCoverageFloor");

        private static readonly int ID_StreakDecay = Shader.PropertyToID("_StreakDecay");
        private static readonly int ID_StreakSpread = Shader.PropertyToID("_StreakSpread");
        private static readonly int ID_StreakChromatic = Shader.PropertyToID("_StreakChromatic");
        private static readonly int ID_StreakStride = Shader.PropertyToID("_StreakStride");
        private static readonly int ID_StreakDirection = Shader.PropertyToID("_StreakDirection");
        private static readonly int ID_StreakIntensity = Shader.PropertyToID("_StreakIntensity");
        private static readonly int ID_StreakTint = Shader.PropertyToID("_StreakTint");
        private static readonly int ID_StreakAxis = Shader.PropertyToID("_StreakAxis");

        private static readonly int ID_GhostIntensity = Shader.PropertyToID("_GhostIntensity");
        private static readonly int ID_GhostDispersal = Shader.PropertyToID("_GhostDispersal");
        private static readonly int ID_ChromaticDistortion = Shader.PropertyToID("_ChromaticDistortion");
        private static readonly int ID_GhostThresholdBoost = Shader.PropertyToID("_GhostThresholdBoost");
        private static readonly int ID_GhostSize = Shader.PropertyToID("_GhostSize");
        private static readonly int ID_GhostAspect = Shader.PropertyToID("_GhostAspect");
        private static readonly int ID_GhostBlades = Shader.PropertyToID("_GhostBlades");
        private static readonly int ID_GhostRing = Shader.PropertyToID("_GhostRing");
        private static readonly int ID_GhostCrispness = Shader.PropertyToID("_GhostCrispness");
        private static readonly int ID_HaloIntensity = Shader.PropertyToID("_HaloIntensity");
        private static readonly int ID_HaloRadius = Shader.PropertyToID("_HaloRadius");
        private static readonly int ID_Intensity = Shader.PropertyToID("_Intensity");

        // Pass 16: Additive HDR Sunflare Composite Uniform IDs
        private static readonly int ID_SunCoreTex = Shader.PropertyToID("_SunCoreTex");
        private static readonly int ID_SunExtinctionTex = Shader.PropertyToID("_SunExtinctionTex");
        private static readonly int ID_SunCorePosScale = Shader.PropertyToID("_SunCorePosScale");
        private static readonly int ID_SunSpikesParams = Shader.PropertyToID("_SunSpikesParams");
        private static readonly int ID_SunCoreColor = Shader.PropertyToID("_SunCoreColor");
        private static readonly int ID_FlareColor = Shader.PropertyToID("flareColor");

        // Texture Uniform IDs
        private static readonly int ID_AdaptedExposureTex = Shader.PropertyToID("_AdaptedExposureTex");
        private static readonly int ID_StreakRightTex = Shader.PropertyToID("_StreakRightTex");
        private static readonly int ID_StreakLeftTex = Shader.PropertyToID("_StreakLeftTex");
        private static readonly int ID_GhostTex = Shader.PropertyToID("_GhostTex");
        private static readonly int ID_TileColTex = Shader.PropertyToID("_TileColTex");
        private static readonly int ID_TileUVTex = Shader.PropertyToID("_TileUVTex");
        private static readonly int ID_PeakColTex = Shader.PropertyToID("_PeakColTex");
        private static readonly int ID_PeakUVTex = Shader.PropertyToID("_PeakUVTex");

        // Temporary RT IDs
        private static readonly int RT_SunCapture = Shader.PropertyToID("_PLF_SunCapture");
        private static readonly int RT_SceneCopy = Shader.PropertyToID("_PLF_SceneCopy");
        private static readonly int RT_Lum64 = Shader.PropertyToID("_PLF_Lum64");
        private static readonly int RT_Lum16 = Shader.PropertyToID("_PLF_Lum16");
        private static readonly int RT_Lum4 = Shader.PropertyToID("_PLF_Lum4");
        private static readonly int RT_Lum1 = Shader.PropertyToID("_PLF_Lum1");
        private static readonly int RT_AdaptTemp = Shader.PropertyToID("_PLF_AdaptTemp");

        private static readonly int RT_FlareHalf = Shader.PropertyToID("_PLF_FlareHalf");
        private static readonly int RT_Ping = Shader.PropertyToID("_PLF_Ping");
        private static readonly int RT_StreakR = Shader.PropertyToID("_PLF_StreakR");
        private static readonly int RT_StreakL = Shader.PropertyToID("_PLF_StreakL");

        private static readonly int RT_GhostD1 = Shader.PropertyToID("_PLF_GhostD1");
        private static readonly int RT_GhostD2 = Shader.PropertyToID("_PLF_GhostD2");
        private static readonly int RT_GhostD3 = Shader.PropertyToID("_PLF_GhostD3");
        private static readonly int RT_GhostD4 = Shader.PropertyToID("_PLF_GhostD4");
        private static readonly int RT_GhostGrid = Shader.PropertyToID("_PLF_GhostGrid");

        private static readonly int RT_TileCol = Shader.PropertyToID("_PLF_TileCol");
        private static readonly int RT_TileUV = Shader.PropertyToID("_PLF_TileUV");
        private static readonly int RT_PeakCol = Shader.PropertyToID("_PLF_PeakCol");
        private static readonly int RT_PeakUV = Shader.PropertyToID("_PLF_PeakUV");
        private static readonly int RT_Ghosts = Shader.PropertyToID("_PLF_Ghosts");

        public bool CameraAllowHDR { get; private set; }
        public float AdaptedLuminance { get; private set; } = 0.45f;
        public float EffectiveThreshold { get; private set; } = 3.0f;
        public float LitCoverage { get; private set; } = 0.0f;

        public void Initialize(ProceduralLensFlareController controller, Shader shader, bool isPlanetariumCam)
        {
            _controller = controller;
            _camera = GetComponent<Camera>();
            _isPlanetariumCam = isPlanetariumCam;

            if (_material != null)
                Destroy(_material);

            _material = new Material(shader)
            {
                hideFlags = HideFlags.HideAndDontSave
            };

            // Pass 16 acts as a full-screen 1:1 additive blit of RT_SunCapture
            // (bound via SetGlobalTexture(ID_SunCoreTex, RT_SunCapture) — do not bind _SunCoreTex on _material)
            _material.SetTexture(ID_SunExtinctionTex, Texture2D.whiteTexture);
            _material.SetVector(ID_SunCorePosScale, new Vector4(0.5f, 0.5f, 1.0f, 1.0f));
            _material.SetVector(ID_SunSpikesParams, new Vector4(1.0f, 1.0f, 0.0f, 0.0f));
            _material.SetVector(ID_SunCoreColor, new Vector4(1.55f, 1.55f, 1.55f, 1.0f));

            if (_adaptedExposureRT == null)
            {
                _adaptedExposureRT = new RenderTexture(1, 1, 0, RenderTextureFormat.ARGBFloat)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _adaptedExposureRT.Create();
            }

            if (_cmd == null)
            {
                _cmd = new CommandBuffer { name = isPlanetariumCam ? "ProceduralLensFlares_Map" : "ProceduralLensFlares_Flight" };
            }

            if (_sunCmd == null)
            {
                _sunCmd = new CommandBuffer { name = isPlanetariumCam ? "ProceduralLensFlares_SunMap" : "ProceduralLensFlares_SunFlight" };
            }

            _lastWidth = -1;
        }

        private void OnPreRender()
        {
            if (_controller == null || _camera == null || _material == null || _cmd == null || _sunCmd == null)
                return;

            int w = _camera.pixelWidth;
            int h = _camera.pixelHeight;
            if (w <= 0 || h <= 0)
                return;

            CameraAllowHDR = _camera.allowHDR;
            bool hdrReady = IsCameraActive && _controller.HasTUFX && CameraAllowHDR;
            bool desiredFlares = hdrReady && _controller.EffectEnabled;
            bool desiredSun = hdrReady && _controller.OverrideScattererSunflare && _controller.WorldPolisher != null;

            // Update offscreen black-RT Scatterer sunflare capture at AfterForwardAlpha
            UpdateAdditiveSunCommandBuffer(w, h, desiredSun);

            int qW = Mathf.Max(1, w / 4);
            int qH = Mathf.Max(1, h / 4);

            _material.SetVector(ID_CameraTexelSize, new Vector4(1f / w, 1f / h, w, h));
            _material.SetVector(ID_QuarterTexelSize, new Vector4(1f / qW, 1f / qH, qW, qH));
            _material.SetFloat(ID_DeltaTime, Mathf.Clamp(Time.unscaledDeltaTime, 0.0001f, 0.25f));

            _material.SetFloat(ID_Threshold, _controller.Threshold);
            _material.SetFloat(ID_SoftKnee, _controller.SoftKnee);
            _material.SetFloat(ID_MaxLuminance, _controller.MaxLuminance);
            _material.SetFloat(ID_AutoAdaptStrength, _controller.AutoAdaptStrength);
            _material.SetFloat(ID_AdaptResponse, _controller.AdaptResponse);
            _material.SetFloat(ID_AdaptSpeedUp, _controller.AdaptSpeedUp);
            _material.SetFloat(ID_AdaptSpeedDown, _controller.AdaptSpeedDown);
            _material.SetFloat(ID_MinAutoThreshold, _controller.MinAutoThreshold);
            _material.SetFloat(ID_MaxAutoThreshold, _controller.MaxAutoThreshold);
            _material.SetFloat(ID_ReferenceLuminance, _controller.ReferenceLuminance);
            _material.SetFloat(ID_SpaceCoverageFloor, _controller.SpaceCoverageFloor);

            float rad = _controller.StreakAngle * Mathf.Deg2Rad;
            _material.SetVector(ID_StreakAxis, new Vector4(Mathf.Cos(rad), Mathf.Sin(rad), 0f, 0f));
            _material.SetFloat(ID_StreakDecay, _controller.StreakDecay);
            _material.SetFloat(ID_StreakSpread, _controller.StreakSpread);
            _material.SetFloat(ID_StreakChromatic, _controller.StreakChromatic);
            _material.SetFloat(ID_StreakIntensity, _controller.StreakIntensity);
            _material.SetColor(ID_StreakTint, _controller.StreakTint);

            _material.SetFloat(ID_GhostIntensity, _controller.GhostIntensity);
            _material.SetFloat(ID_GhostDispersal, _controller.GhostDispersal);
            _material.SetFloat(ID_ChromaticDistortion, _controller.ChromaticDistortion);
            _material.SetFloat(ID_GhostThresholdBoost, _controller.GhostThresholdBoost);
            _material.SetFloat(ID_GhostSize, _controller.GhostSize);
            _material.SetFloat(ID_GhostAspect, _controller.GhostAspect);
            _material.SetFloat(ID_GhostBlades, (float)_controller.GhostBlades);
            _material.SetFloat(ID_GhostRing, _controller.GhostRing);
            _material.SetFloat(ID_GhostCrispness, _controller.GhostCrispness);
            _material.SetFloat(ID_HaloIntensity, _controller.HaloIntensity);
            _material.SetFloat(ID_HaloRadius, _controller.HaloRadius);

            _material.SetFloat(ID_Intensity, _controller.MasterIntensity);

            CameraEvent desiredEvent = _controller.GetTargetCameraEvent(_isPlanetariumCam);
            int desiredDebug = _controller.DebugMode;

            bool needsRebuild =
                (w != _lastWidth) ||
                (h != _lastHeight) ||
                (desiredDebug != _lastDebugMode) ||
                (desiredFlares != _lastFlaresEnabled) ||
                (desiredEvent != _registeredEvent) ||
                (desiredFlares && !_isRegistered);

            if (needsRebuild)
            {
                RebuildCommandBuffer(w, h, desiredFlares, desiredDebug, desiredEvent);
            }

            if (desiredFlares && _adaptedExposureRT != null && SystemInfo.supportsAsyncGPUReadback &&
                !_readbackPending && (Time.unscaledTime - _lastReadbackTime) > 0.1f)
            {
                _readbackPending = true;
                _lastReadbackTime = Time.unscaledTime;
                AsyncGPUReadback.Request(_adaptedExposureRT, 0, OnExposureReadback);
            }
        }

        private void UpdateAdditiveSunCommandBuffer(int w, int h, bool desiredSun)
        {
            _sunCmd.Clear();

            if (!desiredSun)
            {
                if (_isSunRegistered)
                {
                    _camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _sunCmd);
                    _isSunRegistered = false;
                }
                return;
            }

            _sunEntries.Clear();
            Texture2D coreTex;
            Texture2D spikesTex;
            Texture2D clearTex;
            _controller.WorldPolisher.FillActiveSunDrawEntries(_sunEntries, out coreTex, out spikesTex, out clearTex);

            // Leave _sunCmd empty when the sun is occluded/off-screen to avoid per-frame add/remove churn
            if (_sunEntries.Count == 0 || coreTex == null || spikesTex == null || clearTex == null)
                return;

            if (!_isSunRegistered)
            {
                _camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _sunCmd);
                _isSunRegistered = true;
            }

            RenderTargetIdentifier cameraTarget = new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);

            // Render Scatterer's sunFlare shader onto a black-cleared HDR RT so Screen blend
            // evaluates Src * (1 - 0) + 0 = Src (full unclamped HDR with Scatterer's atmospheric
            // extinction, EVE volumetric cloud occlusion, eclipses, and depth occlusion intact).
            _sunCmd.GetTemporaryRT(RT_SunCapture, w, h, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
            _sunCmd.SetRenderTarget(RT_SunCapture);
            _sunCmd.ClearRenderTarget(false, true, Color.clear);

            for (int i = 0; i < _sunEntries.Count; i++)
            {
                var entry = _sunEntries[i];
                if (entry.Mat == null || entry.ScreenMesh == null)
                    continue;

                _sunMPB.Clear();

                if (entry.FlarePropId != 0)
                    _sunMPB.SetTexture(entry.FlarePropId, coreTex);
                if (entry.SpikesPropId != 0)
                    _sunMPB.SetTexture(entry.SpikesPropId, spikesTex);

                // Keep ghosts suppressed inside the capture pass; Scatterer renders native ghosts
                // in its own pass whenever SuppressScattererGhosts is unchecked.
                if (entry.Ghost1PropId != 0)
                    _sunMPB.SetTexture(entry.Ghost1PropId, clearTex);
                if (entry.Ghost2PropId != 0)
                    _sunMPB.SetTexture(entry.Ghost2PropId, clearTex);
                if (entry.Ghost3PropId != 0)
                    _sunMPB.SetTexture(entry.Ghost3PropId, clearTex);

                if (entry.HasFlareColor)
                {
                    _sunMPB.SetVector(ID_FlareColor, new Vector4(1.0f, 1.0f, 1.0f, entry.OrigFlareColor.w));
                }

                _sunCmd.DrawMesh(entry.ScreenMesh, Matrix4x4.identity, entry.Mat, 0, -1, _sunMPB);
            }

            // Additively composite (Blend One One) the captured HDR sun onto CameraTarget via Pass 16
            _sunCmd.SetGlobalTexture(ID_SunCoreTex, RT_SunCapture);
            _sunCmd.Blit(RT_SunCapture, cameraTarget, _material, 16);
            _sunCmd.SetRenderTarget(cameraTarget);
            _sunCmd.ReleaseTemporaryRT(RT_SunCapture);
        }

        private void OnExposureReadback(AsyncGPUReadbackRequest req)
        {
            _readbackPending = false;
            if (req.hasError)
                return;

            var data = req.GetData<Vector4>();
            if (data.Length > 0)
            {
                AdaptedLuminance = data[0].x;
                EffectiveThreshold = data[0].y;
                LitCoverage = data[0].z;
            }
        }

        private void RebuildCommandBuffer(int w, int h, bool flaresEnabled, int debugMode, CameraEvent targetEvent)
        {
            if (_isRegistered)
            {
                _camera.RemoveCommandBuffer(_registeredEvent, _cmd);
                _isRegistered = false;
            }

            _cmd.Clear();

            _lastWidth = w;
            _lastHeight = h;
            _lastDebugMode = debugMode;
            _lastFlaresEnabled = flaresEnabled;
            _registeredEvent = targetEvent;

            if (!flaresEnabled)
                return;

            RenderTargetIdentifier cameraTarget = new RenderTargetIdentifier(BuiltinRenderTextureType.CameraTarget);

            // 1. Space-Aware GPU Metering & Temporal Eye Adaptation
            _cmd.GetTemporaryRT(RT_Lum64, 64, 64, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBFloat);
            _cmd.GetTemporaryRT(RT_Lum16, 16, 16, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBFloat);
            _cmd.GetTemporaryRT(RT_Lum4, 4, 4, 0, FilterMode.Bilinear, RenderTextureFormat.ARGBFloat);
            _cmd.GetTemporaryRT(RT_Lum1, 1, 1, 0, FilterMode.Point, RenderTextureFormat.ARGBFloat);
            _cmd.GetTemporaryRT(RT_AdaptTemp, 1, 1, 0, FilterMode.Point, RenderTextureFormat.ARGBFloat);

            _cmd.Blit(cameraTarget, RT_Lum64, _material, 0);
            _cmd.Blit(RT_Lum64, RT_Lum16, _material, 1);
            _cmd.Blit(RT_Lum16, RT_Lum4, _material, 1);
            _cmd.Blit(RT_Lum4, RT_Lum1, _material, 1);

            _cmd.SetGlobalTexture(ID_AdaptedExposureTex, _adaptedExposureRT);
            _cmd.Blit(RT_Lum1, RT_AdaptTemp, _material, 2);
            _cmd.Blit(RT_AdaptTemp, _adaptedExposureRT);
            _cmd.SetGlobalTexture(ID_AdaptedExposureTex, _adaptedExposureRT);

            _cmd.ReleaseTemporaryRT(RT_Lum64);
            _cmd.ReleaseTemporaryRT(RT_Lum16);
            _cmd.ReleaseTemporaryRT(RT_Lum4);
            _cmd.ReleaseTemporaryRT(RT_Lum1);
            _cmd.ReleaseTemporaryRT(RT_AdaptTemp);

            if (debugMode == 2)
            {
                _cmd.GetTemporaryRT(RT_SceneCopy, w, h, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.Blit(cameraTarget, RT_SceneCopy);
                _cmd.Blit(RT_SceneCopy, cameraTarget, _material, 14);
                _cmd.ReleaseTemporaryRT(RT_SceneCopy);
            }
            else
            {
                int halfW = Mathf.Max(1, w / 2);
                int halfH = Mathf.Max(1, h / 2);
                int qW = Mathf.Max(1, w / 4);
                int qH = Mathf.Max(1, h / 4);
                int eW = Mathf.Max(1, w / 8);
                int eH = Mathf.Max(1, h / 8);
                int sW = Mathf.Max(1, w / 16);
                int sH = Mathf.Max(1, h / 16);
                int tW = Mathf.Max(1, w / 32);
                int tH = Mathf.Max(1, h / 32);

                // 2. Flare Threshold & Rotatable Radix-4 Anamorphic Streaks
                _cmd.GetTemporaryRT(RT_FlareHalf, halfW, halfH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_Ping, qW, qH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_StreakR, qW, qH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_StreakL, qW, qH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);

                _cmd.Blit(cameraTarget, RT_FlareHalf, _material, 3);

                _cmd.SetGlobalFloat(ID_StreakDirection, 1.0f);
                _cmd.SetGlobalFloat(ID_StreakStride, 1.0f);
                _cmd.Blit(RT_FlareHalf, RT_Ping, _material, 4);
                _cmd.SetGlobalFloat(ID_StreakStride, 4.0f);
                _cmd.Blit(RT_Ping, RT_StreakR, _material, 4);
                _cmd.SetGlobalFloat(ID_StreakStride, 16.0f);
                _cmd.Blit(RT_StreakR, RT_Ping, _material, 4);
                _cmd.SetGlobalFloat(ID_StreakStride, 64.0f);
                _cmd.Blit(RT_Ping, RT_StreakR, _material, 4);

                _cmd.SetGlobalFloat(ID_StreakDirection, -1.0f);
                _cmd.SetGlobalFloat(ID_StreakStride, 1.0f);
                _cmd.Blit(RT_FlareHalf, RT_Ping, _material, 4);
                _cmd.SetGlobalFloat(ID_StreakStride, 4.0f);
                _cmd.Blit(RT_Ping, RT_StreakL, _material, 4);
                _cmd.SetGlobalFloat(ID_StreakStride, 16.0f);
                _cmd.Blit(RT_StreakL, RT_Ping, _material, 4);
                _cmd.SetGlobalFloat(ID_StreakStride, 64.0f);
                _cmd.Blit(RT_Ping, RT_StreakL, _material, 4);

                _cmd.ReleaseTemporaryRT(RT_Ping);

                // 3. Anti-Popping Ghost Pyramid
                _cmd.GetTemporaryRT(RT_GhostD1, qW, qH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_GhostD2, eW, eH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_GhostD3, sW, sH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_GhostD4, tW, tH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
                _cmd.GetTemporaryRT(RT_GhostGrid, 48, 32, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);

                _cmd.Blit(RT_FlareHalf, RT_GhostD1, _material, 5);
                _cmd.Blit(RT_GhostD1, RT_GhostD2, _material, 6);
                _cmd.Blit(RT_GhostD2, RT_GhostD3, _material, 6);
                _cmd.Blit(RT_GhostD3, RT_GhostD4, _material, 6);
                _cmd.Blit(RT_GhostD4, RT_GhostGrid, _material, 7);

                _cmd.ReleaseTemporaryRT(RT_FlareHalf);
                _cmd.ReleaseTemporaryRT(RT_GhostD1);
                _cmd.ReleaseTemporaryRT(RT_GhostD2);
                _cmd.ReleaseTemporaryRT(RT_GhostD3);
                _cmd.ReleaseTemporaryRT(RT_GhostD4);

                // 4. 6x4 Peak Centroid Integration + Seam Merge + Analytical SDF Ghosts
                _cmd.GetTemporaryRT(RT_TileCol, 6, 4, 0, FilterMode.Point, RenderTextureFormat.ARGBFloat);
                _cmd.GetTemporaryRT(RT_TileUV, 6, 4, 0, FilterMode.Point, RenderTextureFormat.ARGBFloat);
                _cmd.GetTemporaryRT(RT_PeakCol, 6, 4, 0, FilterMode.Point, RenderTextureFormat.ARGBFloat);
                _cmd.GetTemporaryRT(RT_PeakUV, 6, 4, 0, FilterMode.Point, RenderTextureFormat.ARGBFloat);
                _cmd.GetTemporaryRT(RT_Ghosts, halfW, halfH, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);

                _cmd.Blit(RT_GhostGrid, RT_TileCol, _material, 8);
                _cmd.Blit(RT_GhostGrid, RT_TileUV, _material, 9);
                _cmd.ReleaseTemporaryRT(RT_GhostGrid);

                _cmd.SetGlobalTexture(ID_TileColTex, RT_TileCol);
                _cmd.SetGlobalTexture(ID_TileUVTex, RT_TileUV);
                _cmd.Blit(RT_TileCol, RT_PeakCol, _material, 10);
                _cmd.Blit(RT_TileUV, RT_PeakUV, _material, 11);

                _cmd.SetGlobalTexture(ID_PeakColTex, RT_PeakCol);
                _cmd.SetGlobalTexture(ID_PeakUVTex, RT_PeakUV);
                _cmd.Blit(RT_PeakCol, RT_Ghosts, _material, 12);

                _cmd.ReleaseTemporaryRT(RT_TileCol);
                _cmd.ReleaseTemporaryRT(RT_TileUV);
                _cmd.ReleaseTemporaryRT(RT_PeakCol);
                _cmd.ReleaseTemporaryRT(RT_PeakUV);

                // 5. Final Composite
                _cmd.SetGlobalTexture(ID_StreakRightTex, RT_StreakR);
                _cmd.SetGlobalTexture(ID_StreakLeftTex, RT_StreakL);
                _cmd.SetGlobalTexture(ID_GhostTex, RT_Ghosts);

                int compositePass = (debugMode == 1) ? 15 : 13;
                _cmd.Blit(RT_Ghosts, cameraTarget, _material, compositePass);

                _cmd.ReleaseTemporaryRT(RT_StreakR);
                _cmd.ReleaseTemporaryRT(RT_StreakL);
                _cmd.ReleaseTemporaryRT(RT_Ghosts);
            }

            _camera.AddCommandBuffer(targetEvent, _cmd);
            _isRegistered = true;

            if (targetEvent == CameraEvent.BeforeImageEffects)
            {
                EnsureBeforeImageEffectsOrder();
            }
        }

        /// <summary>
        /// When registered on CameraEvent.BeforeImageEffects (Debug Stage 1), ensures our CommandBuffer
        /// runs strictly ahead of TUFX's PostProcessLayer ("Post-processing") so HDR values are sampled
        /// before TUFX tonemapping / Color Grading. Called only on rebuild or camera/map transitions.
        /// </summary>
        public void EnsureBeforeImageEffectsOrder()
        {
            if (!_isRegistered || _registeredEvent != CameraEvent.BeforeImageEffects || _camera == null || _cmd == null)
                return;

            CommandBuffer[] existing = _camera.GetCommandBuffers(CameraEvent.BeforeImageEffects);
            if (existing == null || existing.Length <= 1)
                return;

            int ourIdx = -1;
            int tufxIdx = -1;
            for (int i = 0; i < existing.Length; i++)
            {
                CommandBuffer cb = existing[i];
                if (cb == null) continue;
                if (cb == _cmd)
                {
                    ourIdx = i;
                }
                else if (tufxIdx < 0 && !string.IsNullOrEmpty(cb.name) &&
                         cb.name.IndexOf("Post-processing", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    tufxIdx = i;
                }
            }

            if (ourIdx < 0 || tufxIdx < 0 || ourIdx < tufxIdx)
                return;

            for (int i = tufxIdx; i < existing.Length; i++)
            {
                if (existing[i] != null)
                    _camera.RemoveCommandBuffer(CameraEvent.BeforeImageEffects, existing[i]);
            }

            _camera.AddCommandBuffer(CameraEvent.BeforeImageEffects, _cmd);
            for (int i = tufxIdx; i < existing.Length; i++)
            {
                CommandBuffer cb = existing[i];
                if (cb != null && cb != _cmd)
                    _camera.AddCommandBuffer(CameraEvent.BeforeImageEffects, cb);
            }

            if (_controller != null && _controller.DebugLogging)
            {
                Debug.Log("[ProceduralLensFlares] Reordered '" + _cmd.name + "' ahead of TUFX Post-processing on " + _camera.name);
            }
        }

        private void OnDisable()
        {
            if (_camera != null)
            {
                if (_cmd != null && _isRegistered)
                {
                    _camera.RemoveCommandBuffer(_registeredEvent, _cmd);
                    _isRegistered = false;
                }
                if (_sunCmd != null && _isSunRegistered)
                {
                    _camera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _sunCmd);
                    _isSunRegistered = false;
                }
            }
        }

        private void OnDestroy()
        {
            OnDisable();

            if (_cmd != null)
            {
                _cmd.Release();
                _cmd = null;
            }

            if (_sunCmd != null)
            {
                _sunCmd.Release();
                _sunCmd = null;
            }

            if (_adaptedExposureRT != null)
            {
                _adaptedExposureRT.Release();
                Destroy(_adaptedExposureRT);
                _adaptedExposureRT = null;
            }

            if (_material != null)
            {
                Destroy(_material);
                _material = null;
            }
        }
    }
}