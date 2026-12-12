using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ProceduralLensFlares
{
    // =========================================================================
    // ProceduralLensFlares v1.0.0 — Vessel Light Parts, Landing Gear & EVA
    // =========================================================================
    public class VesselLightingPolisher : MonoBehaviour
    {
        private ProceduralLensFlareController _controller;

        private readonly MaterialPropertyBlock _sharedMPB = new MaterialPropertyBlock();
        private readonly List<int> _pruneIdBuffer = new List<int>(16);

        // Event-driven rescan + capped follow-ups (catches late Waterfall spawns without perpetual polling)
        private bool _rescanQueued;
        private int _followUpScansRemaining;
        private float _nextFollowUpTime = -1f;

        // Cached HDR additive shader for EVA helmet flare upgrade (zero per-scan Shader.Find)
        private static bool _hdrAdditiveShaderLookedUp;
        private static Shader _cachedHdrAdditiveShader;

        // Cached reflection members (zero per-frame reflection overhead, zero hard DLL dependencies)
        private static bool _reflectionInitialized;
        private static FieldInfo _fiML_CastLight;
        private static FieldInfo _fiML_IsBlinking;
        private static FieldInfo _fiML_BlinkState;
        private static FieldInfo _fiML_LightMeshRenderer;
        private static FieldInfo _fiMCC_Renderers;

        private static readonly int ID_EmissiveColor = Shader.PropertyToID("_EmissiveColor");
        private static readonly int ID_MainTex = Shader.PropertyToID("_MainTex");
        private static readonly int ID_TintColor = Shader.PropertyToID("_TintColor");
        private static readonly int ID_Color = Shader.PropertyToID("_Color");
        private static readonly int ID_Brightness = Shader.PropertyToID("_Brightness");
        private static readonly int ID_StartTint = Shader.PropertyToID("_StartTint");
        private static readonly int ID_EndTint = Shader.PropertyToID("_EndTint");

        private class WaterfallFlareRef
        {
            public Renderer Renderer;
            public bool OrigEnabled;
            public bool WasSuppressed;
        }

        private class StockLightFlareRef
        {
            public Light LightComp;
            public Flare OrigFlare;
            public LensFlare LensFlareComp;
            public bool OrigLensFlareEnabled;
            public Renderer FlareRenderer;
            public bool OrigRendererEnabled;
            public bool WasSuppressed;
        }

        private class LightPartHook
        {
            public Part Part;
            public ModuleLight ModuleLight;
            public List<Light> Lights = new List<Light>();
            public List<float> RefIntensities = new List<float>();
            public List<Renderer> LensRenderers = new List<Renderer>();
            public List<WaterfallFlareRef> WaterfallFlares = new List<WaterfallFlareRef>();
            public List<StockLightFlareRef> StockFlares = new List<StockLightFlareRef>();
            public bool WasEmissiveApplied;
        }

        private class EVALampMatRef
        {
            public Renderer Renderer;
            public int MaterialIndex;
            public bool IsMultiMaterial;
            public bool IsSpriteShader;
            public bool UsesClonedAdditiveMat;
            public bool UsingClonedMat;
            public Material[] OrigSharedMats;
            public Material[] ClonedSharedMats;
            public Material ClonedMat;
            public bool WasApplied;
        }

        private class EVAHelmetHook
        {
            public Part Part;
            public KerbalEVA KerbalEVA;
            public List<Light> SpotLights = new List<Light>();
            public List<EVALampMatRef> LampMaterials = new List<EVALampMatRef>();
        }

        private readonly Dictionary<int, LightPartHook> _lightHooks = new Dictionary<int, LightPartHook>();
        private readonly Dictionary<int, EVAHelmetHook> _evaHooks = new Dictionary<int, EVAHelmetHook>();

        public int HookedLightPartCount { get { return _lightHooks.Count; } }
        public int HookedWaterfallFlareCount { get; private set; }
        public int HookedStockFlareCount { get; private set; }
        public int HookedEVACount { get { return _evaHooks.Count; } }

        public void Initialize(ProceduralLensFlareController controller)
        {
            _controller = controller;
            InitReflectionCache();

            GameEvents.onFlightReady.Add(OnSceneEvent);
            GameEvents.onVesselCreate.Add(OnVesselEvent);
            GameEvents.onVesselLoaded.Add(OnVesselEvent);
            GameEvents.onVesselWasModified.Add(OnVesselEvent);
            GameEvents.onVesselChange.Add(OnVesselEvent);
            GameEvents.onVesselGoOffRails.Add(OnVesselEvent);
            GameEvents.onVesselDestroy.Add(OnVesselEvent);
            GameEvents.onCrewOnEva.Add(OnCrewEvaEvent);
            GameEvents.onPartDie.Add(OnPartDie);

            RescanLoadedVessels(true);
            ScheduleCappedFollowUps();
        }

        private static Shader GetCachedHdrAdditiveShader()
        {
            if (!_hdrAdditiveShaderLookedUp)
            {
                _hdrAdditiveShaderLookedUp = true;
                _cachedHdrAdditiveShader =
                    Shader.Find("Legacy Shaders/Particles/Additive") ??
                    Shader.Find("Particles/Additive") ??
                    Shader.Find("KSP/Particles/Additive");
            }
            return _cachedHdrAdditiveShader;
        }

        private void ScheduleCappedFollowUps()
        {
            _followUpScansRemaining = 2;
            _nextFollowUpTime = Time.unscaledTime + 0.5f;
        }

        private static void InitReflectionCache()
        {
            if (_reflectionInitialized)
                return;
            _reflectionInitialized = true;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type mlType = typeof(ModuleLight);
            _fiML_CastLight = mlType.GetField("castLight", flags);
            _fiML_IsBlinking = mlType.GetField("isBlinking", flags);
            _fiML_BlinkState = mlType.GetField("blinkState", flags);
            _fiML_LightMeshRenderer = mlType.GetField("lightMeshRenderer", flags);

            Type mccType = typeof(ModuleColorChanger);
            _fiMCC_Renderers = mccType.GetField("renderers", flags);
        }

        private void OnSceneEvent()
        {
            _rescanQueued = true;
            ScheduleCappedFollowUps();
        }

        private void OnVesselEvent(Vessel v)
        {
            _rescanQueued = true;
            ScheduleCappedFollowUps();
        }

        private void OnCrewEvaEvent(GameEvents.FromToAction<Part, Part> data)
        {
            _rescanQueued = true;
            ScheduleCappedFollowUps();
        }

        private void OnPartDie(Part p)
        {
            if (p == null) return;
            int id = p.GetInstanceID();
            LightPartHook lh;
            if (_lightHooks.TryGetValue(id, out lh))
            {
                _lightHooks.Remove(id);
                RecountStats();
            }

            EVAHelmetHook eh;
            if (_evaHooks.TryGetValue(id, out eh))
            {
                RestoreAndDestroyEVAMaterials(eh);
                _evaHooks.Remove(id);
            }
        }

        public void MarkDirty()
        {
            // Overrides are applied continuously in LateUpdate; kept for controller API symmetry.
        }

        public void RescanLoadedVessels(bool refreshExisting = true)
        {
            PruneDeadHooks();

            if (FlightGlobals.VesselsLoaded == null)
            {
                RecountStats();
                return;
            }

            for (int v = 0; v < FlightGlobals.VesselsLoaded.Count; v++)
            {
                Vessel vessel = FlightGlobals.VesselsLoaded[v];
                if (vessel == null || vessel.parts == null) continue;

                for (int p = 0; p < vessel.parts.Count; p++)
                {
                    Part part = vessel.parts[p];
                    if (part == null) continue;

                    // 1. EVA Kerbal Helmet Lights (no flare stripping)
                    KerbalEVA eva = part.FindModuleImplementing<KerbalEVA>();
                    if (eva != null)
                    {
                        RegisterOrRefreshEVAPart(part, eva, refreshExisting);
                        continue;
                    }

                    // 2. Light Parts & Landing Gear (strictly ModuleLight — skips engines & plain cockpits)
                    ModuleLight ml = part.FindModuleImplementing<ModuleLight>();
                    if (ml != null)
                    {
                        RegisterOrRefreshLightPart(part, ml, refreshExisting);
                    }
                }
            }

            RecountStats();
        }

        private void Update()
        {
            if (_controller == null)
                return;

            if (_rescanQueued)
            {
                _rescanQueued = false;
                RescanLoadedVessels(false);
                return;
            }

            if (_followUpScansRemaining > 0 && Time.unscaledTime >= _nextFollowUpTime)
            {
                _followUpScansRemaining--;
                RescanLoadedVessels(true);
                if (_followUpScansRemaining > 0)
                {
                    _nextFollowUpTime = Time.unscaledTime + 1.5f;
                }
            }
        }

        private void LateUpdate()
        {
            if (_controller == null)
                return;

            ApplyLightPartOverrides();
            ApplyEVAHelmetOverrides();
        }

        private void PruneDeadHooks()
        {
            _pruneIdBuffer.Clear();
            foreach (var kv in _lightHooks)
            {
                if (kv.Value.Part == null || kv.Value.ModuleLight == null)
                {
                    _pruneIdBuffer.Add(kv.Key);
                }
            }
            for (int i = 0; i < _pruneIdBuffer.Count; i++)
                _lightHooks.Remove(_pruneIdBuffer[i]);

            _pruneIdBuffer.Clear();
            foreach (var kv in _evaHooks)
            {
                if (kv.Value.Part == null || kv.Value.KerbalEVA == null)
                {
                    RestoreAndDestroyEVAMaterials(kv.Value);
                    _pruneIdBuffer.Add(kv.Key);
                }
            }
            for (int i = 0; i < _pruneIdBuffer.Count; i++)
                _evaHooks.Remove(_pruneIdBuffer[i]);
        }

        // ---------------------------------------------------------------------
        // 1. LIGHT PARTS & LANDING GEAR REGISTRATION
        // ---------------------------------------------------------------------

        private void RegisterOrRefreshLightPart(Part part, ModuleLight ml, bool refreshExisting)
        {
            int id = part.GetInstanceID();
            LightPartHook hook;
            bool isNew = !_lightHooks.TryGetValue(id, out hook);

            if (!isNew && !refreshExisting)
                return;

            if (isNew)
            {
                hook = new LightPartHook
                {
                    Part = part,
                    ModuleLight = ml
                };
                _lightHooks[id] = hook;
            }

            // Never strip Waterfall or mesh FX on any hybrid part that also carries an engine module
            bool hasEngine =
                part.FindModuleImplementing<ModuleEngines>() != null ||
                part.FindModuleImplementing<ModuleEnginesFX>() != null;

            // Collect cabin/cockpit window renderers controlled by ModuleColorChanger so we NEVER boost them
            HashSet<int> cabinExcludedIds = CollectColorChangerRendererIds(part);
            bool isCrewPart = part.CrewCapacity > 0 || part.FindModuleImplementing<ModuleCommand>() != null;

            // 1. Collect Unity Lights & prefab reference intensities (handles spawn-while-off accurately)
            if (isNew || hook.Lights.Count == 0)
            {
                hook.Lights.Clear();
                hook.RefIntensities.Clear();

                Light[] prefabLights = null;
                if (part.partInfo != null && part.partInfo.partPrefab != null)
                {
                    prefabLights = part.partInfo.partPrefab.GetComponentsInChildren<Light>(true);
                }

                Light[] partLights = part.GetComponentsInChildren<Light>(true);
                for (int i = 0; i < partLights.Length; i++)
                {
                    Light l = partLights[i];
                    if (l == null || l.type == LightType.Directional) continue;

                    hook.Lights.Add(l);

                    float refInt = l.intensity;
                    if (prefabLights != null)
                    {
                        for (int k = 0; k < prefabLights.Length; k++)
                        {
                            if (prefabLights[k] != null && prefabLights[k].name == l.name && prefabLights[k].intensity > 0.05f)
                            {
                                refInt = prefabLights[k].intensity;
                                break;
                            }
                        }
                    }
                    if (refInt < 0.05f) refInt = 1.0f;
                    hook.RefIntensities.Add(refInt);

                    // Register stock Unity Light.flare if present
                    if (l.flare != null && !ContainsStockLightFlare(hook.StockFlares, l))
                    {
                        hook.StockFlares.Add(new StockLightFlareRef
                        {
                            LightComp = l,
                            OrigFlare = l.flare
                        });
                    }
                }

                LensFlare[] lensFlares = part.GetComponentsInChildren<LensFlare>(true);
                for (int i = 0; i < lensFlares.Length; i++)
                {
                    LensFlare lf = lensFlares[i];
                    if (lf == null || ContainsStockLensFlare(hook.StockFlares, lf)) continue;
                    hook.StockFlares.Add(new StockLightFlareRef
                    {
                        LensFlareComp = lf,
                        OrigLensFlareEnabled = lf.enabled
                    });
                }
            }

            // 2. Collect Waterfall baked flare renderers on light parts / landing gear (re-checked on refresh for late spawns)
            Renderer[] allRenderers = part.GetComponentsInChildren<Renderer>(true);
            if (!hasEngine)
            {
                for (int i = 0; i < allRenderers.Length; i++)
                {
                    Renderer ren = allRenderers[i];
                    if (ren == null) continue;
                    if (ContainsWaterfallRenderer(hook.WaterfallFlares, ren)) continue;

                    if (IsWaterfallLightFlareRenderer(ren, part.transform))
                    {
                        hook.WaterfallFlares.Add(new WaterfallFlareRef
                        {
                            Renderer = ren,
                            OrigEnabled = ren.enabled
                        });
                    }
                }
            }

            // 3. Collect physical emissive lens renderers FIRST (protects them from stock flare stripping)
            if (isNew || hook.LensRenderers.Count == 0)
            {
                hook.LensRenderers.Clear();

                // First preference: ModuleLight's explicit lightMeshRenderer / lightMeshRendererName
                MeshRenderer explicitMeshRen = null;
                if (_fiML_LightMeshRenderer != null)
                {
                    explicitMeshRen = _fiML_LightMeshRenderer.GetValue(ml) as MeshRenderer;
                }

                if (explicitMeshRen != null &&
                    !cabinExcludedIds.Contains(explicitMeshRen.GetInstanceID()) &&
                    HasEmissiveMaterial(explicitMeshRen) &&
                    !ContainsWaterfallRenderer(hook.WaterfallFlares, explicitMeshRen))
                {
                    hook.LensRenderers.Add(explicitMeshRen);
                }

                string namedRenderer = ml.lightMeshRendererName ?? "";
                if (hook.LensRenderers.Count == 0 && !string.IsNullOrEmpty(namedRenderer))
                {
                    for (int i = 0; i < allRenderers.Length; i++)
                    {
                        Renderer ren = allRenderers[i];
                        if (ren == null || cabinExcludedIds.Contains(ren.GetInstanceID())) continue;
                        if (ContainsWaterfallRenderer(hook.WaterfallFlares, ren)) continue;

                        if (ren.gameObject.name.IndexOf(namedRenderer, StringComparison.OrdinalIgnoreCase) >= 0 &&
                            HasEmissiveMaterial(ren))
                        {
                            hook.LensRenderers.Add(ren);
                        }
                    }
                }

                // Fallback: all non-Waterfall, non-cabin emissive renderers on this light/landing gear part
                if (hook.LensRenderers.Count == 0)
                {
                    for (int i = 0; i < allRenderers.Length; i++)
                    {
                        Renderer ren = allRenderers[i];
                        if (ren == null || cabinExcludedIds.Contains(ren.GetInstanceID())) continue;
                        if (ContainsWaterfallRenderer(hook.WaterfallFlares, ren)) continue;
                        if (IsAnyWaterfallRenderer(ren)) continue;
                        if (!HasEmissiveMaterial(ren)) continue;

                        string rName = ren.gameObject.name ?? "";
                        if (ContainsAny(rName, "window", "cabin", "cockpit", "interior", "crew", "flare", "glow", "halo", "glare", "fx_"))
                            continue;

                        // On crewed parts that happen to also carry ModuleLight, require explicit light-fixture naming
                        if (isCrewPart && !ContainsAny(rName, "light", "lamp", "lens", "spot", "bulb", "beacon", "strobe", "headlight", "flood"))
                            continue;

                        hook.LensRenderers.Add(ren);
                    }
                }
            }

            // 4. Collect built-in stock additive/translucent billboard/flare mesh renderers (e.g. landing gear flares)
            if (!hasEngine)
            {
                HashSet<int> lensIds = new HashSet<int>();
                for (int i = 0; i < hook.LensRenderers.Count; i++)
                {
                    if (hook.LensRenderers[i] != null)
                        lensIds.Add(hook.LensRenderers[i].GetInstanceID());
                }

                for (int i = 0; i < allRenderers.Length; i++)
                {
                    Renderer ren = allRenderers[i];
                    if (ren == null) continue;

                    int rid = ren.GetInstanceID();
                    if (lensIds.Contains(rid) || cabinExcludedIds.Contains(rid)) continue;
                    if (ContainsWaterfallRenderer(hook.WaterfallFlares, ren)) continue;
                    if (ContainsStockFlareRenderer(hook.StockFlares, ren)) continue;

                    if (IsStockPartLightFlareRenderer(ren, part.transform))
                    {
                        hook.StockFlares.Add(new StockLightFlareRef
                        {
                            FlareRenderer = ren,
                            OrigRendererEnabled = ren.enabled
                        });
                    }
                }
            }
        }

        private static HashSet<int> CollectColorChangerRendererIds(Part part)
        {
            HashSet<int> ids = new HashSet<int>();
            List<ModuleColorChanger> changers = part.FindModulesImplementing<ModuleColorChanger>();
            if (changers == null || changers.Count == 0)
                return ids;

            for (int i = 0; i < changers.Count; i++)
            {
                ModuleColorChanger mcc = changers[i];
                if (mcc == null) continue;

                if (_fiMCC_Renderers != null)
                {
                    List<Renderer> list = _fiMCC_Renderers.GetValue(mcc) as List<Renderer>;
                    if (list != null)
                    {
                        for (int r = 0; r < list.Count; r++)
                        {
                            if (list[r] != null)
                                ids.Add(list[r].GetInstanceID());
                        }
                    }
                }
            }

            return ids;
        }

        private static bool IsAnyWaterfallRenderer(Renderer ren)
        {
            if (ren == null) return false;
            Material[] mats = ren.sharedMaterials;
            if (mats == null) return false;

            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                if (m != null && m.shader != null &&
                    (m.shader.name ?? "").IndexOf("Waterfall", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        // Identifies Waterfall baked flare/sprite renderers on light parts & landing gear while preserving
        // explicit volumetric light cones/beams unless they are billboard flare sprites.
        private static bool IsWaterfallLightFlareRenderer(Renderer ren, Transform partRoot)
        {
            if (ren == null) return false;
            Material[] mats = ren.sharedMaterials;
            if (mats == null || mats.Length == 0) return false;

            bool hasWaterfallShader = false;
            bool isBillboardShader = false;

            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                if (m == null || m.shader == null) continue;
                string sName = m.shader.name ?? "";
                if (sName.IndexOf("Waterfall", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    hasWaterfallShader = true;
                    if (sName.IndexOf("Billboard", StringComparison.OrdinalIgnoreCase) >= 0)
                        isBillboardShader = true;
                }
            }

            if (!hasWaterfallShader)
                return false;

            if (isBillboardShader)
                return true;

            string relPath = GetRelativePath(ren.transform, partRoot);

            // Preserve explicit volumetric light cones/beams unless also explicitly tagged as flare/glare
            bool looksLikeBeamCone =
                ContainsAny(relPath, "cone", "beam", "volumetric", "shaft") &&
                !ContainsAny(relPath, "flare", "glare", "halo", "sprite", "star", "lensflare");

            return !looksLikeBeamCone;
        }

        // Identifies built-in stock KSP additive/translucent billboard/flare mesh renderers
        // (such as the flare quads on stock landing gear wheels & spotlights) while keeping
        // physical emissive lens meshes and wheel dust/spark particle systems intact.
        private static bool IsStockPartLightFlareRenderer(Renderer ren, Transform partRoot)
        {
            if (ren == null || ren.GetType().Name == "ParticleSystemRenderer")
                return false;

            if (IsAnyWaterfallRenderer(ren))
                return false;

            Material[] mats = ren.sharedMaterials;
            if (mats == null || mats.Length == 0)
                return false;

            string objName = ren.gameObject.name ?? "";
            string relPath = GetRelativePath(ren.transform, partRoot);

            // Exclude wheel/structural meshes unless explicitly named as a flare/glow
            if (ContainsAny(objName, "dust", "smoke", "spark", "skid", "tire", "wheel", "strut", "piston", "collider", "flag", "decal") &&
                !ContainsAny(objName, "flare", "glow", "halo", "glare"))
            {
                return false;
            }

            bool isAdditiveParticleOrFlareShader = false;
            bool isTranslucentOrUnlitShader = false;
            bool hasEmissiveShader = false;
            bool hasFlareTextureName = false;

            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                if (m == null || m.shader == null) continue;

                string sName = m.shader.name ?? "";
                Texture mainTex = SafeGetMainTexture(m);
                string texName = (mainTex != null) ? (mainTex.name ?? "") : "";

                if (ContainsAny(texName, "smoke", "dust", "spark"))
                    continue;

                if (ContainsAny(texName, "flare", "glow", "halo", "glare", "fx_", "star", "corona", "light_fx"))
                    hasFlareTextureName = true;

                if (IsEmissiveMaterial(m))
                    hasEmissiveShader = true;

                if (ContainsAny(sName, "Additive", "Particle", "Flare"))
                {
                    isAdditiveParticleOrFlareShader = true;
                }
                else if (ContainsAny(sName, "Translucent", "Transparent", "Unlit"))
                {
                    isTranslucentOrUnlitShader = true;
                }
            }

            // Never strip opaque/emissive lens meshes
            if (hasEmissiveShader && !isAdditiveParticleOrFlareShader)
                return false;

            if (!isAdditiveParticleOrFlareShader && !isTranslucentOrUnlitShader)
                return false;

            bool hasFlareNameCue =
                hasFlareTextureName ||
                ContainsAny(relPath, "flare", "glow", "halo", "glare", "fx_", "sprite", "star", "corona", "bloom");

            // Additive / Particle / Flare shaders on non-engine light parts are stock light flare sprites
            if (isAdditiveParticleOrFlareShader)
            {
                bool isVolumetricBeamOnly =
                    ContainsAny(relPath, "volumetric", "shaft") && !hasFlareNameCue;
                return !isVolumetricBeamOnly;
            }

            // For Translucent / Transparent / Unlit shaders, require either explicit flare/glow/halo/fx naming
            // OR a non-emissive flat billboard/crossed-quad mesh (excluding glass domes/covers/windows)
            if (hasFlareNameCue)
                return true;

            if (ContainsAny(objName, "glass", "window", "cover", "dome", "lens", "housing", "door", "panel"))
                return false;

            if (ren is SpriteRenderer)
                return true;

            MeshFilter mf = ren.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                int vCount = mf.sharedMesh.vertexCount;
                Vector3 sz = mf.sharedMesh.bounds.size;
                float minExtent = Mathf.Min(sz.x, Mathf.Min(sz.y, sz.z));
                bool isFlatOrCrossedQuad = (vCount > 0 && vCount <= 24) && (minExtent < 0.02f || vCount <= 12);
                if (isFlatOrCrossedQuad)
                    return true;
            }

            return false;
        }

        private static bool IsEmissiveMaterial(Material m)
        {
            if (m == null || m.shader == null || !m.HasProperty(ID_EmissiveColor))
                return false;

            string sName = m.shader.name ?? "";
            return sName.IndexOf("Waterfall", StringComparison.OrdinalIgnoreCase) < 0 &&
                   (sName.IndexOf("Emissive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sName.IndexOf("TU/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    sName.IndexOf("Standard", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool HasEmissiveMaterial(Renderer ren)
        {
            if (ren == null) return false;
            Material[] mats = ren.sharedMaterials;
            if (mats == null) return false;

            for (int i = 0; i < mats.Length; i++)
            {
                if (IsEmissiveMaterial(mats[i]))
                    return true;
            }
            return false;
        }

        // ---------------------------------------------------------------------
        // 2. EVA KERBAL HELMET LIGHT REGISTRATION (HEADLAMP FLARES & LENSES ONLY)
        // ---------------------------------------------------------------------

        private void RegisterOrRefreshEVAPart(Part part, KerbalEVA eva, bool refreshExisting)
        {
            int id = part.GetInstanceID();
            EVAHelmetHook hook;
            bool isNew = !_evaHooks.TryGetValue(id, out hook);

            if (!isNew && !refreshExisting && hook.SpotLights.Count > 0 && hook.LampMaterials.Count > 0)
                return;

            if (isNew)
            {
                hook = new EVAHelmetHook
                {
                    Part = part,
                    KerbalEVA = eva
                };
                _evaHooks[id] = hook;
            }

            // Prune destroyed references
            for (int i = hook.SpotLights.Count - 1; i >= 0; i--)
            {
                if (hook.SpotLights[i] == null) hook.SpotLights.RemoveAt(i);
            }
            for (int i = hook.LampMaterials.Count - 1; i >= 0; i--)
            {
                if (hook.LampMaterials[i].Renderer == null)
                {
                    if (hook.LampMaterials[i].ClonedMat != null) Destroy(hook.LampMaterials[i].ClonedMat);
                    hook.LampMaterials.RemoveAt(i);
                }
            }

            // 1. Discover active/inactive Spot Light components on the EVA Kerbal
            Light[] evaLights = part.GetComponentsInChildren<Light>(true);
            bool foundSpot = false;
            for (int i = 0; i < evaLights.Length; i++)
            {
                Light l = evaLights[i];
                if (l == null || l.type != LightType.Spot) continue;
                foundSpot = true;
                if (!hook.SpotLights.Contains(l))
                    hook.SpotLights.Add(l);
            }

            if (!foundSpot && hook.SpotLights.Count == 0)
            {
                for (int i = 0; i < evaLights.Length; i++)
                {
                    Light l = evaLights[i];
                    if (l == null || l.type == LightType.Directional) continue;
                    string lPath = GetRelativePath(l.transform, part.transform);
                    if (ContainsAny(lPath, "head", "helmet", "lamp", "light", "flare") && !hook.SpotLights.Contains(l))
                        hook.SpotLights.Add(l);
                }
            }

            // Collect SpotLight transforms directly so we hook dedicated headlamp child meshes
            // without touching the helmet shell's decorative trim lights.
            List<Transform> spotRoots = new List<Transform>();
            for (int i = 0; i < hook.SpotLights.Count; i++)
            {
                Light l = hook.SpotLights[i];
                if (l != null && l.transform != part.transform && !spotRoots.Contains(l.transform))
                    spotRoots.Add(l.transform);
            }

            Shader hdrAdditiveShader = GetCachedHdrAdditiveShader();

            // 2. Scan dedicated headlamp flare/lens renderers
            Renderer[] allRens = part.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < allRens.Length; i++)
            {
                Renderer ren = allRens[i];
                if (ren == null || ren.GetType().Name == "ParticleSystemRenderer") continue;
                if (IsAnyWaterfallRenderer(ren)) continue;

                string relPath = GetRelativePath(ren.transform, part.transform);
                string objName = ren.gameObject.name ?? "";

                bool inSpotSubtree = IsUnderAnyTransform(ren.transform, spotRoots);
                bool isObjNamedLampOrFlare = ContainsAny(objName, "headlamp", "lamp", "light", "flare", "bulb");

                // Never hook the helmet shell, suit body, decorative Future Suit trim, visor, or jetpack/FX
                if (ContainsAny(objName, "helmet", "body", "suit", "visor", "glass", "neck", "collar", "head", "eye", "pupil", "teeth", "jetpack", "thruster", "rcs", "parachute", "flag", "decal") &&
                    !isObjNamedLampOrFlare)
                {
                    continue;
                }

                if (ContainsAny(relPath, "jetpack", "thruster", "rcs", "parachute", "flag", "decal", "backpack", "storage", "camera", "firefly") &&
                    !inSpotSubtree)
                {
                    continue;
                }

                if (!inSpotSubtree && !isObjNamedLampOrFlare)
                    continue;

                Material[] mats = ren.sharedMaterials;
                if (mats == null || mats.Length == 0) continue;
                bool isMulti = mats.Length > 1;

                for (int mIdx = 0; mIdx < mats.Length; mIdx++)
                {
                    Material m = mats[mIdx];
                    if (m == null || m.shader == null) continue;
                    if (ContainsEVALampMat(hook.LampMaterials, ren, mIdx)) continue;

                    string sName = m.shader.name ?? "";
                    bool isEmissiveSlot = IsEmissiveMaterial(m);
                    bool isSpriteSlot = !isEmissiveSlot &&
                                        ContainsAny(sName, "Additive", "Particle", "Flare", "Translucent", "Transparent", "Unlit");

                    if (isEmissiveSlot)
                    {
                        hook.LampMaterials.Add(new EVALampMatRef
                        {
                            Renderer = ren,
                            MaterialIndex = mIdx,
                            IsMultiMaterial = isMulti,
                            IsSpriteShader = false
                        });
                    }
                    else if (isSpriteSlot)
                    {
                        EVALampMatRef slot = new EVALampMatRef
                        {
                            Renderer = ren,
                            MaterialIndex = mIdx,
                            IsMultiMaterial = isMulti,
                            IsSpriteShader = true
                        };

                        // Stock EVA flareL1/L2/R1/R2 use 'Legacy Shaders/Particles/Alpha Blended Premultiply',
                        // which has NO _TintColor or _Color uniform. Upgrade a cloned material to
                        // 'Legacy Shaders/Particles/Additive' preserving _MainTex so HDR _TintColor works.
                        bool needsAdditiveUpgrade =
                            hdrAdditiveShader != null &&
                            (!m.HasProperty(ID_TintColor) ||
                             sName.IndexOf("Premultiply", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             sName.IndexOf("Alpha Blended", StringComparison.OrdinalIgnoreCase) >= 0);

                        if (needsAdditiveUpgrade)
                        {
                            Material clonedMat = new Material(hdrAdditiveShader)
                            {
                                name = (m.name ?? "EVAFlares") + "_PLF_HDR",
                                hideFlags = HideFlags.HideAndDontSave
                            };

                            Texture origTex = SafeGetMainTexture(m);
                            if (origTex != null)
                            {
                                clonedMat.SetTexture(ID_MainTex, origTex);
                                clonedMat.SetTextureScale(ID_MainTex, m.GetTextureScale(ID_MainTex));
                                clonedMat.SetTextureOffset(ID_MainTex, m.GetTextureOffset(ID_MainTex));
                            }

                            clonedMat.SetColor(ID_TintColor, new Color(0.5f, 0.5f, 0.5f, 0.5f));

                            Material[] origArr = (Material[])mats.Clone();
                            Material[] clonedArr = (Material[])mats.Clone();
                            clonedArr[mIdx] = clonedMat;

                            slot.UsesClonedAdditiveMat = true;
                            slot.OrigSharedMats = origArr;
                            slot.ClonedSharedMats = clonedArr;
                            slot.ClonedMat = clonedMat;
                        }

                        hook.LampMaterials.Add(slot);
                    }
                }
            }
        }

        private static void RestoreEVASlot(EVALampMatRef slot)
        {
            if (slot == null || slot.Renderer == null || !slot.WasApplied)
                return;

            if (slot.UsesClonedAdditiveMat)
            {
                if (slot.OrigSharedMats != null && slot.UsingClonedMat)
                {
                    slot.Renderer.sharedMaterials = slot.OrigSharedMats;
                    slot.UsingClonedMat = false;
                }
            }
            else
            {
                if (slot.IsMultiMaterial)
                    slot.Renderer.SetPropertyBlock(null, slot.MaterialIndex);
                else
                    slot.Renderer.SetPropertyBlock(null);
            }

            slot.WasApplied = false;
        }

        private static void RestoreAndDestroyEVAMaterials(EVAHelmetHook hook)
        {
            if (hook == null) return;
            for (int i = 0; i < hook.LampMaterials.Count; i++)
            {
                EVALampMatRef slot = hook.LampMaterials[i];
                RestoreEVASlot(slot);
                if (slot.ClonedMat != null)
                {
                    Destroy(slot.ClonedMat);
                    slot.ClonedMat = null;
                }
            }
            hook.LampMaterials.Clear();
        }

        // ---------------------------------------------------------------------
        // 3. PERCEPTUAL HDR COLOR CONDITIONING (ACES HUE-SHIFT PROTECTION)
        // ---------------------------------------------------------------------

        private static Color ComputeConditionedHDRColor(Color liveColor, float liveFactor, float hdrBoost)
        {
            float r = Mathf.Max(0.0f, liveColor.r);
            float g = Mathf.Max(0.0f, liveColor.g);
            float b = Mathf.Max(0.0f, liveColor.b);
            float maxC = Mathf.Max(r, Mathf.Max(g, b));

            if (maxC <= 0.0005f || liveFactor <= 0.0005f || hdrBoost <= 0.0005f)
                return Color.black;

            // Normalized chromaticity and saturation [0..1]
            float nr = r / maxC;
            float ng = g / maxC;
            float nb = b / maxC;
            float minC = Mathf.Min(nr, Mathf.Min(ng, nb));
            float sat = Mathf.Clamp01(1.0f - minC);

            // Rec.709 perceptual luminance of the normalized hue
            float luma = 0.2126f * nr + 0.7152f * ng + 0.0722f * nb;

            // 1. Keep gain nearly linear so saturated lights reliably cross the flare threshold
            float rawGain = liveFactor * maxC * hdrBoost;
            float satExponent = Mathf.Lerp(1.0f, 0.95f, sat);
            float shapedGain = (rawGain > 1.0f) ? Mathf.Pow(rawGain, satExponent) : rawGain;

            // 2. Perceptual Rec.709 luminance compensation for saturated primaries
            float targetLumaScale = 0.50f + 0.62f * luma;
            float lumaBalance = 1.0f / Mathf.Lerp(1.0f, targetLumaScale, sat * 0.90f);
            float finalGain = shapedGain * lumaBalance;

            // 3. Smooth white-hot core floor at high HDR gains to avoid ACES hue clipping
            float excess = Mathf.Max(0.0f, finalGain - 1.0f);
            float whiteFloor = (excess / (excess + 4.5f)) * 0.24f * sat;

            float cr = Mathf.Lerp(nr, 1.0f, whiteFloor);
            float cg = Mathf.Lerp(ng, 1.0f, whiteFloor);
            float cb = Mathf.Lerp(nb, 1.0f, whiteFloor);

            return new Color(cr * finalGain, cg * finalGain, cb * finalGain, 1.0f);
        }

        // ---------------------------------------------------------------------
        // 4. PER-FRAME LATEUPDATE APPLICATION (PAW SYNC + FLARE STRIP + EVA)
        // ---------------------------------------------------------------------

        private void ApplyLightPartOverrides()
        {
            bool boostEnabled = _controller.OverhaulVesselLights;
            bool stripWF = _controller.StripWaterfallLightFlares;
            bool stripStock = _controller.StripStockPartLightFlares;
            float hdrBoost = _controller.PartLightHDRBoost;

            foreach (var kv in _lightHooks)
            {
                LightPartHook h = kv.Value;
                if (h.Part == null || h.ModuleLight == null) continue;

                // A. Waterfall baked flare suppression on light parts & landing gear
                for (int i = 0; i < h.WaterfallFlares.Count; i++)
                {
                    WaterfallFlareRef wf = h.WaterfallFlares[i];
                    if (wf.Renderer == null) continue;

                    if (stripWF)
                    {
                        if (wf.Renderer.enabled)
                            wf.Renderer.enabled = false;

                        // Also zero Waterfall shader brightness via MPB in case Waterfall re-enables the renderer
                        wf.Renderer.GetPropertyBlock(_sharedMPB);
                        _sharedMPB.SetFloat(ID_Brightness, 0.0f);
                        _sharedMPB.SetColor(ID_TintColor, Color.clear);
                        _sharedMPB.SetColor(ID_StartTint, Color.clear);
                        _sharedMPB.SetColor(ID_EndTint, Color.clear);
                        _sharedMPB.SetColor(ID_Color, Color.clear);
                        wf.Renderer.SetPropertyBlock(_sharedMPB);
                        wf.WasSuppressed = true;
                    }
                    else if (wf.WasSuppressed)
                    {
                        wf.Renderer.SetPropertyBlock(null);
                        wf.Renderer.enabled = wf.OrigEnabled;
                        wf.WasSuppressed = false;
                    }
                }

                // B. Stock Unity Light.flare, LensFlare & built-in flare sprite/billboard mesh suppression
                for (int i = 0; i < h.StockFlares.Count; i++)
                {
                    StockLightFlareRef sf = h.StockFlares[i];
                    if (stripStock)
                    {
                        if (sf.LightComp != null && sf.LightComp.flare != null)
                            sf.LightComp.flare = null;

                        if (sf.LensFlareComp != null && sf.LensFlareComp.enabled)
                            sf.LensFlareComp.enabled = false;

                        if (sf.FlareRenderer != null)
                        {
                            if (sf.FlareRenderer.enabled)
                                sf.FlareRenderer.enabled = false;

                            // Belt-and-suspenders MPB clear in case ModuleLight/wheel animation re-enables it
                            sf.FlareRenderer.GetPropertyBlock(_sharedMPB);
                            _sharedMPB.SetColor(ID_TintColor, Color.clear);
                            _sharedMPB.SetColor(ID_Color, Color.clear);
                            _sharedMPB.SetColor(ID_EmissiveColor, Color.clear);
                            sf.FlareRenderer.SetPropertyBlock(_sharedMPB);
                        }

                        sf.WasSuppressed = true;
                    }
                    else if (sf.WasSuppressed)
                    {
                        if (sf.LightComp != null)
                            sf.LightComp.flare = sf.OrigFlare;
                        if (sf.LensFlareComp != null)
                            sf.LensFlareComp.enabled = sf.OrigLensFlareEnabled;
                        if (sf.FlareRenderer != null)
                        {
                            sf.FlareRenderer.SetPropertyBlock(null);
                            sf.FlareRenderer.enabled = sf.OrigRendererEnabled;
                        }
                        sf.WasSuppressed = false;
                    }
                }

                // C. Physical lens _EmissiveColor HDR boost synced live to player PAW sliders & blink/dim state
                if (!boostEnabled)
                {
                    if (h.WasEmissiveApplied)
                    {
                        RestoreLightPartEmissives(h);
                        h.WasEmissiveApplied = false;
                    }
                    continue;
                }

                Color liveColor;
                float liveFactor;
                EvaluateLiveModuleLightState(h, out liveColor, out liveFactor);

                if (liveFactor > 0.005f && liveColor.maxColorComponent > 0.005f)
                {
                    Color hdrCol = ComputeConditionedHDRColor(liveColor, liveFactor, hdrBoost);

                    for (int i = 0; i < h.LensRenderers.Count; i++)
                    {
                        Renderer ren = h.LensRenderers[i];
                        if (ren == null) continue;
                        ren.GetPropertyBlock(_sharedMPB);
                        _sharedMPB.SetColor(ID_EmissiveColor, hdrCol);
                        ren.SetPropertyBlock(_sharedMPB);
                    }
                    h.WasEmissiveApplied = true;
                }
                else if (h.WasEmissiveApplied)
                {
                    RestoreLightPartEmissives(h);
                    h.WasEmissiveApplied = false;
                }
            }
        }

        private void EvaluateLiveModuleLightState(LightPartHook h, out Color liveColor, out float liveFactor)
        {
            ModuleLight ml = h.ModuleLight;

            // Default color from the player's PAW R/G/B sliders
            liveColor = new Color(
                Mathf.Clamp01(ml.lightR),
                Mathf.Clamp01(ml.lightG),
                Mathf.Clamp01(ml.lightB),
                1.0f);
            liveFactor = 0.0f;

            // Check live Unity Light components first (automatically captures brighten/dim ramp, blinking,
            // EC loss, landing gear retraction, and any modded brightness slider)
            bool anyActiveLight = false;
            float bestRatio = 0.0f;
            Color bestLightColor = liveColor;

            for (int i = 0; i < h.Lights.Count; i++)
            {
                Light l = h.Lights[i];
                if (l == null) continue;

                if (l.enabled && l.gameObject.activeInHierarchy && l.intensity > 0.001f)
                {
                    anyActiveLight = true;
                    float refInt = (i < h.RefIntensities.Count && h.RefIntensities[i] > 0.05f) ? h.RefIntensities[i] : 1.0f;
                    float ratio = Mathf.Clamp(l.intensity / refInt, 0.0f, 5.0f);
                    if (ratio > bestRatio)
                    {
                        bestRatio = ratio;
                        bestLightColor = l.color;
                    }
                }
            }

            if (anyActiveLight)
            {
                liveColor = bestLightColor;
                liveFactor = bestRatio;
                return;
            }

            // Fallback for Cast Light = Off (nav lights / strip lights / dome lights with no active Light beam)
            if (!ml.isOn)
            {
                liveFactor = 0.0f;
                return;
            }

            bool isBlinking = (_fiML_IsBlinking != null && (bool)_fiML_IsBlinking.GetValue(ml));
            if (isBlinking && _fiML_BlinkState != null)
            {
                bool blinkOn = (bool)_fiML_BlinkState.GetValue(ml);
                if (!blinkOn)
                {
                    liveFactor = 0.0f;
                    return;
                }
            }

            bool castLightEnabled = (_fiML_CastLight == null) || (bool)_fiML_CastLight.GetValue(ml);
            if (!castLightEnabled || h.Lights.Count == 0)
            {
                liveFactor = 1.0f;
            }
            else
            {
                liveFactor = 0.0f;
            }
        }

        private void RestoreLightPartEmissives(LightPartHook h)
        {
            // Clear our MaterialPropertyBlock override completely so stock ModuleLight's
            // native Material _EmissiveColor (stock brightness/color/blink) shows through.
            for (int i = 0; i < h.LensRenderers.Count; i++)
            {
                Renderer ren = h.LensRenderers[i];
                if (ren == null) continue;
                if (ren.HasPropertyBlock())
                    ren.SetPropertyBlock(null);
            }
        }

        private void ApplyEVAHelmetOverrides()
        {
            bool boostEva = _controller.BoostEVAHelmetLights;
            float evaGain = _controller.EVAHelmetHDRBoost;

            foreach (var kv in _evaHooks)
            {
                EVAHelmetHook h = kv.Value;
                if (h.Part == null || h.KerbalEVA == null) continue;

                bool lampActive = false;
                Color lampColor = new Color(1.00f, 0.96f, 0.90f, 1.0f);

                if (boostEva)
                {
                    for (int i = 0; i < h.SpotLights.Count; i++)
                    {
                        Light l = h.SpotLights[i];
                        if (l != null && l.enabled && l.gameObject.activeInHierarchy && l.intensity > 0.01f)
                        {
                            lampActive = true;
                            if (l.color.maxColorComponent > 0.05f)
                                lampColor = l.color;
                            break;
                        }
                    }
                }

                for (int i = 0; i < h.LampMaterials.Count; i++)
                {
                    EVALampMatRef slot = h.LampMaterials[i];
                    if (slot.Renderer == null) continue;

                    if (lampActive)
                    {
                        Color hdrCol = ComputeConditionedHDRColor(lampColor, 1.0f, evaGain);

                        if (slot.UsesClonedAdditiveMat && slot.ClonedMat != null && slot.ClonedSharedMats != null)
                        {
                            if (!slot.UsingClonedMat)
                            {
                                slot.Renderer.sharedMaterials = slot.ClonedSharedMats;
                                slot.UsingClonedMat = true;
                            }

                            if (slot.Renderer.HasPropertyBlock())
                            {
                                if (slot.IsMultiMaterial)
                                    slot.Renderer.SetPropertyBlock(null, slot.MaterialIndex);
                                else
                                    slot.Renderer.SetPropertyBlock(null);
                            }

                            // Legacy Shaders/Particles/Additive evaluates: 2.0 * i.color * _TintColor * tex
                            // Passing 0.5f alpha keeps the radial falloff exact while RGB drives full HDR
                            Color additiveTint = new Color(
                                hdrCol.r * 0.5f,
                                hdrCol.g * 0.5f,
                                hdrCol.b * 0.5f,
                                0.5f);
                            slot.ClonedMat.SetColor(ID_TintColor, additiveTint);
                            slot.WasApplied = true;
                        }
                        else
                        {
                            if (slot.IsMultiMaterial)
                                slot.Renderer.GetPropertyBlock(_sharedMPB, slot.MaterialIndex);
                            else
                                slot.Renderer.GetPropertyBlock(_sharedMPB);

                            if (!slot.IsSpriteShader)
                            {
                                _sharedMPB.SetColor(ID_EmissiveColor, hdrCol);
                            }
                            else
                            {
                                _sharedMPB.SetColor(ID_TintColor, new Color(hdrCol.r * 0.5f, hdrCol.g * 0.5f, hdrCol.b * 0.5f, 0.5f));
                                _sharedMPB.SetColor(ID_Color, hdrCol);
                            }

                            if (slot.IsMultiMaterial)
                                slot.Renderer.SetPropertyBlock(_sharedMPB, slot.MaterialIndex);
                            else
                                slot.Renderer.SetPropertyBlock(_sharedMPB);

                            slot.WasApplied = true;
                        }
                    }
                    else if (slot.WasApplied)
                    {
                        RestoreEVASlot(slot);
                    }
                }
            }
        }

        private void RecountStats()
        {
            int wf = 0;
            int sf = 0;
            foreach (var kv in _lightHooks)
            {
                wf += kv.Value.WaterfallFlares.Count;
                sf += kv.Value.StockFlares.Count;
            }
            HookedWaterfallFlareCount = wf;
            HookedStockFlareCount = sf;
        }

        public void LogDiagnostics()
        {
            Debug.Log("[ProceduralLensFlares] === v" + ProceduralLensFlareController.ModVersion + " Vessel Light Hook Summary ===");
            Debug.Log(string.Format(
                "[ProceduralLensFlares] Hooked LightParts={0} | WaterfallFlares={1} | StockFlares={2} | EVAKerbals={3}",
                _lightHooks.Count, HookedWaterfallFlareCount, HookedStockFlareCount, _evaHooks.Count));

            foreach (var kv in _lightHooks)
            {
                LightPartHook h = kv.Value;
                if (h.Part == null || h.ModuleLight == null) continue;

                Color liveCol;
                float liveFac;
                EvaluateLiveModuleLightState(h, out liveCol, out liveFac);
                Color condHDR = ComputeConditionedHDRColor(liveCol, liveFac, _controller.PartLightHDRBoost);

                Debug.Log(string.Format(
                    "[ProceduralLensFlares]   Part '{0}' isOn={1} PAW=({2:F2},{3:F2},{4:F2}) LiveFac={5:F2} CondHDR=({6:F2},{7:F2},{8:F2}) | Lights={9} Lenses={10} WF={11} Stock={12}",
                    h.Part.name, h.ModuleLight.isOn,
                    h.ModuleLight.lightR, h.ModuleLight.lightG, h.ModuleLight.lightB,
                    liveFac, condHDR.r, condHDR.g, condHDR.b,
                    h.Lights.Count, h.LensRenderers.Count, h.WaterfallFlares.Count, h.StockFlares.Count));
            }

            foreach (var kv in _evaHooks)
            {
                EVAHelmetHook h = kv.Value;
                if (h.Part == null || h.KerbalEVA == null) continue;

                int activeSpots = 0;
                for (int i = 0; i < h.SpotLights.Count; i++)
                {
                    Light l = h.SpotLights[i];
                    if (l != null && l.enabled && l.gameObject.activeInHierarchy && l.intensity > 0.01f)
                        activeSpots++;
                }

                int appliedMats = 0;
                for (int i = 0; i < h.LampMaterials.Count; i++)
                {
                    if (h.LampMaterials[i].WasApplied)
                        appliedMats++;
                }

                Debug.Log(string.Format(
                    "[ProceduralLensFlares]   EVA '{0}' ActiveSpots={1}/{2} | AppliedLampMats={3}/{4}",
                    h.Part.name, activeSpots, h.SpotLights.Count, appliedMats, h.LampMaterials.Count));
            }
        }

        private static Texture SafeGetMainTexture(Material m)
        {
            if (m != null && m.HasProperty(ID_MainTex))
                return m.mainTexture;
            return null;
        }

        private static bool IsUnderAnyTransform(Transform tr, List<Transform> roots)
        {
            if (tr == null || roots == null || roots.Count == 0)
                return false;

            Transform cur = tr;
            while (cur != null)
            {
                for (int i = 0; i < roots.Count; i++)
                {
                    if (cur == roots[i])
                        return true;
                }
                cur = cur.parent;
            }
            return false;
        }

        private static bool ContainsWaterfallRenderer(List<WaterfallFlareRef> list, Renderer ren)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Renderer == ren) return true;
            }
            return false;
        }

        private static bool ContainsStockLightFlare(List<StockLightFlareRef> list, Light l)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].LightComp == l) return true;
            }
            return false;
        }

        private static bool ContainsStockLensFlare(List<StockLightFlareRef> list, LensFlare lf)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].LensFlareComp == lf) return true;
            }
            return false;
        }

        private static bool ContainsStockFlareRenderer(List<StockLightFlareRef> list, Renderer ren)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].FlareRenderer == ren) return true;
            }
            return false;
        }

        private static bool ContainsEVALampMat(List<EVALampMatRef> list, Renderer ren, int matIndex)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Renderer == ren && list[i].MaterialIndex == matIndex)
                    return true;
            }
            return false;
        }

        private static string GetRelativePath(Transform tr, Transform root)
        {
            if (tr == null) return "";
            string path = tr.name;
            Transform cur = tr.parent;
            int guard = 0;
            while (cur != null && cur != root && guard < 8)
            {
                path = cur.name + "/" + path;
                cur = cur.parent;
                guard++;
            }
            return path;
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

        private void OnDestroy()
        {
            GameEvents.onFlightReady.Remove(OnSceneEvent);
            GameEvents.onVesselCreate.Remove(OnVesselEvent);
            GameEvents.onVesselLoaded.Remove(OnVesselEvent);
            GameEvents.onVesselWasModified.Remove(OnVesselEvent);
            GameEvents.onVesselChange.Remove(OnVesselEvent);
            GameEvents.onVesselGoOffRails.Remove(OnVesselEvent);
            GameEvents.onVesselDestroy.Remove(OnVesselEvent);
            GameEvents.onCrewOnEva.Remove(OnCrewEvaEvent);
            GameEvents.onPartDie.Remove(OnPartDie);

            foreach (var kv in _lightHooks)
            {
                LightPartHook h = kv.Value;
                if (h.WasEmissiveApplied)
                    RestoreLightPartEmissives(h);

                for (int i = 0; i < h.WaterfallFlares.Count; i++)
                {
                    WaterfallFlareRef wf = h.WaterfallFlares[i];
                    if (wf.Renderer != null && wf.WasSuppressed)
                    {
                        wf.Renderer.SetPropertyBlock(null);
                        wf.Renderer.enabled = wf.OrigEnabled;
                    }
                }

                for (int i = 0; i < h.StockFlares.Count; i++)
                {
                    StockLightFlareRef sf = h.StockFlares[i];
                    if (sf.WasSuppressed)
                    {
                        if (sf.LightComp != null) sf.LightComp.flare = sf.OrigFlare;
                        if (sf.LensFlareComp != null) sf.LensFlareComp.enabled = sf.OrigLensFlareEnabled;
                        if (sf.FlareRenderer != null)
                        {
                            sf.FlareRenderer.SetPropertyBlock(null);
                            sf.FlareRenderer.enabled = sf.OrigRendererEnabled;
                        }
                    }
                }
            }
            _lightHooks.Clear();

            foreach (var kv in _evaHooks)
            {
                RestoreAndDestroyEVAMaterials(kv.Value);
            }
            _evaHooks.Clear();
        }
    }
}