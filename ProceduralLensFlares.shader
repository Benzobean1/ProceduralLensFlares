Shader "Hidden/ProceduralLensFlares"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    sampler2D _MainTex;
    float4 _MainTex_TexelSize;

    sampler2D _AdaptedExposureTex;
    sampler2D _StreakRightTex;
    sampler2D _StreakLeftTex;
    sampler2D _GhostTex;
    sampler2D _TileColTex;
    sampler2D _TileUVTex;
    sampler2D _PeakColTex;
    sampler2D _PeakUVTex;

    // Pass 16: Additive HDR Sunflare Textures & Depth
    sampler2D _SunCoreTex;
    sampler2D _SunSpikesTex;
    sampler2D _SunExtinctionTex;
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

    float4 _CameraTexelSize;
    float4 _QuarterTexelSize;

    // Pass 16: Additive HDR Sunflare Uniforms
    // _SunCorePosScale: xy = viewport pos (0..1), z = core UV scale, w = core horiz aspect scale
    // _SunSpikesParams: x = spikes UV scale, y = spikes horiz aspect scale, z = spikes intensity, w = depth check (0 or 1)
    // _SunCoreColor:    rgb = core intensity * fade * tint, a = active flag (> 0.5)
    float4 _SunCorePosScale;
    float4 _SunSpikesParams;
    float4 _SunCoreColor;

    // Eye Adaptation & HDR Threshold
    float _DeltaTime;
    float _Threshold;
    float _SoftKnee;
    float _MaxLuminance;
    float _AutoAdaptStrength;
    float _AdaptResponse;
    float _AdaptSpeedUp;
    float _AdaptSpeedDown;
    float _MinAutoThreshold;
    float _MaxAutoThreshold;
    float _ReferenceLuminance;
    float _SpaceCoverageFloor;

    // Anamorphic Streaks (custom tint & arbitrary rotation axis)
    float _StreakDecay;
    float _StreakSpread;
    float _StreakChromatic;
    float _StreakStride;
    float _StreakDirection;
    float _StreakIntensity;
    float4 _StreakTint;
    float2 _StreakAxis; // (cos(angle), sin(angle))

    // Analytical SDF Ghosts & Optical Halo
    float _GhostIntensity;
    float _GhostDispersal;
    float _ChromaticDistortion;
    float _GhostThresholdBoost;
    float _GhostSize;
    float _GhostAspect;
    float _GhostBlades;
    float _GhostRing;
    float _GhostCrispness;
    float _HaloIntensity;
    float _HaloRadius;

    // Master Output
    float _Intensity;

    static const float3 LUMA_WEIGHTS = float3(0.2126, 0.7152, 0.0722);

    inline float3 SanitizeHDR(float3 c, float maxVal)
    {
        if (any(!(c == c)) || any(isinf(c)))
            return float3(0.0, 0.0, 0.0);

        return clamp(c, 0.0, maxVal);
    }

    inline float GetEffectiveThreshold()
    {
        float4 adapt = tex2Dlod(_AdaptedExposureTex, float4(0.5, 0.5, 0.0, 0.0));
        return (adapt.a > 0.5) ? adapt.g : _Threshold;
    }

    inline float3 ApplySoftThreshold(float3 col, float threshold, float softKnee)
    {
        float lum = dot(col, LUMA_WEIGHTS);
        float knee = max(threshold * softKnee, 0.0001);
        float soft = lum - threshold + knee;
        soft = clamp(soft, 0.0, 2.0 * knee);
        soft = (soft * soft) / (4.0 * knee + 0.00001);
        float contribution = max(soft, lum - threshold) / max(lum, 0.0001);
        return col * contribution;
    }

    inline float3 ApplyGhostGate(float3 col)
    {
        if (_GhostThresholdBoost <= 0.0001)
            return col;

        float lum = dot(col, LUMA_WEIGHTS);
        float knee = max(_GhostThresholdBoost * 0.35, 0.15);
        float soft = lum - _GhostThresholdBoost + knee;
        soft = clamp(soft, 0.0, 2.0 * knee);
        soft = (soft * soft) / (4.0 * knee + 0.00001);
        float contribution = max(soft, lum - _GhostThresholdBoost) / max(lum, 0.0001);
        return col * contribution;
    }

    // =========================================================================
    // PASS 0..2: SPACE-AWARE GPU METERING & TEMPORAL EYE ADAPTATION
    // =========================================================================

    // Pass 0: CameraTarget -> 64x64 non-black coverage + linear ambient metering
    float4 frag_luma_init(v2f_img i) : SV_Target
    {
        float3 col = SanitizeHDR(tex2D(_MainTex, i.uv).rgb, _MaxLuminance);
        float lum = dot(col, LUMA_WEIGHTS);

        float2 d = i.uv - float2(0.5, 0.5);
        float spatialW = lerp(1.0, 0.45, saturate(dot(d, d) * 2.5));

        float litMask = smoothstep(0.02, 0.08, lum);
        float meterLum = clamp(lum, 0.005, 4.0);
        float logLum = log2(meterLum);

        float litW = spatialW * litMask;
        float clampedLinear = clamp(lum, 0.0, 6.0) * spatialW;

        return float4(logLum * litW, litW, spatialW, clampedLinear);
    }

    // Pass 1: 4x4 bilinear reduction across all 4 metering channels (64->16->4->1)
    float4 frag_luma_down(v2f_img i) : SV_Target
    {
        float2 o = _MainTex_TexelSize.xy;
        float4 s0 = tex2D(_MainTex, i.uv + float2(-o.x, -o.y));
        float4 s1 = tex2D(_MainTex, i.uv + float2( o.x, -o.y));
        float4 s2 = tex2D(_MainTex, i.uv + float2(-o.x,  o.y));
        float4 s3 = tex2D(_MainTex, i.uv + float2( o.x,  o.y));
        return (s0 + s1 + s2 + s3) * 0.25;
    }

    // Pass 2: Space-Aware Temporal Eye Adaptation
    // Output 1x1 ARGBFloat: R = adaptedLum, G = effThresh, B = litFraction, A = 1.0
    float4 frag_adapt_exposure(v2f_img i) : SV_Target
    {
        float4 cur = tex2D(_MainTex, float2(0.5, 0.5));
        float totalW = max(cur.b, 0.0001);
        float litW = cur.g;
        float litFraction = saturate(litW / totalW);

        float nonBlackLum = (litW > 0.0001) ? exp2(cur.r / litW) : 0.01;
        float linearLum = cur.a / totalW;

        float coverage = smoothstep(_SpaceCoverageFloor, _SpaceCoverageFloor + 0.11, litFraction);
        float targetLum = clamp(max(linearLum, nonBlackLum * coverage), 0.01, 16.0);

        float4 prev = tex2D(_AdaptedExposureTex, float2(0.5, 0.5));
        float prevLum = prev.r;

        float adaptedLum;
        if (prev.a < 0.5 || !(prevLum == prevLum))
        {
            adaptedLum = targetLum;
        }
        else
        {
            float speed = (targetLum > prevLum) ? _AdaptSpeedUp : _AdaptSpeedDown;
            float factor = 1.0 - exp(-_DeltaTime * max(speed, 0.05));
            adaptedLum = lerp(prevLum, targetLum, saturate(factor));
        }

        float ratio = pow(max(adaptedLum, 0.005) / max(_ReferenceLuminance, 0.05), _AdaptResponse);
        float adaptedThresh = _Threshold * lerp(1.0, ratio, _AutoAdaptStrength);
        float effThresh = clamp(adaptedThresh, _MinAutoThreshold, _MaxAutoThreshold);

        return float4(adaptedLum, effThresh, litFraction, 1.0);
    }

    // =========================================================================
    // PASS 3..4: FLARE THRESHOLD & ROTATABLE RADIX-4 ANAMORPHIC STREAKS
    // =========================================================================

    // Pass 3: 4-tap energy-preserving downsample + eye-adapted HDR threshold
    float4 frag_flare_threshold(v2f_img i) : SV_Target
    {
        float2 d = _CameraTexelSize.xy * 0.5;
        float3 c0 = SanitizeHDR(tex2D(_MainTex, i.uv + float2(-d.x, -d.y)).rgb, _MaxLuminance);
        float3 c1 = SanitizeHDR(tex2D(_MainTex, i.uv + float2( d.x, -d.y)).rgb, _MaxLuminance);
        float3 c2 = SanitizeHDR(tex2D(_MainTex, i.uv + float2(-d.x,  d.y)).rgb, _MaxLuminance);
        float3 c3 = SanitizeHDR(tex2D(_MainTex, i.uv + float2( d.x,  d.y)).rgb, _MaxLuminance);

        float3 col = (c0 + c1 + c2 + c3) * 0.25;
        float effThresh = GetEffectiveThreshold();
        return float4(ApplySoftThreshold(col, effThresh, _SoftKnee), 1.0);
    }

    // Pass 4: 4-tap radix-4 directional exponential streak along arbitrary _StreakAxis
    float4 frag_streak(v2f_img i) : SV_Target
    {
        float3 sum = float3(0.0, 0.0, 0.0);
        float3 weightSum = float3(0.0, 0.0, 0.0);

        float decay = clamp(_StreakDecay, 0.5, 0.995);
        float3 baseDecay = float3(
            pow(decay, 1.0 + _StreakChromatic * 0.35),
            decay,
            pow(decay, max(0.05, 1.0 - _StreakChromatic * 0.35))
        );

        float2 stepVec = _StreakAxis * _QuarterTexelSize.xy * (_StreakStride * _StreakDirection * _StreakSpread);

        [unroll]
        for (int k = 0; k < 4; k++)
        {
            float dist = (float)k * _StreakStride;
            float3 w = pow(baseDecay, dist);
            float2 uv = i.uv + stepVec * (float)k;

            float inBounds = step(0.0, uv.x) * step(uv.x, 1.0) *
                             step(0.0, uv.y) * step(uv.y, 1.0);
            float3 s = tex2D(_MainTex, saturate(uv)).rgb * inBounds;

            sum += s * w;
            weightSum += w;
        }

        return float4(sum / max(weightSum, 0.0001), 1.0);
    }

    // =========================================================================
    // PASS 5..12: ANTI-POPPING MIP-PYRAMID PEAK DETECTION + ANALYTICAL SDF GHOSTS
    // =========================================================================

    static const float2 TILE_GRID = float2(6.0, 4.0);

    // Pass 5: 100%-coverage 4-tap soft-knee ghost gate (Half-Res -> Quarter-Res)
    float4 frag_ghost_prefilter(v2f_img i) : SV_Target
    {
        if (_GhostIntensity <= 0.0001 && _HaloIntensity <= 0.0001)
            return float4(0.0, 0.0, 0.0, 1.0);

        float2 d = _MainTex_TexelSize.xy * 0.5;
        float3 c0 = ApplyGhostGate(tex2D(_MainTex, saturate(i.uv + float2(-d.x, -d.y))).rgb);
        float3 c1 = ApplyGhostGate(tex2D(_MainTex, saturate(i.uv + float2( d.x, -d.y))).rgb);
        float3 c2 = ApplyGhostGate(tex2D(_MainTex, saturate(i.uv + float2(-d.x,  d.y))).rgb);
        float3 c3 = ApplyGhostGate(tex2D(_MainTex, saturate(i.uv + float2( d.x,  d.y))).rgb);

        return float4((c0 + c1 + c2 + c3) * 0.25, 1.0);
    }

    // Pass 6: 5-tap tent downsample for anti-popping ghost pyramid
    float4 frag_kawase_down(v2f_img i) : SV_Target
    {
        float2 hp = _MainTex_TexelSize.xy * 0.5;
        float3 sum = tex2D(_MainTex, i.uv).rgb * 4.0;
        sum += tex2D(_MainTex, saturate(i.uv + float2(-hp.x, -hp.y))).rgb;
        sum += tex2D(_MainTex, saturate(i.uv + float2( hp.x, -hp.y))).rgb;
        sum += tex2D(_MainTex, saturate(i.uv + float2(-hp.x,  hp.y))).rgb;
        sum += tex2D(_MainTex, saturate(i.uv + float2( hp.x,  hp.y))).rgb;
        return float4(sum * 0.125, 1.0);
    }

    // Pass 7: Resolution-independent area-conserving downsample (1/32-Res -> 48x32)
    float4 frag_ghost_grid(v2f_img i) : SV_Target
    {
        if (_GhostIntensity <= 0.0001 && _HaloIntensity <= 0.0001)
            return float4(0.0, 0.0, 0.0, 1.0);

        float2 d = max(_MainTex_TexelSize.xy * 0.5, float2(0.25 / 48.0, 0.25 / 32.0));
        float3 c0 = tex2D(_MainTex, saturate(i.uv + float2(-d.x, -d.y))).rgb;
        float3 c1 = tex2D(_MainTex, saturate(i.uv + float2( d.x, -d.y))).rgb;
        float3 c2 = tex2D(_MainTex, saturate(i.uv + float2(-d.x,  d.y))).rgb;
        float3 c3 = tex2D(_MainTex, saturate(i.uv + float2( d.x,  d.y))).rgb;

        return float4((c0 + c1 + c2 + c3) * 0.25, 1.0);
    }

    // Pass 8: Exact 8x8 tile integration of 48x32 ghost pyramid -> peak color (6x4 ARGBFloat)
    float4 frag_tile_peak_col(v2f_img i) : SV_Target
    {
        if (_GhostIntensity <= 0.0001 && _HaloIntensity <= 0.0001)
            return float4(0.0, 0.0, 0.0, 0.0);

        float2 tileIdx = floor(i.uv * TILE_GRID);
        float2 tileMin = tileIdx / TILE_GRID;
        float2 tileSize = 1.0 / TILE_GRID;

        float3 sumCol = float3(0.0, 0.0, 0.0);
        float sumW = 0.0;

        for (int iy = 0; iy < 8; iy++)
        {
            for (int ix = 0; ix < 8; ix++)
            {
                float2 uv = tileMin + ((float2(ix, iy) + 0.5) / 8.0) * tileSize;
                float3 c = tex2Dlod(_MainTex, float4(uv, 0.0, 0.0)).rgb;
                float lum = dot(c, LUMA_WEIGHTS);
                if (lum > 0.00001)
                {
                    sumCol += c;
                    sumW += lum;
                }
            }
        }

        return float4(sumCol / 8.0, sumW / 8.0);
    }

    // Pass 9: Exact 8x8 tile luminance-weighted centroid UV (6x4 ARGBFloat)
    float4 frag_tile_peak_uv(v2f_img i) : SV_Target
    {
        if (_GhostIntensity <= 0.0001 && _HaloIntensity <= 0.0001)
            return float4(0.5, 0.5, 0.0, 0.0);

        float2 tileIdx = floor(i.uv * TILE_GRID);
        float2 tileMin = tileIdx / TILE_GRID;
        float2 tileSize = 1.0 / TILE_GRID;

        float2 sumUV = float2(0.0, 0.0);
        float sumW = 0.0;

        for (int iy = 0; iy < 8; iy++)
        {
            for (int ix = 0; ix < 8; ix++)
            {
                float2 uv = tileMin + ((float2(ix, iy) + 0.5) / 8.0) * tileSize;
                float3 c = tex2Dlod(_MainTex, float4(uv, 0.0, 0.0)).rgb;
                float lum = dot(c, LUMA_WEIGHTS);
                if (lum > 0.00001)
                {
                    sumUV += uv * lum;
                    sumW += lum;
                }
            }
        }

        float2 centroidUV = (sumW > 0.00001) ? (sumUV / sumW) : (tileMin + tileSize * 0.5);
        return float4(centroidUV.x, centroidUV.y, sumW / 8.0, 1.0);
    }

    // Shared deterministic 3x3 seam-merger
    void ComputeMergedPeak(float2 uv, out float4 outCol, out float4 outUV)
    {
        outCol = float4(0.0, 0.0, 0.0, 0.0);
        outUV = float4(0.5, 0.5, 0.0, 0.0);

        int2 me = int2(floor(uv * TILE_GRID));
        int myId = me.y * 6 + me.x;
        float2 mySampleUV = (float2(me) + 0.5) / TILE_GRID;

        float4 myCol = tex2Dlod(_TileColTex, float4(mySampleUV, 0.0, 0.0));
        float4 myUV = tex2Dlod(_TileUVTex, float4(mySampleUV, 0.0, 0.0));

        if (myCol.a <= 0.001)
            return;

        float aspect = _CameraTexelSize.z / max(_CameraTexelSize.w, 1.0);

        float3 mergedRGB = myCol.rgb;
        float mergedW = myCol.a;
        float2 mergedPos = myUV.xy * myCol.a;

        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0)
                    continue;

                int2 n = me + int2(dx, dy);
                if (n.x < 0 || n.x >= 6 || n.y < 0 || n.y >= 4)
                    continue;

                float2 nSampleUV = (float2(n) + 0.5) / TILE_GRID;
                float4 nCol = tex2Dlod(_TileColTex, float4(nSampleUV, 0.0, 0.0));
                if (nCol.a <= 0.001)
                    continue;

                float4 nUV = tex2Dlod(_TileUVTex, float4(nSampleUV, 0.0, 0.0));
                float dist = length((nUV.xy - myUV.xy) * float2(aspect, 1.0));

                if (dist < 0.24)
                {
                    int nId = n.y * 6 + n.x;
                    bool neighborWins = (nCol.a > myCol.a) || (nCol.a == myCol.a && nId > myId);
                    if (neighborWins)
                        return;

                    mergedRGB += nCol.rgb;
                    mergedW += nCol.a;
                    mergedPos += nUV.xy * nCol.a;
                }
            }
        }

        outCol = float4(mergedRGB, mergedW);
        outUV = float4(mergedPos / max(mergedW, 0.0001), mergedW, 1.0);
    }

    // Pass 10: Seam-merged peak color (6x4 ARGBFloat)
    float4 frag_tile_merge_col(v2f_img i) : SV_Target
    {
        float4 col, uvData;
        ComputeMergedPeak(i.uv, col, uvData);
        return col;
    }

    // Pass 11: Seam-merged peak centroid UV (6x4 ARGBFloat)
    float4 frag_tile_merge_uv(v2f_img i) : SV_Target
    {
        float4 col, uvData;
        ComputeMergedPeak(i.uv, col, uvData);
        return uvData;
    }

    inline float sdAperture(float2 p, float r, float blades)
    {
        float rho = length(p);
        if (blades < 3.0)
            return rho - r;

        float an = 3.14159265 / blades;
        float sector = 2.0 * an;
        float angle = atan2(p.y, p.x) + 3.14159265 + 0.261799;
        float a = (angle - sector * floor(angle / sector)) - an;
        return rho * cos(a) - r;
    }

    inline float EvalPolygonMask(float2 p, float r, float blades, float crispness, float ringWeight)
    {
        float d = sdAperture(p, r, blades);
        float feather = max(0.0018, r * lerp(0.85, 0.032, crispness));

        float fill = 1.0 - smoothstep(-feather, feather, d);
        if (fill <= 0.0001)
            return 0.0;

        float t = saturate(1.0 + d / max(r, 0.0001));
        float rimProfile = lerp(1.0, lerp(0.03, 1.35, pow(t, 3.2)), ringWeight);
        float softBody = lerp(saturate(1.0 - t * 0.55), 1.0, crispness);

        return fill * rimProfile * softBody;
    }

    inline float2 AlignToStreakAxis(float2 v)
    {
        return float2(
             v.x * _StreakAxis.x + v.y * _StreakAxis.y,
            -v.x * _StreakAxis.y + v.y * _StreakAxis.x
        );
    }

    // Pass 12: Analytical SDF Polygon Ghosts + Circular Optical Halo Ring (Half-Res)
    float4 frag_sdf_ghosts(v2f_img i) : SV_Target
    {
        if (_GhostIntensity <= 0.0001 && _HaloIntensity <= 0.0001)
            return float4(0.0, 0.0, 0.0, 1.0);

        float aspect = _CameraTexelSize.z / max(_CameraTexelSize.w, 1.0);
        float3 total = float3(0.0, 0.0, 0.0);

        static const float kAxisT[5]    = {  0.48, -0.18, -0.42, -0.76, -1.12 };
        static const float kSizeMul[5]  = {  0.42,  1.55,  0.76,  0.64,  0.54 };
        static const float kAlphaMul[5] = {  0.55,  0.26,  0.85,  0.65,  0.50 };
        static const float3 kTint[5]    = {
            float3(1.05, 0.98, 0.85),
            float3(1.15, 0.72, 0.52),
            float3(1.00, 0.96, 0.88),
            float3(0.86, 1.00, 0.95),
            float3(0.82, 0.92, 1.12)
        };

        for (int ty = 0; ty < 4; ty++)
        {
            for (int tx = 0; tx < 6; tx++)
            {
                float2 tUV = (float2(tx, ty) + 0.5) / TILE_GRID;
                float4 pCol = tex2Dlod(_PeakColTex, float4(tUV, 0.0, 0.0));
                if (pCol.a <= 0.001)
                    continue;

                float4 pUV = tex2Dlod(_PeakUVTex, float4(tUV, 0.0, 0.0));
                float2 srcUV = pUV.xy;

                float srcLum = dot(pCol.rgb, LUMA_WEIGHTS);
                float3 srcColor = pCol.rgb / (1.0 + srcLum * 0.14);

                float2 lightVec = srcUV - float2(0.5, 0.5);
                float lightDist = length(lightVec * float2(aspect, 1.0));
                float2 axisDir = (lightDist > 0.0001) ? (lightVec / max(length(lightVec), 0.0001)) : float2(1.0, 0.0);

                float borderFade = saturate(1.0 - max(abs(srcUV.x - 0.5), abs(srcUV.y - 0.5)) * 1.95);
                borderFade = smoothstep(0.0, 0.35, borderFade);

                if (_GhostIntensity > 0.0001)
                {
                    float dispScale = _GhostDispersal * 2.4;

                    [unroll]
                    for (int g = 0; g < 5; g++)
                    {
                        float2 gCenter = float2(0.5, 0.5) + lightVec * (kAxisT[g] * dispScale);
                        float r = _GhostSize * kSizeMul[g];

                        float2 rel = (i.uv - gCenter) * float2(aspect, 1.0);
                        float bound = r * (2.4 + (1.0 - _GhostCrispness) * 1.2) + _ChromaticDistortion * 4.0;
                        if (abs(rel.x) > bound || abs(rel.y) > bound)
                            continue;

                        float orderCrisp = (g == 1) ? (_GhostCrispness * 0.65) : _GhostCrispness;
                        float2 chromaShift = axisDir * (_ChromaticDistortion * (0.45 + 0.35 * abs(kAxisT[g])));

                        float2 pR = AlignToStreakAxis((i.uv - (gCenter + chromaShift)) * float2(aspect, 1.0)) * float2(1.0, _GhostAspect);
                        float2 pG = AlignToStreakAxis(rel) * float2(1.0, _GhostAspect);
                        float2 pB = AlignToStreakAxis((i.uv - (gCenter - chromaShift)) * float2(aspect, 1.0)) * float2(1.0, _GhostAspect);

                        float mR = EvalPolygonMask(pR, r, _GhostBlades, orderCrisp, _GhostRing);
                        float mG = EvalPolygonMask(pG, r, _GhostBlades, orderCrisp, _GhostRing);
                        float mB = EvalPolygonMask(pB, r, _GhostBlades, orderCrisp, _GhostRing);

                        float3 ghostRGB = float3(mR, mG, mB) * srcColor * kTint[g] * kAlphaMul[g];
                        total += ghostRGB * (_GhostIntensity * 0.28 * borderFade);
                    }
                }

                if (_HaloIntensity > 0.0001)
                {
                    float offCenterFade = smoothstep(0.06, 0.38, lightDist);
                    if (offCenterFade > 0.001)
                    {
                        float2 haloCenter = float2(0.5, 0.5) - lightVec * 0.08;
                        float2 hp = (i.uv - haloCenter) * float2(aspect, 1.0);
                        float hr = length(hp);
                        float thick = lerp(0.055, 0.014, _GhostCrispness);

                        float chromaR = _ChromaticDistortion * 1.35;
                        float ringR = exp(-pow((hr - (_HaloRadius + chromaR)) / thick, 2.0));
                        float ringG = exp(-pow((hr - _HaloRadius) / thick, 2.0));
                        float ringB = exp(-pow((hr - (_HaloRadius - chromaR)) / thick, 2.0));

                        float2 hDir = hp / max(hr, 0.0001);
                        float2 lDir = normalize(lightVec * float2(aspect, 1.0) + float2(1e-5, 0.0));
                        float crescent = 0.28 + 0.72 * pow(saturate(-dot(hDir, lDir) * 0.5 + 0.5), 1.6);

                        total += float3(ringR, ringG, ringB) * srcColor * (_HaloIntensity * 0.16 * crescent * offCenterFade * borderFade);
                    }
                }
            }
        }

        return float4(total, 1.0);
    }

    // =========================================================================
    // PASS 13..15: COMPOSITE, HDR HEATMAP & ISOLATED BUFFER VIEW
    // =========================================================================

    inline float3 CombineFlares(float2 uv)
    {
        float3 streakR = tex2D(_StreakRightTex, uv).rgb;
        float3 streakL = tex2D(_StreakLeftTex, uv).rgb;
        float3 streaks = 0.5 * (streakR + streakL) * _StreakTint.rgb * _StreakIntensity;

        float3 ghosts = tex2D(_GhostTex, uv).rgb;

        return max(0.0, (streaks + ghosts) * _Intensity);
    }

    // Pass 13: Zero-Copy Hardware Additive Composite ahead of TUFX
    float4 frag_composite_normal(v2f_img i) : SV_Target
    {
        return float4(CombineFlares(i.uv), 0.0);
    }

    // Pass 14: HDR Luminance Heatmap
    float4 frag_heatmap(v2f_img i) : SV_Target
    {
        float3 col = SanitizeHDR(tex2D(_MainTex, i.uv).rgb, _MaxLuminance);
        float lum = dot(col, LUMA_WEIGHTS);

        float3 outCol;
        if (lum < 1.0)
            outCol = float3(lum, lum, lum) * 0.35;
        else if (lum < 2.5)
            outCol = lerp(float3(0.0, 0.2, 0.9), float3(0.0, 0.9, 1.0), (lum - 1.0) / 1.5);
        else if (lum < 6.0)
            outCol = lerp(float3(0.0, 0.9, 0.2), float3(1.0, 0.95, 0.0), (lum - 2.5) / 3.5);
        else if (lum < 15.0)
            outCol = lerp(float3(1.0, 0.5, 0.0), float3(1.0, 0.05, 0.05), (lum - 6.0) / 9.0);
        else
            outCol = lerp(float3(1.0, 0.0, 0.8), float3(1.0, 1.0, 1.0), saturate((lum - 15.0) / 25.0));

        return float4(outCol, 1.0);
    }

    // Pass 15: Isolated Streaks + Ghosts on Black
    float4 frag_buffer_only(v2f_img i) : SV_Target
    {
        return float4(CombineFlares(i.uv), 1.0);
    }

    // =========================================================================
    // PASS 16: TRUE ADDITIVE HDR SUN CORE + DIFFRACTION SPIKES (EVE/SCATTERER SAFE)
    // =========================================================================

    inline float3 SampleScattererExtinction()
    {
        // Exact 4-tap bilinear average of all 16 texels in Scatterer's 4x4 extinctionTexture
        float3 e0 = tex2Dlod(_SunExtinctionTex, float4(0.25, 0.25, 0.0, 0.0)).rgb;
        float3 e1 = tex2Dlod(_SunExtinctionTex, float4(0.75, 0.25, 0.0, 0.0)).rgb;
        float3 e2 = tex2Dlod(_SunExtinctionTex, float4(0.25, 0.75, 0.0, 0.0)).rgb;
        float3 e3 = tex2Dlod(_SunExtinctionTex, float4(0.75, 0.75, 0.0, 0.0)).rgb;
        return max(0.0, (e0 + e1 + e2 + e3) * 0.25);
    }

    float4 frag_additive_sunflare(v2f_img i) : SV_Target
    {
        if (_SunCoreColor.a < 0.5)
            return float4(0.0, 0.0, 0.0, 0.0);

        float2 sunPos = _SunCorePosScale.xy;
        float2 delta = i.uv - sunPos;

        float2 coreUV = delta * float2(_SunCorePosScale.w, 1.0) * _SunCorePosScale.z + 0.5;
        float2 spikeUV = delta * float2(_SunSpikesParams.y, 1.0) * _SunSpikesParams.x + 0.5;

        bool inCore = (coreUV.x > 0.0 && coreUV.x < 1.0 && coreUV.y > 0.0 && coreUV.y < 1.0);
        bool inSpikes = (_SunSpikesParams.z > 0.0001 &&
                         spikeUV.x > 0.0 && spikeUV.x < 1.0 && spikeUV.y > 0.0 && spikeUV.y < 1.0);

        if (!inCore && !inSpikes)
            return float4(0.0, 0.0, 0.0, 0.0);

        // Smooth 5-tap depth occlusion test (vessel parts, buildings & terrain) in Flight
        float depthVis = 1.0;
        if (_SunSpikesParams.w > 0.5)
        {
            if (sunPos.x >= 0.0 && sunPos.x <= 1.0 && sunPos.y >= 0.0 && sunPos.y <= 1.0)
            {
                float2 px = _CameraTexelSize.xy * 2.0;
                float vis = 0.0;
                vis += step(0.995, Linear01Depth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(saturate(sunPos), 0.0, 0.0))));
                vis += step(0.995, Linear01Depth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(saturate(sunPos + float2( px.x,  0.0)), 0.0, 0.0))));
                vis += step(0.995, Linear01Depth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(saturate(sunPos + float2(-px.x,  0.0)), 0.0, 0.0))));
                vis += step(0.995, Linear01Depth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(saturate(sunPos + float2( 0.0,  px.y)), 0.0, 0.0))));
                vis += step(0.995, Linear01Depth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(saturate(sunPos + float2( 0.0, -px.y)), 0.0, 0.0))));
                depthVis = vis * 0.2;
                if (depthVis <= 0.001)
                    return float4(0.0, 0.0, 0.0, 0.0);
            }
        }

        float3 extinction = SampleScattererExtinction();
        if (dot(extinction, float3(1.0, 1.0, 1.0)) <= 0.0001)
            return float4(0.0, 0.0, 0.0, 0.0);

        float3 outRGB = float3(0.0, 0.0, 0.0);

        if (inCore)
        {
            float3 coreTex = tex2Dlod(_SunCoreTex, float4(coreUV, 0.0, 0.0)).rgb;
            outRGB += coreTex * _SunCoreColor.rgb;
        }

        if (inSpikes)
        {
            float3 spikeTex = tex2Dlod(_SunSpikesTex, float4(spikeUV, 0.0, 0.0)).rgb;
            outRGB += spikeTex * _SunSpikesParams.z;
        }

        outRGB = SanitizeHDR(outRGB * extinction * depthVis, 100.0);
        return float4(outRGB, 0.0);
    }
    ENDCG

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Pass 0..2: Space-Aware Eye Adaptation
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_luma_init #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_luma_down #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_adapt_exposure #pragma target 4.0 ENDCG }

        // Pass 3..4: Flare Threshold & Rotatable Radix-4 Streaks
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_flare_threshold #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_streak #pragma target 4.0 ENDCG }

        // Pass 5..12: Anti-Popping Mip-Pyramid Peak Detection & Analytical SDF Ghosts
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_ghost_prefilter #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_kawase_down #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_ghost_grid #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_tile_peak_col #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_tile_peak_uv #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_tile_merge_col #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_tile_merge_uv #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_sdf_ghosts #pragma target 4.0 ENDCG }

        // Pass 13..15: Final Composite, Heatmap & Buffer Only
        Pass { Blend One One, Zero One CGPROGRAM #pragma vertex vert_img #pragma fragment frag_composite_normal #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_heatmap #pragma target 4.0 ENDCG }
        Pass { Blend Off CGPROGRAM #pragma vertex vert_img #pragma fragment frag_buffer_only #pragma target 4.0 ENDCG }

        // Pass 16: Additive HDR Sun Core + Spikes (eliminates Screen-blend inversion over EVE clouds & sunsets)
        Pass { Blend One One, Zero One CGPROGRAM #pragma vertex vert_img #pragma fragment frag_additive_sunflare #pragma target 4.0 ENDCG }
    }
}