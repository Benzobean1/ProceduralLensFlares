using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using KSP.UI.Screens;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProceduralLensFlares
{
    public enum GhostPreset
    {
        Off = 0,
        CleanGlass = 1,
        AnamorphicOval = 2,
        HexagonalIris = 3,
        OctagonalCinema = 4,
        HaloRing = 5
    }

    [KSPAddon(KSPAddon.Startup.EveryScene, false)]
    public class ProceduralLensFlareController : MonoBehaviour
    {
        public static readonly string ModVersion = GetAssemblyVersionString();

        private static string GetAssemblyVersionString()
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version;
            return (v != null) ? string.Format("{0}.{1}.{2}", v.Major, v.Minor, v.Build) : "1.0.0";
        }

        private static Shader _cachedShader;
        private LensFlareCommandHook _flightHook;
        private LensFlareCommandHook _mapHook;
        private LensFlareCommandHook _activeHook;
        private WorldLightingPolisher _worldPolisher;
        private VesselLightingPolisher _vesselPolisher;

        // AppLauncher Toolbar Button
        private ApplicationLauncherButton _appButton;
        private Texture2D _appIcon;

        // TUFX Prerequisite Check
        public bool HasTUFX { get; private set; }

        public WorldLightingPolisher WorldPolisher { get { return _worldPolisher; } }
        public bool IsActiveCameraHDR { get { return _activeHook != null && _activeHook.CameraAllowHDR; } }

        // Pipeline controls
        public bool EffectEnabled = true;
        public bool DebugLogging = false;
        public int DebugMode = 0;      // 0 = Normal, 1 = Buffer Only, 2 = HDR Heatmap
        public int InjectionStage = 0; // 0 = Pre-TUFX (AfterHaloAndLensFlares), 1 = BeforeImgFX, 2 = Post-TUFX

        private bool _lastUseMap = false;
        private bool _hasSyncedCamera = false;

        // Space-Aware Eye Adaptation & HDR Threshold
        public float Threshold = 3.0f;
        public float SoftKnee = 0.50f;
        public float MaxLuminance = 50.0f;
        public float AutoAdaptStrength = 0.85f;
        public float AdaptResponse = 0.55f;
        public float AdaptSpeedUp = 2.5f;
        public float AdaptSpeedDown = 1.2f;
        public float MinAutoThreshold = 1.05f;
        public float MaxAutoThreshold = 6.50f;
        public float ReferenceLuminance = 0.45f;
        public float SpaceCoverageFloor = 0.03f;

        // Anamorphic Streaks (custom tint & angle)
        public float StreakDecay = 0.972f;
        public float StreakSpread = 1.0f;
        public float StreakChromatic = 0.45f;
        public float StreakIntensity = 1.75f;
        public float StreakAngle = 0.0f;
        public Color StreakTint = new Color(0.84f, 0.93f, 1.0f, 1.0f);

        // Analytical SDF Ghosts & Optical Halo
        public GhostPreset ActiveGhostPreset = GhostPreset.OctagonalCinema;
        public float GhostIntensity = 1.15f;
        public float GhostDispersal = 0.42f;
        public float ChromaticDistortion = 0.008f;
        public float GhostThresholdBoost = 0.00f;
        public float GhostSize = 0.056f;
        public float GhostAspect = 1.0f;
        public int GhostBlades = 8; // 0 = Circle, 5..8 = Polygon
        public float GhostRing = 0.18f;
        public float GhostCrispness = 0.90f;
        public float HaloIntensity = 0.55f;
        public float HaloRadius = 0.40f;

        // HDR Scatterer Sunflare Settings
        public bool OverrideScattererSunflare = true;
        public bool SuppressScattererGhosts = true;
        public int SunSpikeCount = 6; // 0, 2, 4, 5, 6, 8, 10, 12
        public float SunCoreHDRGain = 3.00f;
        public float SunDiscSize = 0.20f;
        public float SunHaloIntensity = 0.10f;
        public float SunSpikeIntensity = 2.00f;
        public float SunSpikeLength = 0.45f;
        public float SunSpikeSharpness = 0.20f;
        public float SunSecondarySpikes = 0.18f;
        public float SunSpikeAngle = 0.0f;
        public Color SunTint = new Color(1.00f, 0.94f, 0.84f, 1.0f);

        // Launch Site, Airfield & Building Emissive Settings
        public bool OverhaulKSCLights = true;
        public bool ReplaceKSCBeaconFlares = true;
        public float RunwayEdgeBrightness = 1.50f;
        public float RunwayPinpointTightness = 2.00f;
        public float RunwayEndBrightness = 5.50f;
        public float KSCWindowEmissiveScale = 0.75f;
        public float KSCBeaconHDRScale = 20.00f;
        public Color KSCBeaconColor = new Color(1.00f, 0.430f, 0.390f, 1.0f);

        // Vessel Light Parts, Landing Gear & EVA Helmet Settings
        public bool OverhaulVesselLights = true;
        public bool StripWaterfallLightFlares = true;
        public bool StripStockPartLightFlares = true;
        public float PartLightHDRBoost = 6.00f;
        public bool BoostEVAHelmetLights = true;
        public float EVAHelmetHDRBoost = 8.00f;

        // Master flare multiplier
        public float MasterIntensity = 1.0f;

        // Tabbed IMGUI window (AppLauncher or LeftAlt + F8)
        private bool _showGui = false;
        private int _activeTab = 0; // 0 = Exposure, 1 = Streaks, 2 = Ghosts, 3 = World, 4 = Vessel, 5 = Debug
        private Rect _windowRect = new Rect(40, 70, 445, 450);
        private Vector2 _worldScrollPos = Vector2.zero;
        private string _statusMessage = "";
        private float _statusClearTime = 0f;

        private static readonly int[] ValidSunSpikeCounts = { 0, 2, 4, 5, 6, 8, 10, 12 };
        private static readonly string[] SunSpikeLabels = { "Off", "2-Pt", "4-Pt", "5-Pt", "6-Pt", "8-Pt", "10-Pt", "12-Pt" };

        public static int SanitizeSunSpikeCount(int count)
        {
            for (int i = 0; i < ValidSunSpikeCounts.Length; i++)
            {
                if (ValidSunSpikeCounts[i] == count)
                    return count;
            }
            return 6;
        }

        private string SettingsFilePath
        {
            get
            {
                string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                return Path.Combine(dllDir, "Settings.cfg");
            }
        }

        public CameraEvent GetTargetCameraEvent(bool isPlanetariumCam)
        {
            switch (InjectionStage)
            {
                case 1: return CameraEvent.BeforeImageEffects;
                case 2: return CameraEvent.AfterImageEffects;
                default:
                    // AfterHaloAndLensFlares executes after ForwardAlpha (Scatterer sunflare + _sunCmd)
                    // and strictly before BeforeImageEffects (TUFX 1.1.1 PostProcessLayer) on both
                    // Flight Camera 00 and ScaledCamera (Map View / Tracking Station).
                    return CameraEvent.AfterHaloAndLensFlares;
            }
        }

        public bool IsUsingPlanetariumCamera
        {
            get
            {
                return (HighLogic.LoadedScene == GameScenes.TRACKSTATION) || MapView.MapIsEnabled;
            }
        }

        private void Awake()
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT && HighLogic.LoadedScene != GameScenes.TRACKSTATION)
            {
                Destroy(this);
            }
        }

        private void Start()
        {
            if (HighLogic.LoadedScene != GameScenes.FLIGHT && HighLogic.LoadedScene != GameScenes.TRACKSTATION)
                return;

            HasTUFX = DetectTUFX();
            ResetToDefaults(false);
            LoadSettings(false);

            GameEvents.onGUIApplicationLauncherReady.Add(OnAppLauncherReady);
            GameEvents.onGUIApplicationLauncherDestroyed.Add(OnAppLauncherDestroyed);
            GameEvents.OnCameraChange.Add(OnCameraModeChanged);
            MapView.OnEnterMapView += OnMapViewToggled;
            MapView.OnExitMapView += OnMapViewToggled;
            if (ApplicationLauncher.Ready)
            {
                OnAppLauncherReady();
            }

            if (!HasTUFX)
            {
                Debug.LogWarning("[ProceduralLensFlares] TUFX was not detected. TUFX with HDR enabled is required.");
            }

            _worldPolisher = gameObject.AddComponent<WorldLightingPolisher>();
            _worldPolisher.Initialize(this);

            if (HighLogic.LoadedScene == GameScenes.FLIGHT)
            {
                _vesselPolisher = gameObject.AddComponent<VesselLightingPolisher>();
                _vesselPolisher.Initialize(this);
            }

            if (!EnsureShaderLoaded())
            {
                enabled = false;
                return;
            }

            SyncActiveCameraHook();
        }

        private void OnCameraModeChanged(CameraManager.CameraMode mode)
        {
            SyncActiveCameraHook(true);
            if (_activeHook != null)
                _activeHook.EnsureBeforeImageEffectsOrder();
        }

        private void OnMapViewToggled()
        {
            SyncActiveCameraHook(true);
            if (_activeHook != null)
                _activeHook.EnsureBeforeImageEffectsOrder();
        }

        private void Update()
        {
            bool useMap = IsUsingPlanetariumCamera;
            if (!_hasSyncedCamera || useMap != _lastUseMap || _activeHook == null)
            {
                SyncActiveCameraHook(false);
            }

            if (Input.GetKey(KeyCode.LeftAlt) && Input.GetKeyDown(KeyCode.F8))
            {
                SetGuiVisible(!_showGui);
            }
        }

        private void SyncActiveCameraHook(bool force = false)
        {
            bool useMap = IsUsingPlanetariumCamera;

            if (!useMap)
            {
                if (_flightHook == null && FlightCamera.fetch != null && FlightCamera.fetch.mainCamera != null)
                {
                    Camera cam = FlightCamera.fetch.mainCamera;
                    _flightHook = cam.gameObject.GetComponent<LensFlareCommandHook>() ?? cam.gameObject.AddComponent<LensFlareCommandHook>();
                    _flightHook.Initialize(this, _cachedShader, false);
                }

                if (_flightHook != null) _flightHook.IsCameraActive = true;
                if (_mapHook != null) _mapHook.IsCameraActive = false;
                _activeHook = _flightHook;
            }
            else
            {
                if (_mapHook == null)
                {
                    Camera mapCam = GetPlanetariumCamera();
                    if (mapCam != null)
                    {
                        _mapHook = mapCam.gameObject.GetComponent<LensFlareCommandHook>() ?? mapCam.gameObject.AddComponent<LensFlareCommandHook>();
                        _mapHook.Initialize(this, _cachedShader, true);
                    }
                }

                if (_mapHook != null) _mapHook.IsCameraActive = true;
                if (_flightHook != null) _flightHook.IsCameraActive = false;
                _activeHook = _mapHook;
            }

            _lastUseMap = useMap;
            _hasSyncedCamera = (_activeHook != null);
        }

        private static Camera GetPlanetariumCamera()
        {
            // Prefer ScaledCamera.Instance.cam to match TUFX 1.1.1 ApplyProfile() and Scatterer SunFlare directly.
            if (ScaledCamera.Instance != null && ScaledCamera.Instance.cam != null)
                return ScaledCamera.Instance.cam;

            if (PlanetariumCamera.Camera != null)
                return PlanetariumCamera.Camera;

            return null;
        }

        private static bool DetectTUFX()
        {
            if (AssemblyLoader.loadedAssemblies == null)
                return false;

            for (int i = 0; i < AssemblyLoader.loadedAssemblies.Count; i++)
            {
                var asm = AssemblyLoader.loadedAssemblies[i];
                if (asm != null && asm.name != null &&
                    asm.name.Equals("TUFX", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private void SetGuiVisible(bool visible)
        {
            _showGui = visible;
            if (_appButton != null)
            {
                if (_showGui)
                    _appButton.SetTrue(false);
                else
                    _appButton.SetFalse(false);
            }
        }

        private void OnAppLauncherReady()
        {
            if (_appButton != null || ApplicationLauncher.Instance == null)
                return;

            _appIcon = CreateProceduralToolbarIcon();
            _appButton = ApplicationLauncher.Instance.AddModApplication(
                OnToolbarTrue,
                OnToolbarFalse,
                null,
                null,
                null,
                null,
                ApplicationLauncher.AppScenes.FLIGHT |
                ApplicationLauncher.AppScenes.MAPVIEW |
                ApplicationLauncher.AppScenes.TRACKSTATION,
                _appIcon);

            if (_showGui && _appButton != null)
            {
                _appButton.SetTrue(false);
            }
        }

        private void OnAppLauncherDestroyed()
        {
            RemoveToolbarButton();
        }

        private void OnToolbarTrue()
        {
            _showGui = true;
        }

        private void OnToolbarFalse()
        {
            _showGui = false;
        }

        private void RemoveToolbarButton()
        {
            if (_appButton != null && ApplicationLauncher.Instance != null)
            {
                ApplicationLauncher.Instance.RemoveModApplication(_appButton);
                _appButton = null;
            }
        }

        private static Texture2D CreateProceduralToolbarIcon()
        {
            const int size = 38;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;

            float center = (size - 1) * 0.5f;

            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - center) / center;
                    float dy = (y - center) / center;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);

                    float streak = Mathf.Exp(-Mathf.Abs(dy) * 7.5f) * Mathf.Exp(-Mathf.Abs(dx) * 1.45f);
                    float core = Mathf.Exp(-dist * dist * 13.0f);
                    float ring = Mathf.Exp(-Mathf.Pow((dist - 0.68f) / 0.08f, 2.0f)) * 0.42f;

                    float gx = dx - 0.36f;
                    float gy = dy + 0.34f;
                    float gDist = Mathf.Sqrt(gx * gx + gy * gy);
                    float ghost = Mathf.Clamp01(1.0f - gDist / 0.22f) * 0.55f;

                    float r = core * 1.05f + streak * 0.32f + ring * 0.45f + ghost * 1.00f;
                    float g = core * 0.98f + streak * 0.78f + ring * 0.72f + ghost * 0.62f;
                    float b = core * 0.90f + streak * 1.15f + ring * 1.00f + ghost * 0.30f;
                    float a = Mathf.Clamp01(Mathf.Max(core, Mathf.Max(streak * 0.95f, Mathf.Max(ring, ghost))));

                    tex.SetPixel(x, y, new Color(Mathf.Clamp01(r), Mathf.Clamp01(g), Mathf.Clamp01(b), a));
                }
            }

            tex.Apply();
            return tex;
        }

        public void ResetToDefaults(bool showStatus)
        {
            EffectEnabled = true;
            DebugLogging = false;
            DebugMode = 0;
            InjectionStage = 0;

            Threshold = 3.0f;
            SoftKnee = 0.50f;
            MaxLuminance = 50.0f;
            AutoAdaptStrength = 0.85f;
            AdaptResponse = 0.55f;
            AdaptSpeedUp = 2.5f;
            AdaptSpeedDown = 1.2f;
            MinAutoThreshold = 1.05f;
            MaxAutoThreshold = 6.50f;
            ReferenceLuminance = 0.45f;
            SpaceCoverageFloor = 0.03f;

            StreakDecay = 0.972f;
            StreakSpread = 1.0f;
            StreakChromatic = 0.45f;
            StreakIntensity = 1.75f;
            StreakAngle = 0.0f;
            StreakTint = new Color(0.84f, 0.93f, 1.0f, 1.0f);

            // HDR Scatterer Sunflare Defaults
            OverrideScattererSunflare = true;
            SuppressScattererGhosts = true;
            SunSpikeCount = 6;
            SunCoreHDRGain = 3.00f;
            SunDiscSize = 0.20f;
            SunHaloIntensity = 0.10f;
            SunSpikeIntensity = 2.00f;
            SunSpikeLength = 0.45f;
            SunSpikeSharpness = 0.20f;
            SunSecondarySpikes = 0.18f;
            SunSpikeAngle = 0.0f;
            SunTint = new Color(1.00f, 0.94f, 0.84f, 1.0f);

            // Launch Site, Airfield & Building Defaults
            OverhaulKSCLights = true;
            ReplaceKSCBeaconFlares = true;
            RunwayEdgeBrightness = 1.50f;
            RunwayPinpointTightness = 2.00f;
            RunwayEndBrightness = 5.50f;
            KSCWindowEmissiveScale = 0.75f;
            KSCBeaconHDRScale = 20.00f;
            KSCBeaconColor = new Color(1.00f, 0.430f, 0.390f, 1.0f);

            // Vessel Light & EVA Helmet Defaults
            OverhaulVesselLights = true;
            StripWaterfallLightFlares = true;
            StripStockPartLightFlares = true;
            PartLightHDRBoost = 6.00f;
            BoostEVAHelmetLights = true;
            EVAHelmetHDRBoost = 8.00f;

            MasterIntensity = 1.0f;

            ApplyGhostPreset(GhostPreset.OctagonalCinema);

            if (_worldPolisher != null)
            {
                _worldPolisher.MarkDirty(true, true, true);
            }

            if (_vesselPolisher != null)
            {
                _vesselPolisher.MarkDirty();
            }

            if (showStatus)
            {
                SetStatus("Reset to defaults (click Save .cfg to keep).");
            }
        }

        public void ApplyGhostPreset(GhostPreset preset)
        {
            ActiveGhostPreset = preset;

            switch (preset)
            {
                case GhostPreset.Off:
                    GhostIntensity = 0.0f;
                    HaloIntensity = 0.0f;
                    break;

                case GhostPreset.CleanGlass:
                    GhostBlades = 0;
                    GhostIntensity = 0.48f;
                    GhostThresholdBoost = 0.35f;
                    GhostSize = 0.028f;
                    GhostAspect = 1.20f;
                    GhostCrispness = 0.45f;
                    GhostRing = 0.20f;
                    GhostDispersal = 0.34f;
                    ChromaticDistortion = 0.004f;
                    HaloIntensity = 0.0f;
                    HaloRadius = 0.38f;
                    break;

                case GhostPreset.AnamorphicOval:
                    GhostBlades = 0;
                    GhostIntensity = 1.10f;
                    GhostThresholdBoost = 0.00f;
                    GhostSize = 0.048f;
                    GhostAspect = 2.15f;
                    GhostCrispness = 0.55f;
                    GhostRing = 0.30f;
                    GhostDispersal = 0.40f;
                    ChromaticDistortion = 0.010f;
                    HaloIntensity = 0.42f;
                    HaloRadius = 0.40f;
                    break;

                case GhostPreset.HexagonalIris:
                    GhostBlades = 6;
                    GhostIntensity = 1.18f;
                    GhostThresholdBoost = 0.00f;
                    GhostSize = 0.052f;
                    GhostAspect = 1.00f;
                    GhostCrispness = 0.88f;
                    GhostRing = 0.45f;
                    GhostDispersal = 0.42f;
                    ChromaticDistortion = 0.008f;
                    HaloIntensity = 0.42f;
                    HaloRadius = 0.38f;
                    break;

                case GhostPreset.OctagonalCinema:
                    GhostBlades = 8;
                    GhostIntensity = 1.15f;
                    GhostThresholdBoost = 0.00f;
                    GhostSize = 0.056f;
                    GhostAspect = 1.00f;
                    GhostCrispness = 0.90f;
                    GhostRing = 0.18f;
                    GhostDispersal = 0.42f;
                    ChromaticDistortion = 0.008f;
                    HaloIntensity = 0.55f;
                    HaloRadius = 0.40f;
                    break;

                case GhostPreset.HaloRing:
                    GhostBlades = 0;
                    GhostIntensity = 0.85f;
                    GhostThresholdBoost = 0.00f;
                    GhostSize = 0.062f;
                    GhostAspect = 1.00f;
                    GhostCrispness = 0.78f;
                    GhostRing = 0.94f;
                    GhostDispersal = 0.44f;
                    ChromaticDistortion = 0.013f;
                    HaloIntensity = 1.15f;
                    HaloRadius = 0.38f;
                    break;
            }
        }

        private void SetStatus(string msg)
        {
            _statusMessage = msg;
            _statusClearTime = Time.unscaledTime + 3.0f;
        }

        public void SaveSettings()
        {
            try
            {
                ConfigNode root = new ConfigNode();
                ConfigNode cfg = root.AddNode("PROCEDURAL_LENS_FLARES");

                cfg.AddValue("EffectEnabled", EffectEnabled);
                cfg.AddValue("DebugLogging", DebugLogging);
                cfg.AddValue("InjectionStage", InjectionStage);
                cfg.AddValue("MasterIntensity", Fmt(MasterIntensity));

                // Eye Adaptation
                cfg.AddValue("Threshold", Fmt(Threshold));
                cfg.AddValue("SoftKnee", Fmt(SoftKnee));
                cfg.AddValue("MaxLuminance", Fmt(MaxLuminance));
                cfg.AddValue("AutoAdaptStrength", Fmt(AutoAdaptStrength));
                cfg.AddValue("AdaptResponse", Fmt(AdaptResponse));
                cfg.AddValue("AdaptSpeedUp", Fmt(AdaptSpeedUp));
                cfg.AddValue("AdaptSpeedDown", Fmt(AdaptSpeedDown));
                cfg.AddValue("MinAutoThreshold", Fmt(MinAutoThreshold));
                cfg.AddValue("MaxAutoThreshold", Fmt(MaxAutoThreshold));
                cfg.AddValue("ReferenceLuminance", Fmt(ReferenceLuminance));
                cfg.AddValue("SpaceCoverageFloor", Fmt(SpaceCoverageFloor));

                // Streaks
                cfg.AddValue("StreakDecay", Fmt(StreakDecay));
                cfg.AddValue("StreakSpread", Fmt(StreakSpread));
                cfg.AddValue("StreakChromatic", Fmt(StreakChromatic));
                cfg.AddValue("StreakIntensity", Fmt(StreakIntensity));
                cfg.AddValue("StreakAngle", Fmt(StreakAngle));
                cfg.AddValue("StreakTintR", Fmt(StreakTint.r));
                cfg.AddValue("StreakTintG", Fmt(StreakTint.g));
                cfg.AddValue("StreakTintB", Fmt(StreakTint.b));

                // Ghosts & Halo
                cfg.AddValue("ActiveGhostPreset", (int)ActiveGhostPreset);
                cfg.AddValue("GhostIntensity", Fmt(GhostIntensity));
                cfg.AddValue("GhostDispersal", Fmt(GhostDispersal));
                cfg.AddValue("ChromaticDistortion", Fmt(ChromaticDistortion));
                cfg.AddValue("GhostThresholdBoost", Fmt(GhostThresholdBoost));
                cfg.AddValue("GhostSize", Fmt(GhostSize));
                cfg.AddValue("GhostAspect", Fmt(GhostAspect));
                cfg.AddValue("GhostBlades", GhostBlades);
                cfg.AddValue("GhostRing", Fmt(GhostRing));
                cfg.AddValue("GhostCrispness", Fmt(GhostCrispness));
                cfg.AddValue("HaloIntensity", Fmt(HaloIntensity));
                cfg.AddValue("HaloRadius", Fmt(HaloRadius));

                // World & Sunflare
                cfg.AddValue("OverrideScattererSunflare", OverrideScattererSunflare);
                cfg.AddValue("SuppressScattererGhosts", SuppressScattererGhosts);
                cfg.AddValue("SunSpikeCount", SunSpikeCount);
                cfg.AddValue("SunCoreHDRGain", Fmt(SunCoreHDRGain));
                cfg.AddValue("SunDiscSize", Fmt(SunDiscSize));
                cfg.AddValue("SunHaloIntensity", Fmt(SunHaloIntensity));
                cfg.AddValue("SunSpikeIntensity", Fmt(SunSpikeIntensity));
                cfg.AddValue("SunSpikeLength", Fmt(SunSpikeLength));
                cfg.AddValue("SunSpikeSharpness", Fmt(SunSpikeSharpness));
                cfg.AddValue("SunSecondarySpikes", Fmt(SunSecondarySpikes));
                cfg.AddValue("SunSpikeAngle", Fmt(SunSpikeAngle));
                cfg.AddValue("SunTintR", Fmt(SunTint.r));
                cfg.AddValue("SunTintG", Fmt(SunTint.g));
                cfg.AddValue("SunTintB", Fmt(SunTint.b));

                cfg.AddValue("OverhaulKSCLights", OverhaulKSCLights);
                cfg.AddValue("ReplaceKSCBeaconFlares", ReplaceKSCBeaconFlares);
                cfg.AddValue("RunwayEdgeBrightness", Fmt(RunwayEdgeBrightness));
                cfg.AddValue("RunwayPinpointTightness", Fmt(RunwayPinpointTightness));
                cfg.AddValue("RunwayEndBrightness", Fmt(RunwayEndBrightness));
                cfg.AddValue("KSCWindowEmissiveScale", Fmt(KSCWindowEmissiveScale));
                cfg.AddValue("KSCBeaconHDRScale", Fmt(KSCBeaconHDRScale));
                cfg.AddValue("KSCBeaconColorR", Fmt(KSCBeaconColor.r));
                cfg.AddValue("KSCBeaconColorG", Fmt(KSCBeaconColor.g));
                cfg.AddValue("KSCBeaconColorB", Fmt(KSCBeaconColor.b));

                // Vessel Light Parts & EVA Helmet
                cfg.AddValue("OverhaulVesselLights", OverhaulVesselLights);
                cfg.AddValue("StripWaterfallLightFlares", StripWaterfallLightFlares);
                cfg.AddValue("StripStockPartLightFlares", StripStockPartLightFlares);
                cfg.AddValue("PartLightHDRBoost", Fmt(PartLightHDRBoost));
                cfg.AddValue("BoostEVAHelmetLights", BoostEVAHelmetLights);
                cfg.AddValue("EVAHelmetHDRBoost", Fmt(EVAHelmetHDRBoost));

                // Window position
                cfg.AddValue("WindowX", Fmt(_windowRect.x));
                cfg.AddValue("WindowY", Fmt(_windowRect.y));

                root.Save(SettingsFilePath);
                if (DebugLogging)
                    Debug.Log("[ProceduralLensFlares] Saved settings to: " + SettingsFilePath);
                SetStatus("Saved Settings.cfg");
            }
            catch (Exception ex)
            {
                Debug.LogError("[ProceduralLensFlares] Failed to save Settings.cfg: " + ex);
                SetStatus("Error saving Settings.cfg (see KSP.log)");
            }
        }

        public void LoadSettings(bool showStatus)
        {
            try
            {
                string path = SettingsFilePath;
                if (!File.Exists(path))
                {
                    if (showStatus)
                        SetStatus("No Settings.cfg found yet.");
                    return;
                }

                ConfigNode root = ConfigNode.Load(path);
                if (root == null)
                    return;

                ConfigNode cfg = root.GetNode("PROCEDURAL_LENS_FLARES");
                if (cfg == null)
                    return;

                EffectEnabled = ReadBool(cfg, "EffectEnabled", EffectEnabled);
                DebugLogging = ReadBool(cfg, "DebugLogging", DebugLogging);
                InjectionStage = Mathf.Clamp(ReadInt(cfg, "InjectionStage", InjectionStage), 0, 2);
                MasterIntensity = ReadFloat(cfg, "MasterIntensity", MasterIntensity);

                Threshold = ReadFloat(cfg, "Threshold", Threshold);
                SoftKnee = ReadFloat(cfg, "SoftKnee", SoftKnee);
                MaxLuminance = ReadFloat(cfg, "MaxLuminance", MaxLuminance);
                AutoAdaptStrength = ReadFloat(cfg, "AutoAdaptStrength", AutoAdaptStrength);
                AdaptResponse = ReadFloat(cfg, "AdaptResponse", AdaptResponse);
                AdaptSpeedUp = ReadFloat(cfg, "AdaptSpeedUp", AdaptSpeedUp);
                AdaptSpeedDown = ReadFloat(cfg, "AdaptSpeedDown", AdaptSpeedDown);
                MinAutoThreshold = ReadFloat(cfg, "MinAutoThreshold", MinAutoThreshold);
                MaxAutoThreshold = ReadFloat(cfg, "MaxAutoThreshold", MaxAutoThreshold);
                ReferenceLuminance = ReadFloat(cfg, "ReferenceLuminance", ReferenceLuminance);
                SpaceCoverageFloor = ReadFloat(cfg, "SpaceCoverageFloor", SpaceCoverageFloor);

                StreakDecay = ReadFloat(cfg, "StreakDecay", StreakDecay);
                StreakSpread = ReadFloat(cfg, "StreakSpread", StreakSpread);
                StreakChromatic = ReadFloat(cfg, "StreakChromatic", StreakChromatic);
                StreakIntensity = ReadFloat(cfg, "StreakIntensity", StreakIntensity);
                StreakAngle = Mathf.Clamp(ReadFloat(cfg, "StreakAngle", StreakAngle), -90f, 90f);

                float tr = Mathf.Clamp01(ReadFloat(cfg, "StreakTintR", StreakTint.r));
                float tg = Mathf.Clamp01(ReadFloat(cfg, "StreakTintG", StreakTint.g));
                float tb = Mathf.Clamp01(ReadFloat(cfg, "StreakTintB", StreakTint.b));
                StreakTint = new Color(tr, tg, tb, 1.0f);

                int presetInt = Mathf.Clamp(ReadInt(cfg, "ActiveGhostPreset", (int)ActiveGhostPreset), 0, 5);
                ActiveGhostPreset = (GhostPreset)presetInt;

                GhostIntensity = ReadFloat(cfg, "GhostIntensity", GhostIntensity);
                GhostDispersal = ReadFloat(cfg, "GhostDispersal", GhostDispersal);
                ChromaticDistortion = ReadFloat(cfg, "ChromaticDistortion", ChromaticDistortion);
                GhostThresholdBoost = ReadFloat(cfg, "GhostThresholdBoost", GhostThresholdBoost);
                GhostSize = ReadFloat(cfg, "GhostSize", GhostSize);
                GhostAspect = ReadFloat(cfg, "GhostAspect", GhostAspect);
                GhostBlades = ReadInt(cfg, "GhostBlades", GhostBlades);
                GhostRing = ReadFloat(cfg, "GhostRing", GhostRing);
                GhostCrispness = ReadFloat(cfg, "GhostCrispness", GhostCrispness);
                HaloIntensity = ReadFloat(cfg, "HaloIntensity", HaloIntensity);
                HaloRadius = ReadFloat(cfg, "HaloRadius", HaloRadius);

                OverrideScattererSunflare = ReadBool(cfg, "OverrideScattererSunflare", OverrideScattererSunflare);
                SuppressScattererGhosts = ReadBool(cfg, "SuppressScattererGhosts", SuppressScattererGhosts);
                SunSpikeCount = SanitizeSunSpikeCount(ReadInt(cfg, "SunSpikeCount", SunSpikeCount));
                SunCoreHDRGain = ReadFloat(cfg, "SunCoreHDRGain", SunCoreHDRGain);
                SunDiscSize = Mathf.Clamp(ReadFloat(cfg, "SunDiscSize", SunDiscSize), 0.05f, 1.0f);
                SunHaloIntensity = Mathf.Clamp(ReadFloat(cfg, "SunHaloIntensity", SunHaloIntensity), 0.0f, 2.0f);
                SunSpikeIntensity = ReadFloat(cfg, "SunSpikeIntensity", SunSpikeIntensity);
                SunSpikeLength = ReadFloat(cfg, "SunSpikeLength", SunSpikeLength);
                SunSpikeSharpness = Mathf.Clamp(ReadFloat(cfg, "SunSpikeSharpness", SunSpikeSharpness), 0.1f, 1.0f);
                SunSecondarySpikes = Mathf.Clamp01(ReadFloat(cfg, "SunSecondarySpikes", SunSecondarySpikes));
                SunSpikeAngle = Mathf.Clamp(ReadFloat(cfg, "SunSpikeAngle", SunSpikeAngle), -90f, 90f);

                float sr = Mathf.Clamp01(ReadFloat(cfg, "SunTintR", SunTint.r));
                float sg = Mathf.Clamp01(ReadFloat(cfg, "SunTintG", SunTint.g));
                float sb = Mathf.Clamp01(ReadFloat(cfg, "SunTintB", SunTint.b));
                SunTint = new Color(sr, sg, sb, 1.0f);

                OverhaulKSCLights = ReadBool(cfg, "OverhaulKSCLights", OverhaulKSCLights);
                ReplaceKSCBeaconFlares = ReadBool(cfg, "ReplaceKSCBeaconFlares", ReplaceKSCBeaconFlares);
                RunwayEdgeBrightness = Mathf.Clamp(ReadFloat(cfg, "RunwayEdgeBrightness", RunwayEdgeBrightness), 0.10f, 12.00f);
                RunwayPinpointTightness = Mathf.Clamp(ReadFloat(cfg, "RunwayPinpointTightness", RunwayPinpointTightness), 0.2f, 4.0f);
                RunwayEndBrightness = ReadFloat(cfg, "RunwayEndBrightness", RunwayEndBrightness);
                KSCWindowEmissiveScale = ReadFloat(cfg, "KSCWindowEmissiveScale", KSCWindowEmissiveScale);
                KSCBeaconHDRScale = ReadFloat(cfg, "KSCBeaconHDRScale", KSCBeaconHDRScale);

                float br = Mathf.Clamp01(ReadFloat(cfg, "KSCBeaconColorR", KSCBeaconColor.r));
                float bg = Mathf.Clamp01(ReadFloat(cfg, "KSCBeaconColorG", KSCBeaconColor.g));
                float bb = Mathf.Clamp01(ReadFloat(cfg, "KSCBeaconColorB", KSCBeaconColor.b));
                KSCBeaconColor = new Color(br, bg, bb, 1.0f);

                // Vessel Light Parts & EVA Helmet
                OverhaulVesselLights = ReadBool(cfg, "OverhaulVesselLights", OverhaulVesselLights);
                StripWaterfallLightFlares = ReadBool(cfg, "StripWaterfallLightFlares", StripWaterfallLightFlares);
                StripStockPartLightFlares = ReadBool(cfg, "StripStockPartLightFlares", StripStockPartLightFlares);
                PartLightHDRBoost = Mathf.Clamp(ReadFloat(cfg, "PartLightHDRBoost", PartLightHDRBoost), 0.5f, 25.0f);
                BoostEVAHelmetLights = ReadBool(cfg, "BoostEVAHelmetLights", BoostEVAHelmetLights);
                EVAHelmetHDRBoost = Mathf.Clamp(ReadFloat(cfg, "EVAHelmetHDRBoost", EVAHelmetHDRBoost), 0.5f, 25.0f);

                float wx = ReadFloat(cfg, "WindowX", _windowRect.x);
                float wy = ReadFloat(cfg, "WindowY", _windowRect.y);
                _windowRect.x = Mathf.Clamp(wx, 0f, Mathf.Max(0f, Screen.width - 120f));
                _windowRect.y = Mathf.Clamp(wy, 0f, Mathf.Max(0f, Screen.height - 120f));

                if (_worldPolisher != null)
                {
                    _worldPolisher.MarkDirty(true, true, true);
                }

                if (_vesselPolisher != null)
                {
                    _vesselPolisher.MarkDirty();
                }

                if (DebugLogging)
                    Debug.Log("[ProceduralLensFlares] Loaded Settings.cfg");
                if (showStatus)
                    SetStatus("Reloaded Settings.cfg");
            }
            catch (Exception ex)
            {
                Debug.LogError("[ProceduralLensFlares] Failed to load Settings.cfg: " + ex);
                if (showStatus)
                    SetStatus("Error loading Settings.cfg");
            }
        }

        private static string Fmt(float v)
        {
            return v.ToString("G6", CultureInfo.InvariantCulture);
        }

        private static float ReadFloat(ConfigNode node, string key, float fallback)
        {
            string val = node.GetValue(key);
            if (string.IsNullOrEmpty(val))
                return fallback;
            float parsed;
            return float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        private static int ReadInt(ConfigNode node, string key, int fallback)
        {
            string val = node.GetValue(key);
            if (string.IsNullOrEmpty(val))
                return fallback;
            int parsed;
            return int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        private static bool ReadBool(ConfigNode node, string key, bool fallback)
        {
            string val = node.GetValue(key);
            if (string.IsNullOrEmpty(val))
                return fallback;
            bool parsed;
            return bool.TryParse(val, out parsed) ? parsed : fallback;
        }

        private bool EnsureShaderLoaded()
        {
            if (_cachedShader != null)
                return true;

            try
            {
                string dllDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                string bundlePath = Path.Combine(dllDir, "procedurallensflares.bundle");

                if (!File.Exists(bundlePath))
                {
                    Debug.LogError("[ProceduralLensFlares] Bundle not found at: " + bundlePath);
                    return false;
                }

                AssetBundle bundle = AssetBundle.LoadFromFile(bundlePath);
                if (bundle == null)
                {
                    Debug.LogError("[ProceduralLensFlares] Failed to load AssetBundle from: " + bundlePath);
                    return false;
                }

                _cachedShader = bundle.LoadAsset<Shader>("Assets/Shaders/ProceduralLensFlares.shader");
                if (_cachedShader == null)
                {
                    foreach (Shader s in bundle.LoadAllAssets<Shader>())
                    {
                        if (s != null && s.name == "Hidden/ProceduralLensFlares")
                        {
                            _cachedShader = s;
                            break;
                        }
                    }
                }

                bundle.Unload(false);

                if (_cachedShader == null || !_cachedShader.isSupported)
                {
                    Debug.LogError("[ProceduralLensFlares] Shader missing or unsupported on this GPU.");
                    return false;
                }

                if (DebugLogging)
                    Debug.Log("[ProceduralLensFlares] v" + ModVersion + " Shader loaded: " + _cachedShader.name);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError("[ProceduralLensFlares] Exception loading bundle: " + ex);
                return false;
            }
        }

        private void OnGUI()
        {
            if (!_showGui)
                return;

            int h = 445;
            if (_activeTab == 1) h = 485;
            else if (_activeTab == 2) h = 535;
            else if (_activeTab == 3) h = 580;
            else if (_activeTab == 4) h = 400;
            else if (_activeTab == 5) h = 515;

            _windowRect.width = 445;
            _windowRect.height = h;
            _windowRect = GUI.Window(849210, _windowRect, DrawDebugWindow, "Procedural Lens Flares v" + ModVersion);
        }

        private void DrawDebugWindow(int id)
        {
            GUILayout.BeginVertical();

            GUILayout.BeginHorizontal();
            EffectEnabled = GUILayout.Toggle(EffectEnabled, " Enable Lens Flares (Alt+F8)");
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("X", GUILayout.Width(26)))
            {
                SetGuiVisible(false);
            }
            GUILayout.EndHorizontal();

            if (!HasTUFX)
            {
                GUILayout.Label("Inactive: Requires TUFX with HDR enabled.");
            }
            else if (_activeHook != null && !_activeHook.CameraAllowHDR)
            {
                GUILayout.Label("Inactive: Enable HDR in your TUFX profile.");
            }

            MasterIntensity = DrawSlider("Master Flare Gain", MasterIntensity, 0.0f, 3.0f, "F2");

            GUILayout.Space(4);
            string[] tabs = { "Exposure", "Streaks", "Ghosts", "World", "Vessel", "Debug" };
            _activeTab = GUILayout.SelectionGrid(_activeTab, tabs, 6);
            GUILayout.Space(6);

            if (_activeTab == 0)
            {
                Threshold = DrawSlider("Base HDR Threshold", Threshold, 0.2f, 10.0f, "F2");
                SoftKnee = DrawSlider("Soft Knee", SoftKnee, 0.05f, 1.0f, "F2");
                AutoAdaptStrength = DrawSlider("Eye Adapt Strength", AutoAdaptStrength, 0.0f, 1.0f, "F2");
                AdaptResponse = DrawSlider("Adapt Curve Slope", AdaptResponse, 0.15f, 1.0f, "F2");
                SpaceCoverageFloor = DrawSlider("Space Lit Cutoff", SpaceCoverageFloor, 0.005f, 0.15f, "F3");
                MinAutoThreshold = DrawSlider("Night Min Thresh", MinAutoThreshold, 0.30f, 3.0f, "F2");
                MaxAutoThreshold = DrawSlider("Day Max Thresh", MaxAutoThreshold, 2.0f, 12.0f, "F2");
                AdaptSpeedUp = DrawSlider("Adapt Speed (Bright)", AdaptSpeedUp, 0.2f, 8.0f, "F1");
                AdaptSpeedDown = DrawSlider("Adapt Speed (Dark)", AdaptSpeedDown, 0.2f, 6.0f, "F1");
                MaxLuminance = DrawSlider("HDR Peak Clamp", MaxLuminance, 5.0f, 100.0f, "F0");
            }
            else if (_activeTab == 1)
            {
                StreakIntensity = DrawSlider("Streak Intensity", StreakIntensity, 0.0f, 4.0f, "F2");
                StreakDecay = DrawSlider("Streak Length", StreakDecay, 0.85f, 0.992f, "F3");
                StreakSpread = DrawSlider("Streak Spread", StreakSpread, 0.4f, 2.0f, "F2");
                StreakChromatic = DrawSlider("Wing Dispersion", StreakChromatic, 0.0f, 1.0f, "F2");

                GUILayout.BeginHorizontal();
                GUILayout.Label("Streak Angle: " + StreakAngle.ToString("F1") + " deg", GUILayout.Width(180));
                StreakAngle = GUILayout.HorizontalSlider(StreakAngle, -90.0f, 90.0f);
                if (GUILayout.Button("0", GUILayout.Width(24)))
                    StreakAngle = 0.0f;
                GUILayout.EndHorizontal();

                GUILayout.Space(5);
                GUILayout.Label("Streak Color Tint Presets:");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Anam Blue")) StreakTint = new Color(0.55f, 0.80f, 1.00f, 1f);
                if (GUILayout.Button("Cinema Cyan")) StreakTint = new Color(0.84f, 0.93f, 1.00f, 1f);
                if (GUILayout.Button("Pure White")) StreakTint = new Color(1.00f, 1.00f, 1.00f, 1f);
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Warm Gold")) StreakTint = new Color(1.00f, 0.88f, 0.65f, 1f);
                if (GUILayout.Button("Amber")) StreakTint = new Color(1.00f, 0.68f, 0.38f, 1f);
                if (GUILayout.Button("Violet")) StreakTint = new Color(0.82f, 0.68f, 1.00f, 1f);
                GUILayout.EndHorizontal();

                GUILayout.Space(4);
                float r = DrawSlider("Tint Red", StreakTint.r, 0.0f, 1.0f, "F2");
                float g = DrawSlider("Tint Green", StreakTint.g, 0.0f, 1.0f, "F2");
                float b = DrawSlider("Tint Blue", StreakTint.b, 0.0f, 1.0f, "F2");
                StreakTint = new Color(r, g, b, 1.0f);
            }
            else if (_activeTab == 2)
            {
                string[] presetLabels = { "Off", "Clean", "Anam. Oval", "6-Hex Iris", "8-Oct Cinema", "Halo Ring" };
                int nextPreset = GUILayout.SelectionGrid((int)ActiveGhostPreset, presetLabels, 3);
                if (nextPreset != (int)ActiveGhostPreset)
                {
                    ApplyGhostPreset((GhostPreset)nextPreset);
                }

                GUILayout.Space(4);
                string[] bladeLabels = { "Circle", "5-Pen", "6-Hex", "7-Hep", "8-Oct" };
                int[] bladeValues = { 0, 5, 6, 7, 8 };
                int curIdx = Array.IndexOf(bladeValues, GhostBlades);
                if (curIdx < 0) curIdx = 0;
                int newIdx = GUILayout.SelectionGrid(curIdx, bladeLabels, 5);
                GhostBlades = bladeValues[newIdx];

                GUILayout.Space(4);
                GhostIntensity = DrawSlider("Ghost Intensity", GhostIntensity, 0.0f, 2.5f, "F2");
                GhostCrispness = DrawSlider("Ghost Crispness", GhostCrispness, 0.0f, 1.0f, "F2");
                GhostThresholdBoost = DrawSlider("Ghost Extra Cutoff", GhostThresholdBoost, 0.0f, 6.0f, "F2");
                GhostSize = DrawSlider("Ghost Size", GhostSize, 0.015f, 0.12f, "F3");
                GhostAspect = DrawSlider("Ghost Aspect Squash", GhostAspect, 0.6f, 2.6f, "F2");
                GhostRing = DrawSlider("Ghost Iris Rim", GhostRing, 0.0f, 1.0f, "F2");
                GhostDispersal = DrawSlider("Ghost Axis Spread", GhostDispersal, 0.15f, 0.75f, "F2");
                ChromaticDistortion = DrawSlider("Chromatic Shift", ChromaticDistortion, 0.0f, 0.025f, "F3");
                HaloIntensity = DrawSlider("Halo Ring Intensity", HaloIntensity, 0.0f, 1.5f, "F2");
                HaloRadius = DrawSlider("Halo Ring Radius", HaloRadius, 0.18f, 0.65f, "F2");
            }
            else if (_activeTab == 3)
            {
                bool sunChanged = false;
                bool sunTexChanged = false;
                bool kscChanged = false;
                bool kscTexChanged = false;

                _worldScrollPos = GUILayout.BeginScrollView(_worldScrollPos, GUILayout.Height(420));

                GUILayout.Label("-- HDR Scatterer Sunflare --");
                bool newSunOverride = GUILayout.Toggle(OverrideScattererSunflare, " Override Scatterer Sunflare (HDR)");
                if (newSunOverride != OverrideScattererSunflare) { OverrideScattererSunflare = newSunOverride; sunChanged = true; }

                bool newSuppress = GUILayout.Toggle(SuppressScattererGhosts, " Suppress Scatterer Built-In Ghosts");
                if (newSuppress != SuppressScattererGhosts) { SuppressScattererGhosts = newSuppress; sunChanged = true; }

                GUILayout.Label("Sun Diffraction Spikes:");
                int spikeIdx = Array.IndexOf(ValidSunSpikeCounts, SunSpikeCount);
                if (spikeIdx < 0) spikeIdx = 4; // 6-Pt
                int nextSpikeIdx = GUILayout.SelectionGrid(spikeIdx, SunSpikeLabels, 4);
                if (nextSpikeIdx != spikeIdx)
                {
                    SunSpikeCount = ValidSunSpikeCounts[nextSpikeIdx];
                    sunChanged = true;
                    sunTexChanged = true;
                }

                float nextCore = DrawSlider("Sun Core HDR Gain", SunCoreHDRGain, 0.5f, 8.0f, "F2", 165);
                if (Mathf.Abs(nextCore - SunCoreHDRGain) > 0.001f) { SunCoreHDRGain = nextCore; sunChanged = true; sunTexChanged = true; }

                float nextDisc = DrawSlider("Sun Disc Size", SunDiscSize, 0.05f, 1.00f, "F2", 165);
                if (Mathf.Abs(nextDisc - SunDiscSize) > 0.001f) { SunDiscSize = nextDisc; sunChanged = true; sunTexChanged = true; }

                float nextHalo = DrawSlider("Sun Core Halo", SunHaloIntensity, 0.0f, 2.00f, "F2", 165);
                if (Mathf.Abs(nextHalo - SunHaloIntensity) > 0.001f) { SunHaloIntensity = nextHalo; sunChanged = true; sunTexChanged = true; }

                float nextSpikes = DrawSlider("Sun Spike Intensity", SunSpikeIntensity, 0.0f, 3.0f, "F2", 165);
                if (Mathf.Abs(nextSpikes - SunSpikeIntensity) > 0.001f) { SunSpikeIntensity = nextSpikes; sunChanged = true; sunTexChanged = true; }

                float nextLen = DrawSlider("Sun Spike Length", SunSpikeLength, 0.15f, 1.00f, "F2", 165);
                if (Mathf.Abs(nextLen - SunSpikeLength) > 0.001f) { SunSpikeLength = nextLen; sunChanged = true; sunTexChanged = true; }

                float nextSharp = DrawSlider("Sun Spike Sharpness", SunSpikeSharpness, 0.10f, 1.00f, "F2", 165);
                if (Mathf.Abs(nextSharp - SunSpikeSharpness) > 0.001f) { SunSpikeSharpness = nextSharp; sunChanged = true; sunTexChanged = true; }

                float nextSec = DrawSlider("Secondary Spikes", SunSecondarySpikes, 0.0f, 1.00f, "F2", 165);
                if (Mathf.Abs(nextSec - SunSecondarySpikes) > 0.001f) { SunSecondarySpikes = nextSec; sunChanged = true; sunTexChanged = true; }

                GUILayout.BeginHorizontal();
                GUILayout.Label("Sun Spike Angle: " + SunSpikeAngle.ToString("F1") + " deg", GUILayout.Width(165));
                float nextAng = GUILayout.HorizontalSlider(SunSpikeAngle, -90.0f, 90.0f);
                if (GUILayout.Button("0", GUILayout.Width(24)))
                    nextAng = 0.0f;
                GUILayout.EndHorizontal();
                if (Mathf.Abs(nextAng - SunSpikeAngle) > 0.05f) { SunSpikeAngle = nextAng; sunChanged = true; sunTexChanged = true; }

                GUILayout.Space(3);
                GUILayout.Label("Sun Color Tint:");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("White")) { SunTint = new Color(1.00f, 1.00f, 1.00f, 1f); sunChanged = true; sunTexChanged = true; }
                if (GUILayout.Button("Warm")) { SunTint = new Color(1.00f, 0.94f, 0.84f, 1f); sunChanged = true; sunTexChanged = true; }
                if (GUILayout.Button("Golden")) { SunTint = new Color(1.00f, 0.85f, 0.64f, 1f); sunChanged = true; sunTexChanged = true; }
                if (GUILayout.Button("Cool")) { SunTint = new Color(0.86f, 0.94f, 1.00f, 1f); sunChanged = true; sunTexChanged = true; }
                GUILayout.EndHorizontal();

                float sr = DrawSlider("Sun Tint Red", SunTint.r, 0.2f, 1.0f, "F2", 165);
                float sg = DrawSlider("Sun Tint Green", SunTint.g, 0.2f, 1.0f, "F2", 165);
                float sb = DrawSlider("Sun Tint Blue", SunTint.b, 0.2f, 1.0f, "F2", 165);
                if (Mathf.Abs(sr - SunTint.r) > 0.001f || Mathf.Abs(sg - SunTint.g) > 0.001f || Mathf.Abs(sb - SunTint.b) > 0.001f)
                {
                    SunTint = new Color(sr, sg, sb, 1.0f);
                    sunChanged = true;
                    sunTexChanged = true;
                }

                GUILayout.Space(8);
                GUILayout.Label("-- Launch Site & Airfield Lights --");
                bool newKsc = GUILayout.Toggle(OverhaulKSCLights, " Overhaul Site & Airfield Emissives");
                if (newKsc != OverhaulKSCLights) { OverhaulKSCLights = newKsc; kscChanged = true; }

                bool newBeacon = GUILayout.Toggle(ReplaceKSCBeaconFlares, " Replace Stock Flares (Beacons / Runway)");
                if (newBeacon != ReplaceKSCBeaconFlares) { ReplaceKSCBeaconFlares = newBeacon; kscChanged = true; }

                string edgeLabel = ReplaceKSCBeaconFlares ? "Runway Edge Bulb HDR" : "Runway Edge Sprite";
                float nextEdge = DrawSlider(edgeLabel, RunwayEdgeBrightness, 0.10f, 12.00f, "F2", 165);
                if (Mathf.Abs(nextEdge - RunwayEdgeBrightness) > 0.001f) { RunwayEdgeBrightness = nextEdge; kscChanged = true; }

                if (!ReplaceKSCBeaconFlares)
                {
                    float nextTight = DrawSlider("Sprite Tightness", RunwayPinpointTightness, 0.20f, 4.00f, "F2", 165);
                    if (Mathf.Abs(nextTight - RunwayPinpointTightness) > 0.001f) { RunwayPinpointTightness = nextTight; kscChanged = true; kscTexChanged = true; }
                }

                float nextEnd = DrawSlider("Glideslope Lens HDR", RunwayEndBrightness, 0.50f, 15.00f, "F2", 165);
                if (Mathf.Abs(nextEnd - RunwayEndBrightness) > 0.001f) { RunwayEndBrightness = nextEnd; kscChanged = true; }

                float nextWin = DrawSlider("Building Window Scale", KSCWindowEmissiveScale, 0.15f, 2.00f, "F2", 165);
                if (Mathf.Abs(nextWin - KSCWindowEmissiveScale) > 0.001f) { KSCWindowEmissiveScale = nextWin; kscChanged = true; }

                GUILayout.Space(4);
                GUILayout.Label("-- Tower Beacon HDR & Color --");
                float nextBeacon = DrawSlider("Tower Beacon HDR", KSCBeaconHDRScale, 0.50f, 30.00f, "F2", 165);
                if (Mathf.Abs(nextBeacon - KSCBeaconHDRScale) > 0.001f) { KSCBeaconHDRScale = nextBeacon; kscChanged = true; }

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Stock")) { KSCBeaconColor = new Color(1.00f, 0.430f, 0.390f, 1f); KSCBeaconHDRScale = 20.00f; kscChanged = true; }
                if (GUILayout.Button("Deep Red")) { KSCBeaconColor = new Color(1.00f, 0.010f, 0.003f, 1f); KSCBeaconHDRScale = 20.00f; kscChanged = true; }
                if (GUILayout.Button("Av Red")) { KSCBeaconColor = new Color(1.00f, 0.030f, 0.008f, 1f); KSCBeaconHDRScale = 20.00f; kscChanged = true; }
                if (GUILayout.Button("Orange")) { KSCBeaconColor = new Color(1.00f, 0.140f, 0.015f, 1f); KSCBeaconHDRScale = 20.00f; kscChanged = true; }
                if (GUILayout.Button("Amber")) { KSCBeaconColor = new Color(1.00f, 0.450f, 0.030f, 1f); KSCBeaconHDRScale = 20.00f; kscChanged = true; }
                GUILayout.EndHorizontal();

                float br = DrawSlider("Beacon Red", KSCBeaconColor.r, 0.0f, 1.0f, "F3", 165);
                float bg = DrawSlider("Beacon Green", KSCBeaconColor.g, 0.0f, 1.0f, "F3", 165);
                float bb = DrawSlider("Beacon Blue", KSCBeaconColor.b, 0.0f, 1.0f, "F3", 165);
                if (Mathf.Abs(br - KSCBeaconColor.r) > 0.0005f || Mathf.Abs(bg - KSCBeaconColor.g) > 0.0005f || Mathf.Abs(bb - KSCBeaconColor.b) > 0.0005f)
                {
                    KSCBeaconColor = new Color(br, bg, bb, 1.0f);
                    kscChanged = true;
                }

                GUILayout.EndScrollView();

                if (_worldPolisher != null)
                {
                    if (sunChanged) _worldPolisher.MarkDirty(true, false, false, sunTexChanged);
                    if (kscChanged) _worldPolisher.MarkDirty(false, true, kscTexChanged, false);
                }
            }
            else if (_activeTab == 4)
            {
                bool vesselChanged = false;

                GUILayout.Label("-- Vessel Light Parts & Landing Gear --");
                GUILayout.Label("(Engines and cockpit windows are untouched)");

                bool nextOverhaul = GUILayout.Toggle(OverhaulVesselLights, " Boost Light Part Lenses (Syncs w/ PAW)");
                if (nextOverhaul != OverhaulVesselLights) { OverhaulVesselLights = nextOverhaul; vesselChanged = true; }

                bool nextStripWF = GUILayout.Toggle(StripWaterfallLightFlares, " Strip Waterfall Baked Flares on Light Parts");
                if (nextStripWF != StripWaterfallLightFlares) { StripWaterfallLightFlares = nextStripWF; vesselChanged = true; }

                bool nextStripStock = GUILayout.Toggle(StripStockPartLightFlares, " Strip Stock Flares on Light Parts & Gear");
                if (nextStripStock != StripStockPartLightFlares) { StripStockPartLightFlares = nextStripStock; vesselChanged = true; }

                float nextPartHDR = DrawSlider("Light Lens HDR Boost", PartLightHDRBoost, 0.50f, 25.00f, "F2", 180);
                if (Mathf.Abs(nextPartHDR - PartLightHDRBoost) > 0.001f) { PartLightHDRBoost = nextPartHDR; vesselChanged = true; }

                GUILayout.Space(8);
                GUILayout.Label("-- EVA Kerbal Helmet Lights --");
                bool nextEva = GUILayout.Toggle(BoostEVAHelmetLights, " Boost EVA Helmet Lights (HDR)");
                if (nextEva != BoostEVAHelmetLights) { BoostEVAHelmetLights = nextEva; vesselChanged = true; }

                float nextEvaHDR = DrawSlider("EVA Helmet HDR Boost", EVAHelmetHDRBoost, 0.50f, 25.00f, "F2", 180);
                if (Mathf.Abs(nextEvaHDR - EVAHelmetHDRBoost) > 0.001f) { EVAHelmetHDRBoost = nextEvaHDR; vesselChanged = true; }

                if (_vesselPolisher != null)
                {
                    if (vesselChanged) _vesselPolisher.MarkDirty();
                }
                else
                {
                    GUILayout.Space(6);
                    GUILayout.Label("Vessel light overhaul is active in Flight scene.");
                }
            }
            else if (_activeTab == 5)
            {
                GUILayout.Label("-- Pipeline Injection & Visualization --");
                string[] stages = { "Pre-TUFX", "BeforeImgFX", "Post-TUFX" };
                InjectionStage = GUILayout.SelectionGrid(InjectionStage, stages, 3);
                DebugLogging = GUILayout.Toggle(DebugLogging, " Debug Logging (KSP.log)");

                GUILayout.Space(3);
                string[] modes = { "Normal", "Buffer Only", "HDR Map" };
                DebugMode = GUILayout.SelectionGrid(DebugMode, modes, 3);

                if (DebugMode == 2)
                {
                    GUILayout.Label("Gray<1 | Cyan 1-2.5 | Yel 2.5-6 | Red 6-15 | Wht>15");
                }

                GUILayout.Space(4);
                if (!HasTUFX)
                {
                    GUILayout.Label("Status: Inactive (TUFX not detected)");
                }
                else if (_activeHook != null && !_activeHook.CameraAllowHDR)
                {
                    GUILayout.Label("Status: Inactive (Enable HDR in TUFX profile)");
                }
                else if (_activeHook != null)
                {
                    string camTag = IsUsingPlanetariumCamera ? "Map" : "Flt";
                    GUILayout.Label(string.Format(
                        "[{0}] Lum:{1:F3} | Thresh:{2:F2} | Lit:{3:F0}% | HDR:OK",
                        camTag,
                        _activeHook.AdaptedLuminance,
                        _activeHook.EffectiveThreshold,
                        _activeHook.LitCoverage * 100f));
                }

                GUILayout.Space(10);
                GUILayout.Label("-- World & Launch Site Hooks --");
                if (_worldPolisher != null)
                {
                    GUILayout.Label(string.Format(
                        "Sun:{0} | Rwy:{1} | Bldgs:{2} | Beacons:{3}",
                        _worldPolisher.HookedSunflareCount,
                        _worldPolisher.HookedRunwayCount,
                        _worldPolisher.HookedBuildingCount,
                        _worldPolisher.HookedBeaconCount));

                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Rescan Scene"))
                    {
                        _worldPolisher.RescanScene();
                        SetStatus("Rescanned Scatterer & site lights.");
                    }
                    if (GUILayout.Button("Log World Hooks"))
                    {
                        _worldPolisher.LogDiagnostics();
                        SetStatus("Wrote world hook summary to KSP.log");
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.Space(10);
                GUILayout.Label("-- Vessel Light & EVA Hooks --");
                if (_vesselPolisher != null)
                {
                    GUILayout.Label(string.Format(
                        "Lights:{0} | WF:{1} | StockFlares:{2} | EVA:{3}",
                        _vesselPolisher.HookedLightPartCount,
                        _vesselPolisher.HookedWaterfallFlareCount,
                        _vesselPolisher.HookedStockFlareCount,
                        _vesselPolisher.HookedEVACount));

                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button("Rescan Vessels"))
                    {
                        _vesselPolisher.RescanLoadedVessels();
                        SetStatus("Rescanned loaded vessel lights & EVA.");
                    }
                    if (GUILayout.Button("Log Vessel Hooks"))
                    {
                        _vesselPolisher.LogDiagnostics();
                        SetStatus("Wrote vessel light summary to KSP.log");
                    }
                    GUILayout.EndHorizontal();
                }
                else
                {
                    GUILayout.Label("Vessel hooks are active in Flight scene.");
                }
            }

            GUILayout.FlexibleSpace();
            GUILayout.Space(4);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Save .cfg"))
                SaveSettings();
            if (GUILayout.Button("Reload"))
                LoadSettings(true);
            if (GUILayout.Button("Reset Defaults"))
                ResetToDefaults(true);
            GUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_statusMessage) && Time.unscaledTime < _statusClearTime)
            {
                GUILayout.Label(_statusMessage);
            }

            GUILayout.EndVertical();
            GUI.DragWindow();
        }

        private float DrawSlider(string label, float value, float min, float max, string fmt, float labelWidth = 180f)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label + ": " + value.ToString(fmt), GUILayout.Width(labelWidth));
            value = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.EndHorizontal();
            return value;
        }

        private void OnDestroy()
        {
            GameEvents.onGUIApplicationLauncherReady.Remove(OnAppLauncherReady);
            GameEvents.onGUIApplicationLauncherDestroyed.Remove(OnAppLauncherDestroyed);
            GameEvents.OnCameraChange.Remove(OnCameraModeChanged);
            MapView.OnEnterMapView -= OnMapViewToggled;
            MapView.OnExitMapView -= OnMapViewToggled;
            RemoveToolbarButton();

            if (_appIcon != null)
            {
                Destroy(_appIcon);
                _appIcon = null;
            }

            if (_vesselPolisher != null)
            {
                Destroy(_vesselPolisher);
                _vesselPolisher = null;
            }

            if (_worldPolisher != null)
            {
                Destroy(_worldPolisher);
                _worldPolisher = null;
            }

            if (_flightHook != null)
            {
                Destroy(_flightHook);
                _flightHook = null;
            }

            if (_mapHook != null)
            {
                Destroy(_mapHook);
                _mapHook = null;
            }
        }
    }
}