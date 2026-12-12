using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace ProceduralLensFlares
{
    // =========================================================================
    // ProceduralLensFlares v1.0.0 — HDR Scatterer Sunflare & Launch Site Lights
    // =========================================================================
    public class WorldLightingPolisher : MonoBehaviour
    {
        public struct ScattererSunDrawEntry
        {
            public Material Mat;
            public Mesh ScreenMesh;
            public int FlarePropId;
            public int SpikesPropId;
            public int Ghost1PropId;
            public int Ghost2PropId;
            public int Ghost3PropId;
            public bool HasFlareColor;
            public Vector4 OrigFlareColor;
        }

        private ProceduralLensFlareController _controller;

        private Texture2D _sunCoreTex;
        private Texture2D _sunSpikesTex;

        // Persistent 1x1 transparent-black fallback used to silence Scatterer's Screen-blended
        // core/spikes/ghost slots and suppressed runway edge sprite slots safely.
        private static Texture2D _clearTex;
        private static Mesh _fallbackFullscreenQuad;

        // Cached reflection members on Scatterer (resolved once via AssemblyLoader, zero per-frame lookup)
        private static bool _scattererReflectionInit;
        private static bool _scattererAvailable;
        private static PropertyInfo _piScattererInstance;
        private static FieldInfo _fiScattererInstance;
        private static FieldInfo _fiScattererSunflareManager;
        private static FieldInfo _fiSFM_SunFlares;

        private static Type _cachedSunFlareType;
        private static FieldInfo _fiSF_SunglareMaterial;
        private static FieldInfo _fiSF_FlareRendering;
        private static FieldInfo _fiSF_ScreenMesh;
        private static FieldInfo _fiSF_SunflareGameObject;
        private static FieldInfo _fiSF_SyntaxVersion;
        private static FieldInfo _fiSF_SettingsV1;
        private static FieldInfo _fiSF_SettingsV2;
        private static FieldInfo _fiSF_TexturesDictionary;

        private static FieldInfo _fiV1_AssetPath;
        private static FieldInfo _fiV1_FlareColor;
        private static FieldInfo _fiV2_FlareColor;
        private static FieldInfo _fiV2_Flares;
        private static FieldInfo _fiV2_Ghosts;
        private static FieldInfo _fiFlareItem_Texture;
        private static FieldInfo _fiGhostItem_Texture;

        private static readonly int ID_MainTex = Shader.PropertyToID("_MainTex");
        private static readonly int ID_EmissiveColor = Shader.PropertyToID("_EmissiveColor");
        private static readonly int ID_TintColor = Shader.PropertyToID("_TintColor");
        private static readonly int ID_Color = Shader.PropertyToID("_Color");
        private static readonly int ID_FlareColor = Shader.PropertyToID("flareColor");

        private const int MaxSunCatchupAttempts = 12;
        private const int MaxOrigLookupAttempts = 3;
        private const float MaxSiteScanAltitudeMeters = 60000f;

        private class SharpenedAtlasEntry
        {
            public Texture OrigTexture;
            public int Width;
            public int Height;
            public float[] NormalizedIntensity;
            public float MaxPeak;
            public Texture2D OutputTex;
            public float BuiltTightness = -1f;
        }

        private readonly Dictionary<int, SharpenedAtlasEntry> _sharpenedAtlases = new Dictionary<int, SharpenedAtlasEntry>();
        private readonly List<int> _pruneIdBuffer = new List<int>(16);

        private bool _sunDirty = true;
        private bool _sunTexDirty = true;
        private bool _kscDirty = true;
        private bool _kscTexDirty = true;
        private int _kscConfigVersion = 1;
        private bool _lastUseAdditiveSun;

        private int _sunCatchupAttempts = 0;
        private bool _sunCatchupComplete = false;
        private float _lastSunCatchupTime = -10f;
        private float _lastSunCountCheckTime = -10f;
        private int _lastKnownScattererDictCount = -1;

        private bool _siteScanPendingAfterFlightReady = false;
        private float _siteScanDelayedAt = -1f;
        private Vector3 _lastSiteScanPos = Vector3.zero;
        private bool _hasCompletedSiteScan = false;

        private float _lastSunApplyTime = -10f;
        private float _lastSunTexRebuildTime = -10f;
        private float _lastKscUpdateTime = -10f;

        private int _lastBuiltSpikeCount = -1;
        private float _lastBuiltSpikeLen = -1f;
        private float _lastBuiltSpikeInt = -1f;
        private float _lastBuiltSpikeSharp = -1f;
        private float _lastBuiltSecSpikes = -1f;
        private float _lastBuiltSpikeAngle = -999f;
        private float _lastBuiltCoreGain = -1f;
        private float _lastBuiltDiscSize = -1f;
        private float _lastBuiltHaloInt = -1f;
        private Color _lastBuiltSunTint = Color.clear;

        private readonly MaterialPropertyBlock _sharedMPB = new MaterialPropertyBlock();

        private class ScattererMatHook
        {
            public Material Mat;
            public MonoBehaviour OwnerComponent;
            public Mesh ScreenMesh;
            public int DetectedSyntaxVersion;
            public int LastDictCount;
            public string AssetPathFilter;
            public bool WasOverridden;
            public int OrigLookupAttempts;
            public bool OrigDataResolved;

            public string SpikesProp;
            public string FlareProp;
            public string Ghost1Prop;
            public string Ghost2Prop;
            public string Ghost3Prop;

            public int SpikesPropId;
            public int FlarePropId;
            public int Ghost1PropId;
            public int Ghost2PropId;
            public int Ghost3PropId;

            public Texture OrigSpikes;
            public Texture OrigFlare;
            public Texture OrigGhost1;
            public Texture OrigGhost2;
            public Texture OrigGhost3;

            public bool HasFlareColor;
            public Vector4 OrigFlareColor;
            public bool HasFlareSettings;
            public bool HasSpikesSettings;
        }

        private class ScaledSunRendererHook
        {
            public Renderer Renderer;
            public bool OrigEnabled;
        }

        private enum KSCLightRole
        {
            RunwayEdge,
            RunwayEnd,
            RunwayEndFlare,
            KSCBeaconFlare,
            BuildingWindow,
            BuildingBeacon
        }

        private class KSCLightHook
        {
            public Renderer Renderer;
            public KSCLightRole Role;
            public bool IsSpriteShader;
            public bool IsParticlesAdditive;
            public bool HasEmissiveSlot;
            public bool OrigRendererEnabled;
            public Material[] OrigSharedMats;
            public Material[] ClonedMats;
            public bool[] MatIsSprite;
            public bool[] MatIsEmissive;
            public Texture[] OrigTextures;
            public Color[] OrigColors;

            public GameObject ReplacementBulb;
            public Material ReplacementMat;

            // Cached state to avoid per-frame sharedMaterials reads and redundant GPU/MPB writes
            public bool UsingClonedMats;
            public bool HasAppliedState;
            public bool LastAppliedEnable;
            public bool LastAppliedReplaceFlares;
            public bool LastAppliedHierarchyActive;
            public float LastAppliedNightFactor = -1f;
            public int LastAppliedConfigVersion = -1;
        }

        private readonly Dictionary<int, ScattererMatHook> _sunHooks = new Dictionary<int, ScattererMatHook>();
        private readonly Dictionary<int, ScaledSunRendererHook> _scaledSunHooks = new Dictionary<int, ScaledSunRendererHook>();
        private readonly Dictionary<int, KSCLightHook> _kscHooks = new Dictionary<int, KSCLightHook>();

        public int HookedSunflareCount { get { return _sunHooks.Count; } }
        public int HookedRunwayCount { get; private set; }
        public int HookedBuildingCount { get; private set; }
        public int HookedBeaconCount { get; private set; }

        private static Texture2D EnsureClearTexture()
        {
            if (_clearTex == null)
            {
                _clearTex = new Texture2D(1, 1, TextureFormat.RGBA32, false)
                {
                    name = "PLF_ClearBlackTex",
                    wrapMode = TextureWrapMode.Clamp,
                    filterMode = FilterMode.Point,
                    hideFlags = HideFlags.HideAndDontSave
                };
                _clearTex.SetPixel(0, 0, Color.clear);
                _clearTex.Apply(false, false);
            }
            return _clearTex;
        }

        private static Mesh EnsureFallbackQuad()
        {
            if (_fallbackFullscreenQuad == null)
            {
                _fallbackFullscreenQuad = new Mesh
                {
                    name = "PLF_SunFallbackQuad",
                    hideFlags = HideFlags.HideAndDontSave
                };
                _fallbackFullscreenQuad.vertices = new Vector3[]
                {
                    new Vector3(-1f, -1f, 0f),
                    new Vector3( 1f, -1f, 0f),
                    new Vector3( 1f,  1f, 0f),
                    new Vector3(-1f,  1f, 0f)
                };
                _fallbackFullscreenQuad.uv = new Vector2[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, 1f)
                };
                _fallbackFullscreenQuad.triangles = new int[] { 0, 2, 1, 0, 3, 2 };
                _fallbackFullscreenQuad.bounds = new Bounds(Vector3.zero, Vector3.one * 100000f);
            }
            return _fallbackFullscreenQuad;
        }

        private static void EnsureScattererReflection()
        {
            if (_scattererReflectionInit)
                return;
            _scattererReflectionInit = true;

            if (AssemblyLoader.loadedAssemblies == null)
                return;

            Assembly scattererAsm = null;
            for (int i = 0; i < AssemblyLoader.loadedAssemblies.Count; i++)
            {
                var loaded = AssemblyLoader.loadedAssemblies[i];
                if (loaded != null && loaded.assembly != null && loaded.name != null &&
                    loaded.name.Equals("Scatterer", StringComparison.OrdinalIgnoreCase))
                {
                    scattererAsm = loaded.assembly;
                    break;
                }
            }

            if (scattererAsm == null)
                return;

            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags statFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            Type mainType = scattererAsm.GetType("Scatterer.Scatterer");
            if (mainType == null)
                return;

            _piScattererInstance = mainType.GetProperty("Instance", statFlags);
            _fiScattererInstance = mainType.GetField("instance", statFlags);
            _fiScattererSunflareManager = mainType.GetField("sunflareManager", instFlags);

            if (_fiScattererSunflareManager != null)
            {
                Type sfmType = _fiScattererSunflareManager.FieldType;
                _fiSFM_SunFlares = sfmType.GetField("scattererSunFlares", instFlags);
                if (_fiSFM_SunFlares == null)
                {
                    FieldInfo[] sfmFields = sfmType.GetFields(instFlags);
                    for (int i = 0; i < sfmFields.Length; i++)
                    {
                        if (typeof(IDictionary).IsAssignableFrom(sfmFields[i].FieldType))
                        {
                            _fiSFM_SunFlares = sfmFields[i];
                            break;
                        }
                    }
                }
            }

            Type sfType = scattererAsm.GetType("Scatterer.SunFlare");
            if (sfType != null)
            {
                EnsureSunFlareReflection(sfType);
            }

            _scattererAvailable =
                (_piScattererInstance != null || _fiScattererInstance != null) &&
                _fiScattererSunflareManager != null &&
                _fiSFM_SunFlares != null;
        }

        private static void EnsureSunFlareReflection(Type t)
        {
            if (t == null || _cachedSunFlareType == t)
                return;

            _cachedSunFlareType = t;
            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags allFlags = instFlags | BindingFlags.Static;

            _fiSF_SunglareMaterial = t.GetField("sunglareMaterial", instFlags);
            _fiSF_FlareRendering = t.GetField("flareRendering", instFlags);
            _fiSF_ScreenMesh = t.GetField("screenMesh", instFlags);
            _fiSF_SunflareGameObject = t.GetField("sunflareGameObject", instFlags);
            _fiSF_SyntaxVersion = t.GetField("syntaxVersion", instFlags);
            _fiSF_SettingsV1 = t.GetField("settingsV1", instFlags);
            _fiSF_SettingsV2 = t.GetField("settingsV2", instFlags);
            _fiSF_TexturesDictionary = t.GetField("texturesDictionary", allFlags);

            if (_fiSF_SunglareMaterial == null || _fiSF_TexturesDictionary == null)
            {
                FieldInfo[] fields = t.GetFields(allFlags);
                for (int i = 0; i < fields.Length; i++)
                {
                    FieldInfo fi = fields[i];
                    if (_fiSF_SunglareMaterial == null && !fi.IsStatic && fi.FieldType == typeof(Material) &&
                        fi.Name.IndexOf("extinction", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        _fiSF_SunglareMaterial = fi;
                    }
                    else if (_fiSF_TexturesDictionary == null && typeof(IDictionary).IsAssignableFrom(fi.FieldType))
                    {
                        _fiSF_TexturesDictionary = fi;
                    }
                }
            }

            if (_fiSF_SettingsV1 != null)
            {
                Type v1Type = _fiSF_SettingsV1.FieldType;
                _fiV1_AssetPath = v1Type.GetField("assetPath", instFlags);
                _fiV1_FlareColor = v1Type.GetField("flareColor", instFlags);
            }

            if (_fiSF_SettingsV2 != null)
            {
                Type v2Type = _fiSF_SettingsV2.FieldType;
                _fiV2_FlareColor = v2Type.GetField("flareColor", instFlags);
                _fiV2_Flares = v2Type.GetField("flares", instFlags);
                _fiV2_Ghosts = v2Type.GetField("ghosts", instFlags);

                if (_fiV2_Flares != null && _fiV2_Flares.FieldType.IsGenericType)
                {
                    Type[] args = _fiV2_Flares.FieldType.GetGenericArguments();
                    if (args.Length == 1)
                        _fiFlareItem_Texture = args[0].GetField("texture", instFlags);
                }

                if (_fiV2_Ghosts != null && _fiV2_Ghosts.FieldType.IsGenericType)
                {
                    Type[] args = _fiV2_Ghosts.FieldType.GetGenericArguments();
                    if (args.Length == 1)
                        _fiGhostItem_Texture = args[0].GetField("texture", instFlags);
                }
            }
        }

        private static IDictionary GetScattererSunFlaresDictionary()
        {
            EnsureScattererReflection();
            if (!_scattererAvailable)
                return null;

            try
            {
                object inst = (_piScattererInstance != null)
                    ? _piScattererInstance.GetValue(null, null)
                    : _fiScattererInstance.GetValue(null);
                if (inst == null)
                    return null;

                object mgr = _fiScattererSunflareManager.GetValue(inst);
                if (mgr == null)
                    return null;

                return _fiSFM_SunFlares.GetValue(mgr) as IDictionary;
            }
            catch
            {
                return null;
            }
        }

        public void Initialize(ProceduralLensFlareController controller)
        {
            _controller = controller;
            _sunCatchupAttempts = 0;
            _sunCatchupComplete = false;
            _lastSunCatchupTime = -10f;
            _lastSunCountCheckTime = Time.unscaledTime;
            _lastKnownScattererDictCount = -1;
            _hasCompletedSiteScan = false;
            _siteScanPendingAfterFlightReady = false;
            _siteScanDelayedAt = -1f;

            EnsureScattererReflection();
            EnsureClearTexture();
            RebuildSunTextures();

            GameEvents.onFlightReady.Add(OnFlightSceneEvent);
            GameEvents.onVesselChange.Add(OnVesselChanged);
            GameEvents.onDominantBodyChange.Add(OnDominantBodyChanged);
            RescanScene(false);
        }

        private void OnFlightSceneEvent()
        {
            _sunCatchupAttempts = 0;
            _sunCatchupComplete = false;
            _lastSunCatchupTime = -10f;
            RescanScene(false);

            if (HighLogic.LoadedScene == GameScenes.FLIGHT && _kscHooks.Count == 0 && IsNearHomeLaunchArea())
            {
                _siteScanPendingAfterFlightReady = true;
                _siteScanDelayedAt = Time.unscaledTime + 1.0f;
            }
        }

        private void OnVesselChanged(Vessel v)
        {
            ScanScattererSunflares();
            ScanScaledSpaceSun();
            if (HighLogic.LoadedScene == GameScenes.FLIGHT && ShouldScanSiteLightsOnEvent())
            {
                ScanSiteLights(false);
                RecountHooks();
                _kscDirty = true;
                _kscTexDirty = true;
                _kscConfigVersion++;
            }
            _sunDirty = true;
            ApplyScattererOverrides();
            ApplyScaledSunSuppression();
        }

        private void OnDominantBodyChanged(GameEvents.FromToAction<CelestialBody, CelestialBody> data)
        {
            if (HighLogic.LoadedScene == GameScenes.FLIGHT && ShouldScanSiteLightsOnEvent())
            {
                ScanSiteLights(false);
                RecountHooks();
                _kscDirty = true;
                _kscTexDirty = true;
                _kscConfigVersion++;
            }
        }

        public void MarkDirty(bool sunDirty, bool kscDirty, bool kscTexDirty = false, bool sunTexDirty = true)
        {
            if (sunDirty)
            {
                _sunDirty = true;
                if (sunTexDirty)
                    _sunTexDirty = true;
            }

            if (kscDirty)
            {
                _kscDirty = true;
                _kscConfigVersion++;
            }

            if (kscTexDirty)
            {
                _kscTexDirty = true;
                _kscConfigVersion++;
            }
        }

        public void RescanScene(bool forceSiteScan = true)
        {
            _lastSunCountCheckTime = Time.unscaledTime;
            ScanScattererSunflares();
            ScanScaledSpaceSun();
            if (HighLogic.LoadedScene == GameScenes.FLIGHT && (forceSiteScan || IsNearHomeLaunchArea()))
            {
                ScanSiteLights(forceSiteScan);
            }
            RecountHooks();
            _sunDirty = true;
            _kscDirty = true;
            _kscTexDirty = true;
            _kscConfigVersion++;
            ApplyScattererOverrides();
            ApplyScaledSunSuppression();
            if (HighLogic.LoadedScene == GameScenes.FLIGHT && _kscHooks.Count > 0)
            {
                RebuildAllSharpenedAtlases();
                ApplyKSCOverrides(true);
                _kscDirty = false;
            }
        }

        private void Update()
        {
            if (_controller == null)
                return;

            float now = Time.unscaledTime;

            // Capped startup catchup while Scatterer's SunflareManager coroutine initializes
            if (!_sunCatchupComplete &&
                _controller.OverrideScattererSunflare &&
                _scattererAvailable &&
                (now - _lastSunCatchupTime) >= 0.5f)
            {
                _lastSunCatchupTime = now;
                _sunCatchupAttempts++;

                int prevSun = _sunHooks.Count;
                ScanScattererSunflares();
                ScanScaledSpaceSun();

                if (_sunHooks.Count != prevSun)
                {
                    _sunDirty = true;
                    ApplyScattererOverrides();
                    ApplyScaledSunSuppression();
                }

                // Latch complete once we have hooked Scatterer sunflare(s) and confirmed count stability,
                // or once we hit the retry cap.
                if ((_sunHooks.Count > 0 && _sunCatchupAttempts >= 2) ||
                    _sunCatchupAttempts >= MaxSunCatchupAttempts)
                {
                    _sunCatchupComplete = true;
                }
            }
            else if (_sunCatchupComplete &&
                     _scattererAvailable &&
                     _controller.OverrideScattererSunflare &&
                     (now - _lastSunCountCheckTime) >= 5.0f)
            {
                // Zero-allocation O(1) dictionary count check in case Scatterer reloads sunflares later
                _lastSunCountCheckTime = now;
                IDictionary dict = GetScattererSunFlaresDictionary();
                int curCount = (dict != null) ? dict.Count : 0;
                if (curCount != _lastKnownScattererDictCount || (curCount > 0 && _sunHooks.Count == 0))
                {
                    ScanScattererSunflares();
                    ScanScaledSpaceSun();
                    _sunDirty = true;
                    ApplyScattererOverrides();
                    ApplyScaledSunSuppression();
                }
            }

            // One-shot delayed KSC site scan after onFlightReady if PQSCity finished activating slightly late
            if (_siteScanPendingAfterFlightReady && now >= _siteScanDelayedAt)
            {
                _siteScanPendingAfterFlightReady = false;
                if (HighLogic.LoadedScene == GameScenes.FLIGHT && _kscHooks.Count == 0 && IsNearHomeLaunchArea())
                {
                    ScanSiteLights(false);
                    RecountHooks();
                    if (_kscHooks.Count > 0)
                    {
                        _kscDirty = true;
                        _kscTexDirty = true;
                        _kscConfigVersion++;
                    }
                }
            }

            if (_sunTexDirty && _controller.OverrideScattererSunflare &&
                (now - _lastSunTexRebuildTime) >= 0.06f)
            {
                _lastSunTexRebuildTime = now;
                RebuildSunTextures();
                _sunTexDirty = false;
                _sunDirty = true;
            }

            if (_kscTexDirty && _controller.OverhaulKSCLights && HighLogic.LoadedScene == GameScenes.FLIGHT && _kscHooks.Count > 0)
            {
                RebuildAllSharpenedAtlases();
                _kscTexDirty = false;
                _kscDirty = true;
                _kscConfigVersion++;
            }

            bool curAdditiveSun = _controller.HasTUFX && _controller.IsActiveCameraHDR;
            if (curAdditiveSun != _lastUseAdditiveSun)
            {
                _lastUseAdditiveSun = curAdditiveSun;
                _sunDirty = true;
            }

            // Apply Scatterer overrides immediately when dirty, or at a gentle 1.0s keepalive when hooked
            float sunInterval = _sunDirty ? 0.06f : 1.0f;
            if (_sunHooks.Count > 0 && (now - _lastSunApplyTime) >= sunInterval)
            {
                _lastSunApplyTime = now;
                ApplyScattererOverrides();
                _sunDirty = false;
            }
        }

        private void LateUpdate()
        {
            if (_controller == null)
                return;

            if (_scaledSunHooks.Count > 0)
            {
                ApplyScaledSunSuppression();
            }

            if (HighLogic.LoadedScene == GameScenes.FLIGHT && _kscHooks.Count > 0)
            {
                float now = Time.unscaledTime;
                float interval = (TimeWarp.CurrentRate > 1.05f) ? 0.10f : 0.25f;
                if (_kscDirty || (_controller.OverhaulKSCLights && (now - _lastKscUpdateTime) >= interval))
                {
                    _lastKscUpdateTime = now;
                    ApplyKSCOverrides(_kscDirty);
                    _kscDirty = false;
                }
            }
        }

        // ---------------------------------------------------------------------
        // ACTIVE SCATTERER SUNFLARE DRAW ENTRIES (FOR OFFSCREEN BLACK-RT CAPTURE)
        // ---------------------------------------------------------------------

        public void FillActiveSunDrawEntries(
            List<ScattererSunDrawEntry> output,
            out Texture2D coreTex,
            out Texture2D spikesTex,
            out Texture2D clearTex)
        {
            output.Clear();
            coreTex = _sunCoreTex;
            spikesTex = _sunSpikesTex;
            clearTex = EnsureClearTexture();

            if (_controller == null || !_controller.OverrideScattererSunflare ||
                coreTex == null || spikesTex == null)
            {
                return;
            }

            foreach (var kv in _sunHooks)
            {
                ScattererMatHook h = kv.Value;
                if (h.Mat == null || h.OwnerComponent == null || !h.OwnerComponent.isActiveAndEnabled)
                    continue;

                EnsureSunFlareReflection(h.OwnerComponent.GetType());

                bool flareRendering = true;
                try
                {
                    if (_fiSF_FlareRendering != null)
                        flareRendering = (bool)_fiSF_FlareRendering.GetValue(h.OwnerComponent);
                }
                catch
                {
                }

                if (!flareRendering)
                    continue;

                Mesh mesh = h.ScreenMesh;
                if (mesh == null)
                {
                    mesh = ResolveScreenMesh(h.OwnerComponent);
                    h.ScreenMesh = mesh;
                }
                if (mesh == null)
                    mesh = EnsureFallbackQuad();

                output.Add(new ScattererSunDrawEntry
                {
                    Mat = h.Mat,
                    ScreenMesh = mesh,
                    FlarePropId = h.FlarePropId,
                    SpikesPropId = h.SpikesPropId,
                    Ghost1PropId = h.Ghost1PropId,
                    Ghost2PropId = h.Ghost2PropId,
                    Ghost3PropId = h.Ghost3PropId,
                    HasFlareColor = h.HasFlareColor,
                    OrigFlareColor = h.OrigFlareColor
                });
            }
        }

        private static Mesh ResolveScreenMesh(MonoBehaviour owner)
        {
            if (owner == null)
                return null;

            EnsureSunFlareReflection(owner.GetType());
            try
            {
                if (_fiSF_ScreenMesh != null)
                {
                    Mesh m = _fiSF_ScreenMesh.GetValue(owner) as Mesh;
                    if (m != null) return m;
                }

                if (_fiSF_SunflareGameObject != null)
                {
                    GameObject go = _fiSF_SunflareGameObject.GetValue(owner) as GameObject;
                    if (go != null)
                    {
                        MeshFilter mf = go.GetComponent<MeshFilter>();
                        if (mf != null && mf.sharedMesh != null)
                            return mf.sharedMesh;
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static float GlslSmoothStep(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(0.00001f, edge1 - edge0));
            return t * t * (3.0f - 2.0f * t);
        }

        private void RebuildSunTextures()
        {
            if (_controller == null)
                return;

            int spikes = ProceduralLensFlareController.SanitizeSunSpikeCount(_controller.SunSpikeCount);
            float spikeLen = Mathf.Clamp(_controller.SunSpikeLength, 0.15f, 1.0f);
            float spikeGain = Mathf.Max(0.0f, _controller.SunSpikeIntensity);
            float spikeSharp = Mathf.Clamp(_controller.SunSpikeSharpness, 0.1f, 1.0f);
            float secSpikes = Mathf.Clamp01(_controller.SunSecondarySpikes);
            float spikeAngle = Mathf.Clamp(_controller.SunSpikeAngle, -90.0f, 90.0f);
            float coreGain = Mathf.Max(0.25f, _controller.SunCoreHDRGain);
            float discSize = Mathf.Clamp(_controller.SunDiscSize, 0.05f, 1.0f);
            float haloInt = Mathf.Clamp(_controller.SunHaloIntensity, 0.0f, 2.0f);
            Color tint = _controller.SunTint;

            if (_sunCoreTex != null && _sunSpikesTex != null &&
                _lastBuiltSpikeCount == spikes &&
                Mathf.Abs(_lastBuiltSpikeLen - spikeLen) < 0.004f &&
                Mathf.Abs(_lastBuiltSpikeInt - spikeGain) < 0.008f &&
                Mathf.Abs(_lastBuiltSpikeSharp - spikeSharp) < 0.004f &&
                Mathf.Abs(_lastBuiltSecSpikes - secSpikes) < 0.004f &&
                Mathf.Abs(_lastBuiltSpikeAngle - spikeAngle) < 0.04f &&
                Mathf.Abs(_lastBuiltCoreGain - coreGain) < 0.008f &&
                Mathf.Abs(_lastBuiltDiscSize - discSize) < 0.004f &&
                Mathf.Abs(_lastBuiltHaloInt - haloInt) < 0.004f &&
                Vector4.Distance(_lastBuiltSunTint, tint) < 0.004f)
            {
                return;
            }

            _lastBuiltSpikeCount = spikes;
            _lastBuiltSpikeLen = spikeLen;
            _lastBuiltSpikeInt = spikeGain;
            _lastBuiltSpikeSharp = spikeSharp;
            _lastBuiltSecSpikes = secSpikes;
            _lastBuiltSpikeAngle = spikeAngle;
            _lastBuiltCoreGain = coreGain;
            _lastBuiltDiscSize = discSize;
            _lastBuiltHaloInt = haloInt;
            _lastBuiltSunTint = tint;

            try
            {
                const int size = 512;
                TextureFormat fmt = SystemInfo.SupportsTextureFormat(TextureFormat.RGBAHalf)
                    ? TextureFormat.RGBAHalf
                    : TextureFormat.RGBA32;

                if (_sunCoreTex == null)
                {
                    _sunCoreTex = new Texture2D(size, size, fmt, false, true);
                    _sunCoreTex.name = "PLF_SunCoreHDR_512";
                    _sunCoreTex.wrapMode = TextureWrapMode.Clamp;
                    _sunCoreTex.filterMode = FilterMode.Bilinear;
                    _sunCoreTex.hideFlags = HideFlags.HideAndDontSave;
                }

                if (_sunSpikesTex == null)
                {
                    _sunSpikesTex = new Texture2D(size, size, fmt, false, true);
                    _sunSpikesTex.name = "PLF_SunSpikesHDR_512";
                    _sunSpikesTex.wrapMode = TextureWrapMode.Clamp;
                    _sunSpikesTex.filterMode = FilterMode.Bilinear;
                    _sunSpikesTex.hideFlags = HideFlags.HideAndDontSave;
                }

                float half = (size - 1) * 0.5f;
                float invHalf = 1.0f / half;
                float aaSigma = invHalf * 0.90f;
                float aaSigmaSq = aaSigma * aaSigma;

                float discRadius = Mathf.Lerp(0.025f, 0.125f, discSize);
                float invDiscRadius = 1.0f / discRadius;
                float peakHDR = Mathf.Min(22.0f, coreGain * 3.2f);
                float haloDecay = Mathf.Lerp(24.0f, 9.5f, discSize);
                float haloAmp = Mathf.Min(0.95f, coreGain * 0.22f) * haloInt;

                bool drawSpikes = (spikes > 0) && (spikeGain > 0.001f);
                float spikeAngleRad = spikeAngle * Mathf.Deg2Rad;
                float halfSector = drawSpikes ? (Mathf.PI / spikes) : Mathf.PI;
                float sectorPeriod = 2.0f * halfSector;
                float baseRayWidth = Mathf.Lerp(0.020f, 0.0022f, spikeSharp);
                float invPrimaryDecay = 1.0f / Mathf.Max(0.05f, spikeLen * 0.28f);
                float invSecondaryDecay = 1.0f / Mathf.Max(0.04f, spikeLen * 0.16f);
                bool drawSecondary = drawSpikes && (secSpikes > 0.001f);

                Color[] corePixels = new Color[size * size];
                Color[] spikePixels = new Color[size * size];

                for (int y = 0; y < size; y++)
                {
                    float ny = (y - half) * invHalf;
                    int rowOffset = y * size;

                    for (int x = 0; x < size; x++)
                    {
                        float nx = (x - half) * invHalf;
                        float rSq = nx * nx + ny * ny;

                        if (rSq >= 0.9801f)
                        {
                            corePixels[rowOffset + x] = Color.clear;
                            spikePixels[rowOffset + x] = Color.clear;
                            continue;
                        }

                        float r = Mathf.Sqrt(rSq);
                        float edgeFade = (r <= 0.76f) ? 1.0f : (1.0f - GlslSmoothStep(0.76f, 0.99f, r));

                        float nr = r * invDiscRadius;
                        float discMask = (nr < 3.4f) ? Mathf.Exp(-Mathf.Pow(nr, 2.6f)) : 0.0f;
                        float nearHalo = (haloAmp > 0.0001f) ? (Mathf.Exp(-r * haloDecay) * haloAmp) : 0.0f;
                        float coreVal = (discMask * peakHDR + nearHalo) * edgeFade;

                        if (coreVal > 0.0001f)
                        {
                            float hotDesat = Mathf.Clamp01((coreVal - 2.5f) / 9.0f);
                            float cr = Mathf.Lerp(tint.r, 1.0f, hotDesat * 0.85f);
                            float cg = Mathf.Lerp(tint.g, 1.0f, hotDesat * 0.85f);
                            float cb = Mathf.Lerp(tint.b, 1.0f, hotDesat * 0.85f);

                            corePixels[rowOffset + x] = new Color(
                                coreVal * cr,
                                coreVal * cg,
                                coreVal * cb,
                                Mathf.Clamp01(coreVal));
                        }
                        else
                        {
                            corePixels[rowOffset + x] = Color.clear;
                        }

                        if (!drawSpikes)
                        {
                            spikePixels[rowOffset + x] = Color.clear;
                            continue;
                        }

                        float angle = Mathf.Atan2(ny, nx) + spikeAngleRad;

                        float mod1 = angle % sectorPeriod;
                        if (mod1 < 0.0f) mod1 += sectorPeriod;
                        float fold1 = Mathf.Abs(mod1 - halfSector);
                        float perp1 = r * Mathf.Sin(fold1);

                        float w1 = baseRayWidth * (0.45f + 1.25f * r);
                        float w1Eff = Mathf.Sqrt(w1 * w1 + aaSigmaSq);
                        float u1 = perp1 / w1Eff;
                        float ray1Term = 0.0f;
                        if (u1 < 4.5f)
                        {
                            float aaGain1 = Mathf.Lerp(1.0f, w1 / w1Eff, 0.45f);
                            float ray1 = Mathf.Exp(-(u1 * u1)) * aaGain1;
                            float decay1 = Mathf.Exp(-r * invPrimaryDecay) / (1.0f + r * 5.2f);
                            ray1Term = ray1 * decay1;
                        }

                        float ray2Term = 0.0f;
                        if (drawSecondary)
                        {
                            float mod2 = (angle + halfSector) % sectorPeriod;
                            if (mod2 < 0.0f) mod2 += sectorPeriod;
                            float fold2 = Mathf.Abs(mod2 - halfSector);
                            float perp2 = r * Mathf.Sin(fold2);

                            float w2 = baseRayWidth * 0.72f * (0.50f + 1.20f * r);
                            float w2Eff = Mathf.Sqrt(w2 * w2 + aaSigmaSq);
                            float u2 = perp2 / w2Eff;
                            if (u2 < 4.5f)
                            {
                                float aaGain2 = Mathf.Lerp(1.0f, w2 / w2Eff, 0.45f);
                                float ray2 = Mathf.Exp(-(u2 * u2)) * aaGain2;
                                float decay2 = Mathf.Exp(-r * invSecondaryDecay) / (1.0f + r * 6.8f);
                                ray2Term = ray2 * decay2 * secSpikes;
                            }
                        }

                        float rawSpike = (ray1Term + ray2Term) * 0.85f * spikeGain * edgeFade;
                        float spikeVal = (rawSpike / (1.0f + rawSpike)) * 0.85f;

                        float sr = Mathf.Lerp(tint.r, 1.0f, discMask * 0.45f);
                        float sg = Mathf.Lerp(tint.g, 1.0f, discMask * 0.45f);
                        float sb = Mathf.Lerp(tint.b, 1.0f, discMask * 0.45f);

                        spikePixels[rowOffset + x] = new Color(
                            spikeVal * sr,
                            spikeVal * sg,
                            spikeVal * sb,
                            Mathf.Clamp01(spikeVal));
                    }
                }

                _sunCoreTex.SetPixels(corePixels);
                _sunCoreTex.Apply(false, false);

                _sunSpikesTex.SetPixels(spikePixels);
                _sunSpikesTex.Apply(false, false);
            }
            catch (Exception ex)
            {
                Debug.LogError("[ProceduralLensFlares] Exception rebuilding sun textures: " + ex);
            }
        }

        private Texture2D GetOrBuildSharpenedAtlas(Texture origTex)
        {
            if (origTex == null || _controller == null)
                return null;

            int id = origTex.GetInstanceID();
            SharpenedAtlasEntry entry;
            if (!_sharpenedAtlases.TryGetValue(id, out entry))
            {
                entry = CaptureReadableAtlas(origTex);
                if (entry == null)
                    return null;
                _sharpenedAtlases[id] = entry;
            }

            UpdateSharpenedAtlasEntry(entry, _controller.RunwayPinpointTightness);
            return entry.OutputTex;
        }

        private void RebuildAllSharpenedAtlases()
        {
            if (_controller == null)
                return;

            float tightness = _controller.RunwayPinpointTightness;
            foreach (var kv in _sharpenedAtlases)
            {
                UpdateSharpenedAtlasEntry(kv.Value, tightness);
            }
        }

        private static SharpenedAtlasEntry CaptureReadableAtlas(Texture source)
        {
            try
            {
                int w = Mathf.Clamp(source.width, 16, 512);
                int h = Mathf.Clamp(source.height, 16, 512);

                RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture prev = RenderTexture.active;
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;

                Texture2D scratch = new Texture2D(w, h, TextureFormat.RGBA32, false);
                scratch.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                scratch.Apply(false, false);

                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);

                Color[] srcPixels = scratch.GetPixels();
                Destroy(scratch);

                int len = srcPixels.Length;
                float[] intensity = new float[len];
                float maxPeak = 0.001f;

                for (int i = 0; i < len; i++)
                {
                    Color p = srcPixels[i];
                    float v = Mathf.Max(p.r, Mathf.Max(p.g, p.b)) * Mathf.Max(0.05f, p.a);
                    intensity[i] = v;
                    if (v > maxPeak) maxPeak = v;
                }

                float invPeak = 1.0f / maxPeak;
                for (int i = 0; i < len; i++)
                {
                    intensity[i] = Mathf.Clamp01(intensity[i] * invPeak);
                }

                Texture2D outTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                outTex.wrapMode = source.wrapMode;
                outTex.filterMode = FilterMode.Bilinear;

                return new SharpenedAtlasEntry
                {
                    OrigTexture = source,
                    Width = w,
                    Height = h,
                    NormalizedIntensity = intensity,
                    MaxPeak = maxPeak,
                    OutputTex = outTex,
                    BuiltTightness = -1f
                };
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[ProceduralLensFlares] Failed to capture runway atlas '" + source.name + "': " + ex.Message);
                return null;
            }
        }

        private static void UpdateSharpenedAtlasEntry(SharpenedAtlasEntry entry, float tightness)
        {
            if (entry == null || entry.OutputTex == null || entry.NormalizedIntensity == null)
                return;

            tightness = Mathf.Clamp(tightness, 0.2f, 4.0f);
            if (Mathf.Abs(entry.BuiltTightness - tightness) < 0.005f)
                return;

            entry.BuiltTightness = tightness;

            float floorCut;
            float halfGamma;
            if (tightness <= 2.5f)
            {
                float tNorm = Mathf.Clamp01((tightness - 0.2f) / 2.3f);
                floorCut = Mathf.Lerp(0.04f, 0.72f, tNorm);
                halfGamma = Mathf.Lerp(0.9f, 6.5f, tNorm * tNorm);
            }
            else
            {
                float tExtra = Mathf.Clamp01((tightness - 2.5f) / 1.5f);
                floorCut = Mathf.Lerp(0.72f, 0.93f, tExtra);
                halfGamma = Mathf.Lerp(6.5f, 16.0f, tExtra);
            }

            int len = entry.NormalizedIntensity.Length;
            Color[] outPixels = new Color[len];

            for (int i = 0; i < len; i++)
            {
                float norm = entry.NormalizedIntensity[i];
                if (norm <= floorCut)
                {
                    outPixels[i] = Color.clear;
                    continue;
                }

                float remapped = GlslSmoothStep(floorCut, 1.0f, norm);
                float v = Mathf.Pow(remapped, halfGamma);
                outPixels[i] = new Color(v, v, v, v);
            }

            entry.OutputTex.SetPixels(outPixels);
            entry.OutputTex.Apply(false, false);
        }

        private bool IsOurSunTexture(Texture tex)
        {
            return tex != null && (tex == _sunCoreTex || tex == _sunSpikesTex || tex == _clearTex);
        }

        private void ScanScattererSunflares()
        {
            _pruneIdBuffer.Clear();
            foreach (var kv in _sunHooks)
            {
                if (kv.Value.Mat == null || kv.Value.OwnerComponent == null)
                {
                    _pruneIdBuffer.Add(kv.Key);
                }
            }
            for (int i = 0; i < _pruneIdBuffer.Count; i++)
            {
                _sunHooks.Remove(_pruneIdBuffer[i]);
            }

            IDictionary sunFlareDict = GetScattererSunFlaresDictionary();
            if (sunFlareDict == null)
            {
                _lastKnownScattererDictCount = 0;
                return;
            }

            _lastKnownScattererDictCount = sunFlareDict.Count;
            if (sunFlareDict.Count == 0)
                return;

            foreach (DictionaryEntry de in sunFlareDict)
            {
                MonoBehaviour sf = de.Value as MonoBehaviour;
                if (sf == null)
                    continue;

                EnsureSunFlareReflection(sf.GetType());
                if (_fiSF_SunglareMaterial == null)
                    continue;

                try
                {
                    Material m = _fiSF_SunglareMaterial.GetValue(sf) as Material;
                    if (m != null && m.shader != null &&
                        (m.shader.name ?? "").IndexOf("extinction", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        RegisterScattererMaterial(m, sf);
                    }
                }
                catch
                {
                }
            }
        }

        private void ScanScaledSpaceSun()
        {
            _pruneIdBuffer.Clear();
            foreach (var kv in _scaledSunHooks)
            {
                if (kv.Value.Renderer == null)
                {
                    _pruneIdBuffer.Add(kv.Key);
                }
            }
            for (int i = 0; i < _pruneIdBuffer.Count; i++)
            {
                _scaledSunHooks.Remove(_pruneIdBuffer[i]);
            }

            if (Planetarium.fetch == null || Planetarium.fetch.Sun == null)
                return;

            GameObject sunBody = Planetarium.fetch.Sun.scaledBody;
            if (sunBody == null)
                return;

            Renderer[] rens = sunBody.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < rens.Length; i++)
            {
                Renderer r = rens[i];
                if (r == null) continue;
                int id = r.GetInstanceID();
                if (_scaledSunHooks.ContainsKey(id)) continue;

                _scaledSunHooks[id] = new ScaledSunRendererHook
                {
                    Renderer = r,
                    OrigEnabled = r.enabled
                };
            }
        }

        private void ApplyScaledSunSuppression()
        {
            bool suppress =
                _controller != null &&
                _controller.OverrideScattererSunflare &&
                _sunHooks.Count > 0;

            foreach (var kv in _scaledSunHooks)
            {
                ScaledSunRendererHook h = kv.Value;
                if (h.Renderer == null) continue;

                bool desired = suppress ? false : h.OrigEnabled;
                if (h.Renderer.enabled != desired)
                {
                    h.Renderer.enabled = desired;
                }
            }
        }

        private void RegisterScattererMaterial(Material m, MonoBehaviour ownerComp)
        {
            int id = m.GetInstanceID();
            ScattererMatHook existing;
            if (_sunHooks.TryGetValue(id, out existing))
            {
                if (existing.OwnerComponent == null && ownerComp != null)
                {
                    existing.OwnerComponent = ownerComp;
                    existing.ScreenMesh = ResolveScreenMesh(ownerComp);
                }
                if (!existing.OrigDataResolved && existing.OrigLookupAttempts < MaxOrigLookupAttempts)
                {
                    PopulateOriginalDataFromOwner(existing);
                }
                return;
            }

            string spikesProp = FindProp(m, "sunSpikes", "_SunSpikes");
            string flareProp = FindProp(m, "sunFlare", "_SunFlare", "sunGlare", "_SunGlare");
            if (string.IsNullOrEmpty(spikesProp) && string.IsNullOrEmpty(flareProp))
                return;

            string g1 = FindProp(m, "sunGhost1", "_SunGhost1");
            string g2 = FindProp(m, "sunGhost2", "_SunGhost2");
            string g3 = FindProp(m, "sunGhost3", "_SunGhost3");

            ScattererMatHook hook = new ScattererMatHook
            {
                Mat = m,
                OwnerComponent = ownerComp,
                ScreenMesh = ResolveScreenMesh(ownerComp),
                SpikesProp = spikesProp,
                FlareProp = flareProp,
                Ghost1Prop = g1,
                Ghost2Prop = g2,
                Ghost3Prop = g3,
                SpikesPropId = !string.IsNullOrEmpty(spikesProp) ? Shader.PropertyToID(spikesProp) : 0,
                FlarePropId = !string.IsNullOrEmpty(flareProp) ? Shader.PropertyToID(flareProp) : 0,
                Ghost1PropId = !string.IsNullOrEmpty(g1) ? Shader.PropertyToID(g1) : 0,
                Ghost2PropId = !string.IsNullOrEmpty(g2) ? Shader.PropertyToID(g2) : 0,
                Ghost3PropId = !string.IsNullOrEmpty(g3) ? Shader.PropertyToID(g3) : 0,
                HasFlareSettings = m.HasProperty("flareSettings"),
                HasSpikesSettings = m.HasProperty("spikesSettings")
            };

            if (m.HasProperty(ID_FlareColor))
            {
                Vector4 v = m.GetVector(ID_FlareColor);
                if (v.sqrMagnitude > 0.0001f)
                {
                    hook.HasFlareColor = true;
                    hook.OrigFlareColor = v;
                }
            }

            PopulateOriginalDataFromOwner(hook);

            _sunHooks[id] = hook;
            if (_controller != null && _controller.DebugLogging)
            {
                Debug.Log("[ProceduralLensFlares] Hooked Scatterer SunFlare material '" + m.name + "' (syntax v" + hook.DetectedSyntaxVersion + ")");
            }
        }

        private void PopulateOriginalDataFromOwner(ScattererMatHook h)
        {
            if (h == null || h.OwnerComponent == null || h.OrigDataResolved)
                return;

            h.OrigLookupAttempts++;

            try
            {
                EnsureSunFlareReflection(h.OwnerComponent.GetType());

                IDictionary texDict = null;
                if (_fiSF_TexturesDictionary != null)
                {
                    object val = _fiSF_TexturesDictionary.IsStatic
                        ? _fiSF_TexturesDictionary.GetValue(null)
                        : _fiSF_TexturesDictionary.GetValue(h.OwnerComponent);
                    IDictionary d = val as IDictionary;
                    if (d != null && d.Count > 0)
                    {
                        texDict = d;
                        h.LastDictCount = d.Count;
                    }
                }

                int syntaxVer = 0;
                if (_fiSF_SyntaxVersion != null)
                {
                    object svObj = _fiSF_SyntaxVersion.GetValue(h.OwnerComponent);
                    if (svObj is int) syntaxVer = (int)svObj;
                }
                h.DetectedSyntaxVersion = syntaxVer;

                object settingsV2 = (_fiSF_SettingsV2 != null) ? _fiSF_SettingsV2.GetValue(h.OwnerComponent) : null;
                if (settingsV2 != null && (syntaxVer == 2 || syntaxVer == 0))
                {
                    Vector4 v2Color;
                    if (!h.HasFlareColor && _fiV2_FlareColor != null &&
                        TryReadVector4(_fiV2_FlareColor.GetValue(settingsV2), out v2Color))
                    {
                        h.HasFlareColor = true;
                        h.OrigFlareColor = v2Color;
                    }

                    if (texDict != null)
                    {
                        IList flares = (_fiV2_Flares != null) ? (_fiV2_Flares.GetValue(settingsV2) as IList) : null;
                        if (flares != null && _fiFlareItem_Texture != null)
                        {
                            if (flares.Count > 0 && h.OrigFlare == null)
                                h.OrigFlare = FindTextureByPathSuffix(texDict, _fiFlareItem_Texture.GetValue(flares[0]) as string);
                            if (flares.Count > 1 && h.OrigSpikes == null)
                                h.OrigSpikes = FindTextureByPathSuffix(texDict, _fiFlareItem_Texture.GetValue(flares[1]) as string);
                        }

                        IList ghosts = (_fiV2_Ghosts != null) ? (_fiV2_Ghosts.GetValue(settingsV2) as IList) : null;
                        if (ghosts != null && _fiGhostItem_Texture != null)
                        {
                            if (ghosts.Count > 0 && h.OrigGhost1 == null)
                                h.OrigGhost1 = FindTextureByPathSuffix(texDict, _fiGhostItem_Texture.GetValue(ghosts[0]) as string);
                            if (ghosts.Count > 1 && h.OrigGhost2 == null)
                                h.OrigGhost2 = FindTextureByPathSuffix(texDict, _fiGhostItem_Texture.GetValue(ghosts[1]) as string);
                            if (ghosts.Count > 2 && h.OrigGhost3 == null)
                                h.OrigGhost3 = FindTextureByPathSuffix(texDict, _fiGhostItem_Texture.GetValue(ghosts[2]) as string);
                        }
                    }
                }

                object settingsV1 = (_fiSF_SettingsV1 != null) ? _fiSF_SettingsV1.GetValue(h.OwnerComponent) : null;
                if (settingsV1 != null && (syntaxVer == 1 || (h.OrigFlare == null && h.OrigSpikes == null)))
                {
                    string assetPath = (_fiV1_AssetPath != null)
                        ? NormalizeSlashes(_fiV1_AssetPath.GetValue(settingsV1) as string)
                        : null;
                    if (!string.IsNullOrEmpty(assetPath))
                        h.AssetPathFilter = assetPath;

                    Vector4 v1Color;
                    if (!h.HasFlareColor && _fiV1_FlareColor != null &&
                        TryReadVector4(_fiV1_FlareColor.GetValue(settingsV1), out v1Color))
                    {
                        h.HasFlareColor = true;
                        h.OrigFlareColor = v1Color;
                    }

                    if (texDict != null && !string.IsNullOrEmpty(assetPath))
                    {
                        if (h.OrigFlare == null) h.OrigFlare = FindTextureByPathSuffix(texDict, assetPath + "/sunFlare.png");
                        if (h.OrigSpikes == null) h.OrigSpikes = FindTextureByPathSuffix(texDict, assetPath + "/sunSpikes.png");
                        if (h.OrigGhost1 == null) h.OrigGhost1 = FindTextureByPathSuffix(texDict, assetPath + "/Ghost1.png");
                        if (h.OrigGhost2 == null) h.OrigGhost2 = FindTextureByPathSuffix(texDict, assetPath + "/Ghost2.png");
                        if (h.OrigGhost3 == null) h.OrigGhost3 = FindTextureByPathSuffix(texDict, assetPath + "/Ghost3.png");
                    }
                }

                if (texDict != null && h.OrigFlare == null && h.OrigSpikes == null)
                {
                    AssignTexturesFromDictionaryByKeyword(h, texDict, h.AssetPathFilter);
                    if (h.OrigFlare == null && h.OrigSpikes == null && !string.IsNullOrEmpty(h.AssetPathFilter))
                        AssignTexturesFromDictionaryByKeyword(h, texDict, null);
                }

                // Latch resolved once texturesDictionary was inspected and either textures were found
                // or we reached the capped retry count (prevents endless reflection on single-texture stars).
                if ((texDict != null && (h.OrigFlare != null || h.OrigSpikes != null)) ||
                    h.OrigLookupAttempts >= MaxOrigLookupAttempts)
                {
                    h.OrigDataResolved = true;
                }
            }
            catch
            {
                if (h.OrigLookupAttempts >= MaxOrigLookupAttempts)
                    h.OrigDataResolved = true;
            }
        }

        private static bool TryReadVector4(object obj, out Vector4 result)
        {
            if (obj is Vector4)
            {
                Vector4 v = (Vector4)obj;
                if (v.sqrMagnitude > 0.0001f) { result = v; return true; }
            }
            else if (obj is Vector3)
            {
                Vector3 v = (Vector3)obj;
                if (v.sqrMagnitude > 0.0001f) { result = new Vector4(v.x, v.y, v.z, 1.0f); return true; }
            }
            else if (obj is Color)
            {
                Color c = (Color)obj;
                Vector4 v = new Vector4(c.r, c.g, c.b, c.a);
                if (v.sqrMagnitude > 0.0001f) { result = v; return true; }
            }
            result = Vector4.zero;
            return false;
        }

        private Texture FindTextureByPathSuffix(IDictionary dict, string relPath)
        {
            if (dict == null || string.IsNullOrEmpty(relPath))
                return null;

            string normRel = NormalizeSlashes(relPath).TrimStart('/');
            if (string.IsNullOrEmpty(normRel))
                return null;

            foreach (DictionaryEntry de in dict)
            {
                string key = de.Key as string;
                Texture tex = de.Value as Texture;
                if (string.IsNullOrEmpty(key) || tex == null || IsOurSunTexture(tex))
                    continue;

                string normKey = NormalizeSlashes(key);
                if (normKey.EndsWith(normRel, StringComparison.OrdinalIgnoreCase))
                    return tex;
            }

            string relNoExt = Path.ChangeExtension(normRel, null);
            if (!string.IsNullOrEmpty(relNoExt))
            {
                foreach (DictionaryEntry de in dict)
                {
                    string key = de.Key as string;
                    Texture tex = de.Value as Texture;
                    if (string.IsNullOrEmpty(key) || tex == null || IsOurSunTexture(tex))
                        continue;

                    string keyNoExt = Path.ChangeExtension(NormalizeSlashes(key), null);
                    if (!string.IsNullOrEmpty(keyNoExt) &&
                        keyNoExt.EndsWith(relNoExt, StringComparison.OrdinalIgnoreCase))
                    {
                        return tex;
                    }
                }
            }

            return null;
        }

        private void AssignTexturesFromDictionaryByKeyword(ScattererMatHook h, IDictionary dict, string pathFilter)
        {
            foreach (DictionaryEntry de in dict)
            {
                string key = de.Key as string;
                Texture tex = de.Value as Texture;
                if (string.IsNullOrEmpty(key) || tex == null || IsOurSunTexture(tex))
                    continue;

                string normKey = NormalizeSlashes(key);
                if (!string.IsNullOrEmpty(pathFilter) &&
                    normKey.IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                string fileName = Path.GetFileNameWithoutExtension(normKey);
                if (string.IsNullOrEmpty(fileName)) continue;

                if (h.OrigSpikes == null && ContainsAny(fileName, "spike"))
                    h.OrigSpikes = tex;
                else if (h.OrigGhost1 == null && ContainsAny(fileName, "ghost1", "ghost_1"))
                    h.OrigGhost1 = tex;
                else if (h.OrigGhost2 == null && ContainsAny(fileName, "ghost2", "ghost_2"))
                    h.OrigGhost2 = tex;
                else if (h.OrigGhost3 == null && ContainsAny(fileName, "ghost3", "ghost_3"))
                    h.OrigGhost3 = tex;
                else if (h.OrigFlare == null &&
                         ContainsAny(fileName, "sunflare", "sunglare", "flare", "glare") &&
                         !ContainsAny(fileName, "ghost", "spike"))
                    h.OrigFlare = tex;
            }
        }

        private static string NormalizeSlashes(string s)
        {
            return string.IsNullOrEmpty(s) ? s : s.Replace('\\', '/');
        }

        private static string FindProp(Material m, params string[] candidates)
        {
            for (int i = 0; i < candidates.Length; i++)
            {
                if (m.HasProperty(candidates[i]))
                    return candidates[i];
            }
            return null;
        }

        private void ApplyScattererOverrides()
        {
            bool enabledOverride = _controller != null && _controller.OverrideScattererSunflare;
            bool suppressGhosts = _controller != null && _controller.SuppressScattererGhosts;
            bool useAdditivePass = _controller != null && _controller.HasTUFX && _controller.IsActiveCameraHDR;
            Texture2D clearTex = EnsureClearTexture();

            foreach (var kv in _sunHooks)
            {
                ScattererMatHook h = kv.Value;
                if (h.Mat == null)
                    continue;

                if (!h.OrigDataResolved && h.OrigLookupAttempts < MaxOrigLookupAttempts)
                    PopulateOriginalDataFromOwner(h);

                if (enabledOverride)
                {
                    // Silence Scatterer's Screen-blended core & spikes slots during its normal
                    // draw onto CameraTarget; LensFlareCommandHook overrides them via MPB
                    // during the offscreen black-RT capture at AfterForwardAlpha.
                    Texture coreBind = useAdditivePass ? (Texture)clearTex : (Texture)_sunCoreTex;
                    Texture spikesBind = useAdditivePass ? (Texture)clearTex : (Texture)_sunSpikesTex;

                    if (h.SpikesPropId != 0 && spikesBind != null)
                        h.Mat.SetTexture(h.SpikesPropId, spikesBind);

                    if (h.FlarePropId != 0 && coreBind != null)
                        h.Mat.SetTexture(h.FlarePropId, coreBind);

                    if (h.Ghost1PropId != 0)
                        h.Mat.SetTexture(h.Ghost1PropId, (suppressGhosts || h.OrigGhost1 == null) ? (Texture)clearTex : h.OrigGhost1);
                    if (h.Ghost2PropId != 0)
                        h.Mat.SetTexture(h.Ghost2PropId, (suppressGhosts || h.OrigGhost2 == null) ? (Texture)clearTex : h.OrigGhost2);
                    if (h.Ghost3PropId != 0)
                        h.Mat.SetTexture(h.Ghost3PropId, (suppressGhosts || h.OrigGhost3 == null) ? (Texture)clearTex : h.OrigGhost3);

                    if (!useAdditivePass && h.HasFlareColor)
                    {
                        h.Mat.SetVector(ID_FlareColor, new Vector4(1.0f, 1.0f, 1.0f, h.OrigFlareColor.w));
                    }

                    h.WasOverridden = true;
                }
                else if (h.WasOverridden)
                {
                    RestoreScattererHook(h);
                    h.WasOverridden = false;
                }
            }
        }

        private static void RestoreScattererHook(ScattererMatHook h)
        {
            if (h.Mat == null) return;

            Texture2D clearTex = EnsureClearTexture();

            if (h.SpikesPropId != 0)
                h.Mat.SetTexture(h.SpikesPropId, h.OrigSpikes != null ? h.OrigSpikes : (Texture)clearTex);
            if (h.FlarePropId != 0)
                h.Mat.SetTexture(h.FlarePropId, h.OrigFlare != null ? h.OrigFlare : (Texture)clearTex);

            if (h.Ghost1PropId != 0)
                h.Mat.SetTexture(h.Ghost1PropId, h.OrigGhost1 != null ? h.OrigGhost1 : (Texture)clearTex);
            if (h.Ghost2PropId != 0)
                h.Mat.SetTexture(h.Ghost2PropId, h.OrigGhost2 != null ? h.OrigGhost2 : (Texture)clearTex);
            if (h.Ghost3PropId != 0)
                h.Mat.SetTexture(h.Ghost3PropId, h.OrigGhost3 != null ? h.OrigGhost3 : (Texture)clearTex);

            if (h.HasFlareColor)
                h.Mat.SetVector(ID_FlareColor, h.OrigFlareColor);
        }

        private bool IsNearHomeLaunchArea()
        {
            CelestialBody home = FlightGlobals.GetHomeBody();
            if (home == null)
                return SpaceCenter.Instance != null;

            Vessel active = FlightGlobals.ActiveVessel;
            if (active == null)
                return FlightGlobals.currentMainBody == null || FlightGlobals.currentMainBody == home;

            return active.mainBody == home && active.altitude < MaxSiteScanAltitudeMeters;
        }

        private bool ShouldScanSiteLightsOnEvent()
        {
            if (!IsNearHomeLaunchArea())
                return false;

            if (!_hasCompletedSiteScan || _kscHooks.Count == 0)
                return true;

            if (FlightGlobals.ActiveVessel != null &&
                Vector3.Distance(FlightGlobals.ActiveVessel.transform.position, _lastSiteScanPos) > 5000f)
            {
                return true;
            }

            return false;
        }

        private void ScanSiteLights(bool forceAllSites)
        {
            _pruneIdBuffer.Clear();
            foreach (var kv in _kscHooks)
            {
                if (kv.Value.Renderer == null)
                {
                    if (kv.Value.ReplacementBulb != null) Destroy(kv.Value.ReplacementBulb);
                    if (kv.Value.ReplacementMat != null) Destroy(kv.Value.ReplacementMat);
                    _pruneIdBuffer.Add(kv.Key);
                }
            }
            for (int i = 0; i < _pruneIdBuffer.Count; i++)
            {
                _kscHooks.Remove(_pruneIdBuffer[i]);
            }

            if (!forceAllSites && !IsNearHomeLaunchArea())
                return;

            List<Transform> siteRoots = CollectSiteRoots(forceAllSites);
            if (siteRoots.Count == 0)
                return;

            HashSet<int> visitedRenderers = new HashSet<int>();

            for (int r = 0; r < siteRoots.Count; r++)
            {
                Renderer[] found = siteRoots[r].GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < found.Length; i++)
                {
                    Renderer ren = found[i];
                    if (ren == null) continue;
                    if (ren.gameObject.name == "PLF_HDRBulb") continue;
                    if (ren.GetComponentInParent<Part>() != null) continue;

                    int rid = ren.GetInstanceID();
                    if (!visitedRenderers.Add(rid)) continue;

                    TryRegisterSiteRenderer(ren);
                }
            }

            _hasCompletedSiteScan = true;
            if (FlightGlobals.ActiveVessel != null)
                _lastSiteScanPos = FlightGlobals.ActiveVessel.transform.position;
        }

        private List<Transform> CollectSiteRoots(bool forceAllSites)
        {
            List<Transform> roots = new List<Transform>();
            HashSet<int> seenIds = new HashSet<int>();

            Vector3 kscCenter = Vector3.zero;
            bool hasKscCenter = false;
            if (SpaceCenter.Instance != null)
            {
                Transform t = SpaceCenter.Instance.transform;
                if (seenIds.Add(t.GetInstanceID()))
                    roots.Add(t);
                kscCenter = t.position;
                hasKscCenter = true;
            }

            Vector3 vesselPos = Vector3.zero;
            bool hasVesselPos = false;
            if (FlightGlobals.ActiveVessel != null)
            {
                vesselPos = FlightGlobals.ActiveVessel.transform.position;
                hasVesselPos = true;
            }

            PQSCity[] cities = FindObjectsOfType<PQSCity>();
            for (int i = 0; i < cities.Length; i++)
            {
                if (cities[i] == null) continue;
                Transform tr = cities[i].transform;
                if (ShouldIncludeSiteTransform(tr, cities[i].name, kscCenter, hasKscCenter, vesselPos, hasVesselPos, forceAllSites))
                {
                    if (seenIds.Add(tr.GetInstanceID()))
                        roots.Add(tr);
                }
            }

            PQSCity2[] cities2 = FindObjectsOfType<PQSCity2>();
            for (int i = 0; i < cities2.Length; i++)
            {
                if (cities2[i] == null) continue;
                Transform tr = cities2[i].transform;
                if (ShouldIncludeSiteTransform(tr, cities2[i].name, kscCenter, hasKscCenter, vesselPos, hasVesselPos, forceAllSites))
                {
                    if (seenIds.Add(tr.GetInstanceID()))
                        roots.Add(tr);
                }
            }

            DestructibleBuilding[] facilities = FindObjectsOfType<DestructibleBuilding>();
            for (int i = 0; i < facilities.Length; i++)
            {
                if (facilities[i] == null) continue;
                Transform tr = facilities[i].transform;
                bool nearKsc = hasKscCenter && Vector3.Distance(tr.position, kscCenter) < 5000f;
                bool nearVessel = hasVesselPos && Vector3.Distance(tr.position, vesselPos) < 15000f;
                if ((nearKsc || nearVessel) && seenIds.Add(tr.GetInstanceID()))
                {
                    roots.Add(tr);
                }
            }

            return roots;
        }

        private static bool ShouldIncludeSiteTransform(
            Transform tr,
            string siteName,
            Vector3 kscCenter,
            bool hasKscCenter,
            Vector3 vesselPos,
            bool hasVesselPos,
            bool forceAllSites)
        {
            if (hasKscCenter && Vector3.Distance(tr.position, kscCenter) < 5000f)
                return true;

            if (hasVesselPos && Vector3.Distance(tr.position, vesselPos) < 15000f)
                return true;

            if (!forceAllSites)
                return false;

            return ContainsAny(
                siteName ?? "",
                "KSC", "Runway", "LaunchPad", "Launch", "Airfield", "Desert", "Dessert",
                "Woomerang", "Island", "Baikerbanur", "Cove", "Crater", "Glacier",
                "VAB", "SPH", "Tracking", "Crawler", "Admin", "Mission", "RnD", "Astronaut");
        }

        private static bool IsMaterialSprite(Material m, string objName)
        {
            if (m == null || m.shader == null) return false;
            string sName = m.shader.name ?? "";
            Texture mainTex = SafeGetMainTexture(m);
            string texName = (mainTex != null) ? (mainTex.name ?? "") : "";

            if (ContainsAny(texName, "smoke", "grate") ||
                sName.IndexOf("Alpha Blended", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            bool maskedTex = sName.IndexOf("MaskedTexture", StringComparison.OrdinalIgnoreCase) >= 0;
            bool fxFlare =
                maskedTex ||
                ContainsAny(objName, "fx_flare", "flare_wide") ||
                ContainsAny(texName, "ksc_fx_flare", "fx_flare");

            return fxFlare ||
                   sName.IndexOf("Particles/Additive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sName.IndexOf("Additive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sName.IndexOf("Flare", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sName.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsMaterialEmissive(Material m)
        {
            if (m == null || m.shader == null) return false;
            string sName = m.shader.name ?? "";
            return m.HasProperty("_EmissiveColor") &&
                   sName.IndexOf("Emissive", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void TryRegisterSiteRenderer(Renderer ren)
        {
            int id = ren.GetInstanceID();
            if (_kscHooks.ContainsKey(id))
                return;

            Material[] shared = ren.sharedMaterials;
            if (shared == null || shared.Length == 0)
                return;

            string objName = ren.gameObject.name ?? "";

            if (ContainsAny(objName, "smoke", "steam", "dust", "grate", "padfx"))
                return;

            bool isUnderRunwayFacility = IsUnderHierarchy(ren.transform.parent, "runway");
            bool isUnderDesertAirfield =
                IsUnderHierarchy(ren.transform.parent, "desert_airfield") ||
                IsUnderHierarchy(ren.transform.parent, "dessert_airfield") ||
                (IsUnderHierarchy(ren.transform.parent, "airfield") &&
                 (IsUnderHierarchy(ren.transform.parent, "desert") || IsUnderHierarchy(ren.transform.parent, "dessert")));

            bool hasLightMat = false;
            bool isSpriteShader = false;
            bool isParticlesAdditive = false;
            bool isMaskedTextureShader = false;
            bool isFxFlareAsset = false;
            bool hasEmissiveSlot = false;

            for (int i = 0; i < shared.Length; i++)
            {
                Material m = shared[i];
                if (m == null || m.shader == null) continue;

                string sName = m.shader.name ?? "";
                Texture mainTex = SafeGetMainTexture(m);
                string texName = (mainTex != null) ? (mainTex.name ?? "") : "";

                if (ContainsAny(texName, "smoke", "grate") ||
                    sName.IndexOf("Alpha Blended", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                bool maskedTex = sName.IndexOf("MaskedTexture", StringComparison.OrdinalIgnoreCase) >= 0;
                bool fxFlare =
                    maskedTex ||
                    ContainsAny(objName, "fx_flare", "flare_wide") ||
                    ContainsAny(texName, "ksc_fx_flare", "fx_flare");

                bool particlesAdd = sName.IndexOf("Particles/Additive", StringComparison.OrdinalIgnoreCase) >= 0;
                bool sprite = IsMaterialSprite(m, objName);
                bool emissive = IsMaterialEmissive(m);

                if (sprite || emissive)
                {
                    hasLightMat = true;
                    if (sprite) isSpriteShader = true;
                    if (emissive) hasEmissiveSlot = true;
                    if (particlesAdd) isParticlesAdditive = true;
                    if (maskedTex) isMaskedTextureShader = true;
                    if (fxFlare) isFxFlareAsset = true;
                }
            }

            if (!hasLightMat)
                return;

            KSCLightHook hook = new KSCLightHook
            {
                Renderer = ren,
                IsSpriteShader = isSpriteShader,
                IsParticlesAdditive = isParticlesAdditive,
                HasEmissiveSlot = hasEmissiveSlot,
                OrigRendererEnabled = ren.enabled,
                OrigSharedMats = shared,
                ClonedMats = new Material[shared.Length],
                MatIsSprite = new bool[shared.Length],
                MatIsEmissive = new bool[shared.Length],
                OrigTextures = new Texture[shared.Length],
                OrigColors = new Color[shared.Length]
            };

            for (int i = 0; i < shared.Length; i++)
            {
                if (shared[i] != null)
                {
                    hook.MatIsSprite[i] = IsMaterialSprite(shared[i], objName);
                    hook.MatIsEmissive[i] = IsMaterialEmissive(shared[i]);
                    hook.ClonedMats[i] = new Material(shared[i]) { hideFlags = HideFlags.HideAndDontSave };
                    hook.OrigTextures[i] = SafeGetMainTexture(shared[i]);
                    hook.OrigColors[i] = ReadMatColor(shared[i], PickColorProperty(shared[i], hook.MatIsSprite[i]));
                }
            }

            Texture tex0Obj = (hook.OrigTextures.Length > 0) ? hook.OrigTextures[0] : null;
            string tex0 = (tex0Obj != null) ? (tex0Obj.name ?? "") : "";

            bool isWide01GlideslopeFlare =
                ContainsAny(objName, "flare_wide_01") ||
                ContainsAny(tex0, "flare_wide_01");

            bool isTowerRedBeacon =
                ContainsAny(objName, "flare_wide_02", "flare_wide_03") ||
                ContainsAny(tex0, "flare_wide_02", "flare_wide_03") ||
                (isMaskedTextureShader && !isWide01GlideslopeFlare) ||
                (!isUnderRunwayFacility && !isUnderDesertAirfield && isFxFlareAsset && !isWide01GlideslopeFlare);

            bool isGlideslopeLamp =
                !isSpriteShader &&
                ContainsAny(objName, "light_large", "runway_light", "papi", "vasi", "glide", "slope", "flood");

            bool isRunwayEdgeAsset =
                isUnderRunwayFacility ||
                (isUnderDesertAirfield &&
                 (isSpriteShader ||
                  ContainsAny(objName, "_lights", "edge", "runway", "strip", "end09", "end27", "section") ||
                  ContainsAny(tex0, "vab_interior_lights", "runway_lights")));

            if (isTowerRedBeacon)
            {
                hook.Role = KSCLightRole.KSCBeaconFlare;
                MeshFilter mf = ren.GetComponent<MeshFilter>();
                Vector3 localCenter = (mf != null && mf.sharedMesh != null) ? mf.sharedMesh.bounds.center : Vector3.zero;
                CreateLocalHDRPinpointBulb(ren.transform, localCenter, 0.55f, _controller.KSCBeaconColor, out hook.ReplacementBulb, out hook.ReplacementMat);
            }
            else if ((isUnderRunwayFacility || isUnderDesertAirfield) && (isWide01GlideslopeFlare || isFxFlareAsset))
            {
                hook.Role = KSCLightRole.RunwayEndFlare;
            }
            else if ((isUnderRunwayFacility || isUnderDesertAirfield) && isGlideslopeLamp)
            {
                hook.Role = KSCLightRole.RunwayEnd;
            }
            else if (isRunwayEdgeAsset)
            {
                hook.Role = KSCLightRole.RunwayEdge;
                if (!hook.HasEmissiveSlot || (_controller != null && !_controller.ReplaceKSCBeaconFlares))
                {
                    for (int i = 0; i < hook.OrigTextures.Length; i++)
                    {
                        if (hook.MatIsSprite[i] && hook.OrigTextures[i] != null)
                            GetOrBuildSharpenedAtlas(hook.OrigTextures[i]);
                    }
                }
            }
            else if (isSpriteShader && (ContainsAny(objName, "flare", "beacon", "strobe") || ContainsAny(tex0, "flare", "beacon")))
            {
                hook.Role = KSCLightRole.KSCBeaconFlare;
                MeshFilter mf = ren.GetComponent<MeshFilter>();
                Vector3 localCenter = (mf != null && mf.sharedMesh != null) ? mf.sharedMesh.bounds.center : Vector3.zero;
                CreateLocalHDRPinpointBulb(ren.transform, localCenter, 0.55f, _controller.KSCBeaconColor, out hook.ReplacementBulb, out hook.ReplacementMat);
            }
            else
            {
                Color c0 = hook.OrigColors.Length > 0 ? hook.OrigColors[0] : Color.white;
                bool redTint = c0.r > c0.g * 1.4f && c0.r > c0.b * 1.4f;
                bool isBeacon =
                    redTint ||
                    ContainsAny(objName, "beacon", "strobe", "warning", "redlight", "red_light", "obstruction");

                hook.Role = isBeacon ? KSCLightRole.BuildingBeacon : KSCLightRole.BuildingWindow;
            }

            _kscHooks[id] = hook;
        }

        private static void CreateLocalHDRPinpointBulb(
            Transform parent,
            Vector3 localPos,
            float diameterMeters,
            Color baseCol,
            out GameObject bulb,
            out Material mat)
        {
            bulb = null;
            mat = null;

            Shader bulbShader =
                Shader.Find("KSP/Emissive/Diffuse") ??
                Shader.Find("KSP/Unlit") ??
                Shader.Find("Unlit/Color");

            if (bulbShader == null || parent == null)
                return;

            bulb = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            bulb.name = "PLF_HDRBulb";
            bulb.layer = 0;
            bulb.transform.SetParent(parent, false);
            bulb.transform.localPosition = localPos;
            bulb.transform.localRotation = Quaternion.identity;

            ApplyWorldDiameterScale(bulb.transform, parent, diameterMeters);

            Component col = bulb.GetComponent("Collider");
            if (col != null) Destroy(col);

            mat = new Material(bulbShader) { hideFlags = HideFlags.HideAndDontSave };
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", Texture2D.whiteTexture);
            if (mat.HasProperty("_Emissive")) mat.SetTexture("_Emissive", Texture2D.whiteTexture);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.black);
            if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", baseCol);

            MeshRenderer mr = bulb.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.sharedMaterial = mat;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
            }

            bulb.SetActive(false);
        }

        private static void ApplyWorldDiameterScale(Transform bulbTr, Transform parent, float diameterMeters)
        {
            Vector3 lossy = parent.lossyScale;
            float sx = Mathf.Abs(lossy.x) > 0.001f ? (diameterMeters / Mathf.Abs(lossy.x)) : diameterMeters;
            float sy = Mathf.Abs(lossy.y) > 0.001f ? (diameterMeters / Mathf.Abs(lossy.y)) : diameterMeters;
            float sz = Mathf.Abs(lossy.z) > 0.001f ? (diameterMeters / Mathf.Abs(lossy.z)) : diameterMeters;
            bulbTr.localScale = new Vector3(sx, sy, sz);
        }

        private float ComputeLocalNightFactor(Vector3 worldPos)
        {
            if (Planetarium.fetch == null || Planetarium.fetch.Sun == null)
                return 0.0f;

            CelestialBody homeBody = (SpaceCenter.Instance != null && SpaceCenter.Instance.cb != null)
                ? SpaceCenter.Instance.cb
                : FlightGlobals.GetHomeBody();

            if (homeBody == null)
                return 0.0f;

            Vector3d posD = new Vector3d(worldPos.x, worldPos.y, worldPos.z);
            Vector3 up = ((Vector3)(posD - homeBody.position)).normalized;
            Vector3 toSun = ((Vector3)(Planetarium.fetch.Sun.position - posD)).normalized;
            float sunDot = Vector3.Dot(up, toSun);

            return 1.0f - GlslSmoothStep(-0.04f, 0.025f, sunDot);
        }

        private void ApplyKSCOverrides(bool forceRefresh)
        {
            bool enable = _controller != null && _controller.OverhaulKSCLights;
            bool replaceFlares = _controller != null && _controller.ReplaceKSCBeaconFlares;
            Color beaconBase = _controller.KSCBeaconColor;
            Texture2D clearTex = EnsureClearTexture();
            int cfgVer = _kscConfigVersion;

            foreach (var kv in _kscHooks)
            {
                KSCLightHook h = kv.Value;
                if (h.Renderer == null)
                    continue;

                if (!enable)
                {
                    if (!h.HasAppliedState || h.LastAppliedEnable || forceRefresh)
                    {
                        RestoreKSCHook(h);
                        h.HasAppliedState = true;
                        h.LastAppliedEnable = false;
                        h.LastAppliedReplaceFlares = replaceFlares;
                        h.LastAppliedConfigVersion = cfgVer;
                        h.LastAppliedNightFactor = -1f;
                    }
                    continue;
                }

                if (h.Role == KSCLightRole.RunwayEndFlare)
                {
                    bool desiredEnabled = replaceFlares ? false : h.OrigRendererEnabled;
                    if (h.Renderer.enabled != desiredEnabled)
                        h.Renderer.enabled = desiredEnabled;
                    h.HasAppliedState = true;
                    h.LastAppliedEnable = true;
                    h.LastAppliedReplaceFlares = replaceFlares;
                    h.LastAppliedConfigVersion = cfgVer;
                    continue;
                }

                float nightFactor = ComputeLocalNightFactor(h.Renderer.transform.position);
                bool hierarchyActive = h.Renderer.gameObject.activeInHierarchy;

                if (!forceRefresh &&
                    h.HasAppliedState &&
                    h.LastAppliedEnable == enable &&
                    h.LastAppliedReplaceFlares == replaceFlares &&
                    h.LastAppliedConfigVersion == cfgVer &&
                    h.LastAppliedHierarchyActive == hierarchyActive &&
                    Mathf.Abs(nightFactor - h.LastAppliedNightFactor) < 0.002f)
                {
                    continue;
                }

                h.HasAppliedState = true;
                h.LastAppliedEnable = enable;
                h.LastAppliedReplaceFlares = replaceFlares;
                h.LastAppliedConfigVersion = cfgVer;
                h.LastAppliedHierarchyActive = hierarchyActive;
                h.LastAppliedNightFactor = nightFactor;

                bool isNight = nightFactor > 0.005f;

                if (h.Role == KSCLightRole.KSCBeaconFlare)
                {
                    if (replaceFlares)
                    {
                        if (h.Renderer.enabled)
                            h.Renderer.enabled = false;

                        if (h.ReplacementBulb != null && h.ReplacementMat != null)
                        {
                            bool bulbOn = isNight && hierarchyActive;
                            if (h.ReplacementBulb.activeSelf != bulbOn)
                            {
                                h.ReplacementBulb.SetActive(bulbOn);
                                if (bulbOn)
                                    ApplyWorldDiameterScale(h.ReplacementBulb.transform, h.Renderer.transform, 0.55f);
                            }

                            if (bulbOn)
                            {
                                float beaconBulbGain = _controller.KSCBeaconHDRScale * nightFactor;
                                Color beaconHDR = new Color(
                                    beaconBase.r * beaconBulbGain,
                                    beaconBase.g * beaconBulbGain,
                                    beaconBase.b * beaconBulbGain,
                                    1.0f);
                                SetBulbColor(h.ReplacementMat, beaconHDR);
                            }
                        }
                    }
                    else
                    {
                        if (h.Renderer.enabled != h.OrigRendererEnabled)
                            h.Renderer.enabled = h.OrigRendererEnabled;

                        if (h.ReplacementBulb != null && h.ReplacementBulb.activeSelf)
                            h.ReplacementBulb.SetActive(false);

                        EnsureOrigMaterialsAssigned(h);
                    }
                    continue;
                }

                if (h.Role == KSCLightRole.RunwayEdge)
                {
                    bool suppressEdgeSprites = replaceFlares && h.HasEmissiveSlot;

                    if (!isNight && !suppressEdgeSprites)
                    {
                        EnsureOrigMaterialsAssigned(h);
                        continue;
                    }

                    EnsureClonedMaterialsAssigned(h);

                    if (suppressEdgeSprites)
                    {
                        float bulbGain = isNight ? (_controller.RunwayEdgeBrightness * 2.50f * nightFactor) : 0.0f;
                        Color edgeBulbEmissive = isNight
                            ? new Color(1.00f * bulbGain, 0.96f * bulbGain, 0.88f * bulbGain, 1.00f)
                            : Color.black;

                        for (int i = 0; i < h.ClonedMats.Length; i++)
                        {
                            Material cm = h.ClonedMats[i];
                            if (cm == null) continue;

                            if (h.MatIsSprite[i])
                            {
                                SafeSetMainTexture(cm, clearTex);
                                SetSpriteOrEmissiveColor(cm, true, Color.clear);
                            }
                            else if (h.MatIsEmissive[i])
                            {
                                SetSpriteOrEmissiveColor(cm, false, edgeBulbEmissive);
                            }
                        }

                        SyncDualMaterialPropertyBlock(h.Renderer, Color.clear, edgeBulbEmissive);
                    }
                    else
                    {
                        float edgeVal = _controller.RunwayEdgeBrightness * nightFactor;
                        Color edgeAdditive = new Color(1.00f * edgeVal, 0.96f * edgeVal, 0.88f * edgeVal, 0.50f);
                        Color edgeEmissive = new Color(1.00f * edgeVal, 0.96f * edgeVal, 0.88f * edgeVal, 1.00f);

                        for (int i = 0; i < h.ClonedMats.Length; i++)
                        {
                            Material cm = h.ClonedMats[i];
                            if (cm == null) continue;

                            if (h.MatIsSprite[i])
                            {
                                if (h.OrigTextures[i] != null)
                                {
                                    Texture2D sharpAtlas = GetOrBuildSharpenedAtlas(h.OrigTextures[i]);
                                    if (sharpAtlas != null)
                                        SafeSetMainTexture(cm, sharpAtlas);
                                }
                                SetSpriteOrEmissiveColor(cm, true, edgeAdditive);
                            }
                            else if (h.MatIsEmissive[i])
                            {
                                SetSpriteOrEmissiveColor(cm, false, edgeEmissive);
                            }
                        }

                        SyncDualMaterialPropertyBlock(h.Renderer, edgeAdditive, edgeEmissive);
                    }
                    continue;
                }

                if (!isNight)
                {
                    EnsureOrigMaterialsAssigned(h);
                    continue;
                }

                EnsureClonedMaterialsAssigned(h);

                if (h.Role == KSCLightRole.RunwayEnd)
                {
                    float endLensGain = _controller.RunwayEndBrightness * 2.00f * nightFactor;
                    Color endHousingEmissive = new Color(1.00f * endLensGain, 0.96f * endLensGain, 0.86f * endLensGain, 1.00f);

                    for (int i = 0; i < h.ClonedMats.Length; i++)
                    {
                        Material cm = h.ClonedMats[i];
                        if (cm == null || !h.MatIsEmissive[i]) continue;
                        SetSpriteOrEmissiveColor(cm, false, endHousingEmissive);
                    }
                    SyncMaterialPropertyBlock(h.Renderer, endHousingEmissive, false);
                }
                else
                {
                    float scale = (h.Role == KSCLightRole.BuildingBeacon)
                        ? _controller.KSCBeaconHDRScale
                        : _controller.KSCWindowEmissiveScale;

                    for (int i = 0; i < h.ClonedMats.Length; i++)
                    {
                        Material cm = h.ClonedMats[i];
                        if (cm == null) continue;
                        if (!h.MatIsSprite[i] && !h.MatIsEmissive[i]) continue;

                        Color baseCol = h.OrigColors[i];
                        if (h.Role == KSCLightRole.BuildingBeacon)
                        {
                            baseCol = beaconBase;
                        }
                        else if (baseCol.maxColorComponent < 0.02f)
                        {
                            baseCol = new Color(1.0f, 0.90f, 0.72f, 1.0f);
                        }

                        float alphaOut = h.IsParticlesAdditive ? Mathf.Clamp01(scale * 0.5f * nightFactor) : baseCol.a;
                        Color scaled = new Color(
                            baseCol.r * scale * nightFactor,
                            baseCol.g * scale * nightFactor,
                            baseCol.b * scale * nightFactor,
                            alphaOut);

                        SetSpriteOrEmissiveColor(cm, h.MatIsSprite[i], scaled);
                        if (i == 0)
                            SyncMaterialPropertyBlock(h.Renderer, scaled, h.MatIsSprite[i]);
                    }
                }
            }
        }

        private static void SetBulbColor(Material mat, Color hdrCol)
        {
            if (mat == null) return;
            if (mat.HasProperty(ID_EmissiveColor)) mat.SetColor(ID_EmissiveColor, hdrCol);
            else if (mat.HasProperty(ID_TintColor)) mat.SetColor(ID_TintColor, hdrCol);
            else if (mat.HasProperty(ID_Color)) mat.SetColor(ID_Color, hdrCol);
        }

        private static void EnsureClonedMaterialsAssigned(KSCLightHook h)
        {
            if (h.Renderer == null || h.ClonedMats == null || h.ClonedMats.Length == 0 || h.UsingClonedMats)
                return;

            h.Renderer.sharedMaterials = h.ClonedMats;
            h.UsingClonedMats = true;
        }

        private static void EnsureOrigMaterialsAssigned(KSCLightHook h)
        {
            if (h.Renderer == null || h.OrigSharedMats == null || h.OrigSharedMats.Length == 0 || !h.UsingClonedMats)
                return;

            h.Renderer.sharedMaterials = h.OrigSharedMats;
            h.UsingClonedMats = false;
        }

        private void SyncMaterialPropertyBlock(Renderer ren, Color col, bool isSpriteShader)
        {
            if (ren == null || !ren.HasPropertyBlock())
                return;

            ren.GetPropertyBlock(_sharedMPB);
            if (!isSpriteShader)
            {
                _sharedMPB.SetColor(ID_EmissiveColor, col);
            }
            else
            {
                _sharedMPB.SetColor(ID_TintColor, col);
            }
            ren.SetPropertyBlock(_sharedMPB);
        }

        private void SyncDualMaterialPropertyBlock(Renderer ren, Color tintCol, Color emissiveCol)
        {
            if (ren == null || !ren.HasPropertyBlock())
                return;

            ren.GetPropertyBlock(_sharedMPB);
            _sharedMPB.SetColor(ID_TintColor, tintCol);
            _sharedMPB.SetColor(ID_EmissiveColor, emissiveCol);
            ren.SetPropertyBlock(_sharedMPB);
        }

        private static void SetSpriteOrEmissiveColor(Material cm, bool isSpriteShader, Color target)
        {
            if (cm == null) return;

            if (!isSpriteShader && cm.HasProperty(ID_EmissiveColor))
            {
                cm.SetColor(ID_EmissiveColor, target);
                return;
            }

            bool setAny = false;
            if (cm.HasProperty(ID_TintColor)) { cm.SetColor(ID_TintColor, target); setAny = true; }
            if (cm.HasProperty(ID_EmissiveColor)) { cm.SetColor(ID_EmissiveColor, target); setAny = true; }
            if (cm.HasProperty(ID_Color) && (!setAny || isSpriteShader)) { cm.SetColor(ID_Color, target); }
        }

        private static void RestoreKSCHook(KSCLightHook h)
        {
            if (h.Renderer == null) return;

            h.Renderer.enabled = h.OrigRendererEnabled;

            if (h.ReplacementBulb != null && h.ReplacementBulb.activeSelf)
                h.ReplacementBulb.SetActive(false);

            if (h.ClonedMats != null && h.OrigTextures != null)
            {
                for (int i = 0; i < h.ClonedMats.Length; i++)
                {
                    if (h.ClonedMats[i] != null && h.OrigTextures[i] != null)
                        SafeSetMainTexture(h.ClonedMats[i], h.OrigTextures[i]);
                }
            }

            if (h.OrigSharedMats != null && h.UsingClonedMats)
            {
                h.Renderer.sharedMaterials = h.OrigSharedMats;
                h.UsingClonedMats = false;
            }
        }

        private void RecountHooks()
        {
            int runway = 0;
            int bldg = 0;
            int beacons = 0;
            foreach (var kv in _kscHooks)
            {
                KSCLightRole role = kv.Value.Role;
                if (role == KSCLightRole.RunwayEdge || role == KSCLightRole.RunwayEnd || role == KSCLightRole.RunwayEndFlare)
                {
                    runway++;
                }
                else if (role == KSCLightRole.KSCBeaconFlare)
                {
                    beacons++;
                }
                else
                {
                    bldg++;
                    if (role == KSCLightRole.BuildingBeacon)
                        beacons++;
                }
            }
            HookedRunwayCount = runway;
            HookedBuildingCount = bldg;
            HookedBeaconCount = beacons;
        }

        public void LogDiagnostics()
        {
            float localNight = (FlightGlobals.ActiveVessel != null)
                ? ComputeLocalNightFactor(FlightGlobals.ActiveVessel.transform.position)
                : 0.0f;
            float kscNight = (SpaceCenter.Instance != null)
                ? ComputeLocalNightFactor(SpaceCenter.Instance.transform.position)
                : 0.0f;

            string bodyName = (FlightGlobals.currentMainBody != null) ? FlightGlobals.currentMainBody.name : "none";
            double altASL = (FlightGlobals.ActiveVessel != null) ? FlightGlobals.ActiveVessel.altitude : -1.0;
            bool additiveSun = _controller != null && _controller.HasTUFX && _controller.IsActiveCameraHDR && _controller.OverrideScattererSunflare;

            Debug.Log("[ProceduralLensFlares] === v" + ProceduralLensFlareController.ModVersion + " World Hook Summary ===");
            Debug.Log(string.Format(
                "[ProceduralLensFlares] Scene={0} | Body={1} | AltASL={2:F0}m | VesselNight={3:F2} | KSCNight={4:F2}",
                HighLogic.LoadedScene, bodyName, altASL, localNight, kscNight));
            Debug.Log(string.Format(
                "[ProceduralLensFlares] SunHooks={0} (AdditiveCapture={1}) | ScaledSunRens={2} | Runway={3} | Buildings={4} | Beacons={5}",
                _sunHooks.Count, additiveSun, _scaledSunHooks.Count,
                HookedRunwayCount, HookedBuildingCount, HookedBeaconCount));
        }

        private static Texture SafeGetMainTexture(Material m)
        {
            if (m != null && m.HasProperty(ID_MainTex))
                return m.mainTexture;
            return null;
        }

        private static void SafeSetMainTexture(Material m, Texture tex)
        {
            if (m != null && m.HasProperty(ID_MainTex) && m.mainTexture != tex)
                m.mainTexture = tex;
        }

        private static bool IsUnderHierarchy(Transform tr, string token)
        {
            while (tr != null)
            {
                if (!string.IsNullOrEmpty(tr.name) &&
                    tr.name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
                tr = tr.parent;
            }
            return false;
        }

        private static bool ContainsAny(string text, params string[] tokens)
        {
            if (string.IsNullOrEmpty(text))
                return false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static string PickColorProperty(Material m, bool preferTint)
        {
            if (m == null) return null;
            if (!preferTint && m.HasProperty("_EmissiveColor")) return "_EmissiveColor";
            if (m.HasProperty("_TintColor")) return "_TintColor";
            if (m.HasProperty("_EmissiveColor")) return "_EmissiveColor";
            if (m.HasProperty("_Color")) return "_Color";
            return null;
        }

        private static Color ReadMatColor(Material m, string prop)
        {
            if (m != null && !string.IsNullOrEmpty(prop) && m.HasProperty(prop))
                return m.GetColor(prop);
            return Color.white;
        }

        private void OnDestroy()
        {
            GameEvents.onFlightReady.Remove(OnFlightSceneEvent);
            GameEvents.onVesselChange.Remove(OnVesselChanged);
            GameEvents.onDominantBodyChange.Remove(OnDominantBodyChanged);

            foreach (var kv in _sunHooks)
                RestoreScattererHook(kv.Value);
            _sunHooks.Clear();

            foreach (var kv in _scaledSunHooks)
            {
                if (kv.Value.Renderer != null)
                    kv.Value.Renderer.enabled = kv.Value.OrigEnabled;
            }
            _scaledSunHooks.Clear();

            foreach (var kv in _kscHooks)
            {
                KSCLightHook h = kv.Value;
                RestoreKSCHook(h);
                if (h.ReplacementBulb != null) Destroy(h.ReplacementBulb);
                if (h.ReplacementMat != null) Destroy(h.ReplacementMat);
                if (h.ClonedMats != null)
                {
                    for (int i = 0; i < h.ClonedMats.Length; i++)
                    {
                        if (h.ClonedMats[i] != null) Destroy(h.ClonedMats[i]);
                    }
                }
            }
            _kscHooks.Clear();

            foreach (var kv in _sharpenedAtlases)
            {
                if (kv.Value.OutputTex != null) Destroy(kv.Value.OutputTex);
            }
            _sharpenedAtlases.Clear();

            if (_sunCoreTex != null) Destroy(_sunCoreTex);
            if (_sunSpikesTex != null) Destroy(_sunSpikesTex);
        }
    }
}