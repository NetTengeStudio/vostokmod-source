#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 World;
float4x4 WorldViewProjection;
float4x4 LightViewProjection;
float3 LightDirection;
float3 LightColor;
float3 AmbientColor;
float3 SkyAmbient;
float3 GroundBounce;
float4 MaterialParams;
float3 EyePosition;
float4 Tint;
float2 ShadowTexel;
float ShadowEnabled;
float ShadowQuality;
float LightSize;
float NormalBias;
float4 DamageHoles[32];
int DamageCount;
float GroundHeight;
float OcclusionHeight;
float Charred;
float Thermal;
float3 ThermalColor;
float VertexAlbedo;
float WheelFixed;
float2 WheelPivot;
float2 WheelSpin;
float WheelRadius;
float WheelSnowEnabled;
float WheelSnowRow;
float4 WheelSnowBins[6];
float4 WheelSnowProfile;
float SnowArchEnabled;
float4 SnowArches[3];
float BodySnowEnabled;
float4 BodySnow;
float VehicleIcing;
float4 LocalLightPos[4];
float4 LocalLightCol[4];
float4 RotorBlur, RotorAnglesA, RotorAnglesB;
float BeltEnabled;
float BeltZ;
float4 BeltPoses[128];
float2 DepthSlice = float2(-10000, 10000);

texture Albedo;
sampler AlbedoSampler = sampler_state { Texture = <Albedo>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = LINEAR; AddressU = WRAP; AddressV = WRAP; };
texture ShadowMap;
sampler ShadowSampler = sampler_state { Texture = <ShadowMap>; MinFilter = POINT; MagFilter = POINT; MipFilter = POINT; AddressU = CLAMP; AddressV = CLAMP; };
texture WheelSnowField;
sampler WheelSnowSampler = sampler_state { Texture = <WheelSnowField>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = POINT; AddressU = WRAP; AddressV = CLAMP; };

struct Input { float4 Position : POSITION0; float3 Normal : NORMAL0; float2 UV : TEXCOORD0; float4 AO : COLOR0; float BeltIndex : TEXCOORD1; };
float Hash21(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
float ValueNoise(float2 p)
{
    float2 i = floor(p), f = frac(p);
    f = f * f * (3 - 2 * f);
    return lerp(lerp(Hash21(i), Hash21(i + float2(1, 0)), f.x), lerp(Hash21(i + float2(0, 1)), Hash21(i + 1), f.x), f.y);
}
float3 ValueGrad(float2 p)
{
    float2 i = floor(p), f = frac(p);
    float2 u = f * f * (3 - 2 * f);
    float2 du = 6 * f * (1 - f);
    float a = Hash21(i), b = Hash21(i + float2(1, 0)), c = Hash21(i + float2(0, 1)), d = Hash21(i + 1);
    float k0 = b - a, k1 = c - a, k2 = a - b - c + d;
    return float3(a + k0 * u.x + k1 * u.y + k2 * u.x * u.y, du * float2(k0 + k2 * u.y, k1 + k2 * u.x));
}
float SampleSnowBinVS(int idx)
{
    // Caller bounds the angular coordinate to one revolution.
    int r = (int)floor(idx * .25), c = idx - r * 4;
#if OPENGL
    float4 v = WheelSnowBins[r];
#else
    float4 v = WheelSnowBins[0];
    if (r == 1) v = WheelSnowBins[1];
    else if (r == 2) v = WheelSnowBins[2];
    else if (r == 3) v = WheelSnowBins[3];
    else if (r == 4) v = WheelSnowBins[4];
    else if (r == 5) v = WheelSnowBins[5];
#endif
    return c == 0 ? v.x : c == 1 ? v.y : c == 2 ? v.z : v.w;
}
Input Articulate(Input v)
{
    if (BeltEnabled > .5)
    {
        float4 pose = BeltPoses[(int)max(v.BeltIndex, 0)];
        v.Position.xy = float2(v.Position.x * pose.z - v.Position.y * pose.w,
            v.Position.x * pose.w + v.Position.y * pose.z) + pose.xy;
        v.Position.z += BeltZ;
        v.Normal.xy = float2(v.Normal.x * pose.z - v.Normal.y * pose.w,
            v.Normal.x * pose.w + v.Normal.y * pose.z);
    }
    return v;
}
float4 SnowCapOffset(Input v, float3 worldNormal)
{
    float4 pos = v.Position;
    if (WheelSnowEnabled > .5)
    {
        float2 rel = (v.Position.xy - WheelPivot) / max(.001, WheelRadius);
        float radial = length(rel);
        float theta = frac(atan2(rel.y, rel.x) / 6.2831853 + 1);
        float sec = theta * 24;
        int i0 = (int)floor(sec), i1 = i0 == 23 ? 0 : i0 + 1;
        float binCrown = lerp(SampleSnowBinVS(i0), SampleSnowBinVS(i1), frac(sec));
        float crown = 1 - smoothstep(.24, .64, abs(worldNormal.z));
        float band = smoothstep(.90, .97, radial) * (1 - smoothstep(1.00, 1.05, radial));
        float lug = .5 + .5 * sin(theta * 150.79645);
        float clump = ValueNoise(rel * 22) * .60 + ValueNoise(rel * 46 + float2(WheelSnowRow * 5, 1.7)) * .40;
        float extrude = binCrown * crown * band * (.45 + .55 * lug) * WheelRadius * (.003 + .010 * clump);
        float2 radDir = radial > .001 ? rel / radial : float2(0, 1);
        pos.xy += radDir * extrude;
    }
    else if (BodySnowEnabled > .5 && v.BeltIndex < -.5)
    {
        float exposed = saturate(-1 - v.BeltIndex);
        float bonded = min(BodySnow.x, BodySnow.w);
        float powder = max(0, BodySnow.x - bonded);
        float2 driftCoord = v.Position.xz * float2(1.7, 3.8) + v.Position.y * float2(.23, .79);
        float ridge = ValueNoise(driftCoord);
        float lift = (.025 * powder + .008 * bonded) * (.68 + .58 * ridge);
        pos.y += exposed * lift * (1 - saturate(BodySnow.z));
    }
    else if (BodySnowEnabled > .5 && BeltEnabled < .5 && worldNormal.z >= -.06)
    {
        float up = smoothstep(.58, .90, worldNormal.y);
        float melt = saturate(BodySnow.z * 1.15);
        float side = v.Position.z >= 0 ? 1 : -1;
        float driftMask = smoothstep(.36, .78, ValueNoise(v.Position.xy * 1.65 + float2(side * 3.1, 1.4)) * .68 + ValueNoise(v.Position.xy * 4.8) * .32);
        float cap = up * driftMask * smoothstep(.16, .72, BodySnow.x) * (1 - melt);
        float thickness = cap * (.004 + .009 * driftMask);
        float3 localUp = normalize(float3(World._12, World._22, World._32) + float3(0, 1e-5, 0));
        pos.xyz += localUp * thickness;
    }
    return pos;
}
struct Output { float4 Position : SV_POSITION; float3 WorldPosition : TEXCOORD0; float3 Normal : TEXCOORD1; float2 UV : TEXCOORD2; float4 AO : COLOR0; float4 LightPosition : TEXCOORD3; float4 PlatePosition : TEXCOORD4; };
Output SurfaceVS(Input v)
{
    v = Articulate(v);
    Output o;
    float3 rawN = mul(v.Normal, (float3x3)World);
#if OPENGL
    o.Normal = rawN * rsqrt(max(1e-8, dot(rawN, rawN)));
#else
    o.Normal = dot(rawN, rawN) > 1e-8 ? normalize(rawN) : float3(0, 1, 0);
#endif
    float4 pos = SnowCapOffset(v, o.Normal);
    float4 p = mul(pos, World);
    o.Position = mul(pos, WorldViewProjection);
    o.WorldPosition = p.xyz;
    float3 biasNormal = normalize(float3(o.Normal.x, o.Normal.y, abs(o.Normal.z)));
    o.LightPosition = mul(float4(p.xyz + biasNormal * NormalBias, 1), LightViewProjection);
    o.UV = v.UV; o.AO = v.AO;
    float exposure = saturate(-1 - v.BeltIndex) * smoothstep(.44, .84, abs(v.Normal.y));
    o.PlatePosition = float4(v.Position.xyz, v.BeltIndex < -.5 ? -1 - exposure : 0);
    return o;
}
void Cutout(float value)
{
#if OPENGL
    clip(value * float4(1, .5, .25, .125));
#else
    clip(value);
#endif
}
float PlateEdge(float2 p)
{
    float edge = 1;
#if OPENGL
    [unroll] for (int i = 0; i < 32; i++)
    if (i < DamageCount)
#else
    [loop] for (int i = 0; i < DamageCount; i++)
#endif
    {
        float4 hole = DamageHoles[i];
        edge = min(edge, length(p - hole.xy) / hole.z - 1);
    }
    Cutout(edge);
    return edge;
}
float3 Burnt(float3 paint, float2 plate, float side, float grain)
{
    float2 q = plate * 1.6 + side * 7.3;
    float rust = smoothstep(.45, .8, ValueNoise(q) * .55 + ValueNoise(q * 2.3 + 5.1) * .3 + ValueNoise(q * 5.9 + 2.7) * .15);
    float ash = smoothstep(.68, .9, ValueNoise(q * 2.9 + 11.7) * .7 + ValueNoise(q * 7.1 + 1.3) * .3);
    float soot = saturate(.45 + .55 * smoothstep(.4, 1.6, plate.y)) * (.6 + .4 * ValueNoise(q * 1.3 + 3.3));
    float3 metal = lerp(float3(.075, .066, .058), float3(.24, .12, .06), rust);
    metal = lerp(metal, float3(.27, .26, .245), ash * .5);
    metal = lerp(metal, float3(.03, .028, .027), soot * .75);
    return lerp(paint * .45, metal, .85) * (.9 + .2 * grain);
}
float2 Disk(int i, float2 rotation)
{
    float r = sqrt((i + .5) / 16.0);
    float a = i * 2.39996323;
    float2 d = float2(cos(a), sin(a)) * r;
    return float2(d.x * rotation.x - d.y * rotation.y, d.x * rotation.y + d.y * rotation.x);
}
float FilteredComparison(float2 uv, float receiver, float2 gradient)
{
    float2 position = uv / ShadowTexel - .5;
    float2 fraction = frac(position);
    float2 first = (floor(position) + .5) * ShadowTexel;
    float2 second = first + ShadowTexel;
    float a = step(receiver + dot(gradient, first - uv), tex2D(ShadowSampler, first).r);
    float b = step(receiver + dot(gradient, float2(second.x, first.y) - uv), tex2D(ShadowSampler, float2(second.x, first.y)).r);
    float c = step(receiver + dot(gradient, float2(first.x, second.y) - uv), tex2D(ShadowSampler, float2(first.x, second.y)).r);
    float d = step(receiver + dot(gradient, second - uv), tex2D(ShadowSampler, second).r);
    return lerp(lerp(a, b, fraction.x), lerp(c, d, fraction.x), fraction.y);
}
float Visibility(float4 light, float ndotl)
{
    float3 q = light.xyz / max(.00001, light.w);
    float2 uv = float2(q.x * .5 + .5, .5 - q.y * .5);
    float2 dx = ddx(uv), dy = ddy(uv);
    float determinant = dx.x * dy.y - dx.y * dy.x;
    float maxGrad = .015 / max(max(ShadowTexel.x, ShadowTexel.y), 1e-5);
    float2 gradient = abs(determinant) > 1e-6
        ? clamp(float2(dy.y * ddx(q.z) - dx.y * ddy(q.z), dx.x * ddy(q.z) - dy.x * ddx(q.z)) / determinant, -maxGrad, maxGrad)
        : 0;
    if (ShadowEnabled < .5) return 1;
    if (q.z <= 0 || q.z >= 1 || any(uv < 0) || any(uv > 1)) return 1;
    float receiver = q.z - (.00035 + .00115 * (1 - ndotl));
    float radius = 1.0;

    float angle = 6.2831853 * frac(52.9829189 * frac(dot(floor(uv / ShadowTexel), float2(.06711056, .00583715))));
    float2 rotation = float2(cos(angle), sin(angle));
    if (ShadowQuality > 1.5)
    {
        float blocker = 0, count = 0;
        [unroll] for (int i = 0; i < 16; i++)
        {
            float2 offset = Disk(i, rotation) * ShadowTexel * 6;
            float d = tex2D(ShadowSampler, uv + offset).r - dot(gradient, offset);
            if (d < receiver) { blocker += d; count += 1; }
        }
        if (count < .5) return 1;
        blocker /= count;
        radius = clamp((receiver - blocker) * LightSize, .95, 7.5);
    }
    float result = 0;
    [unroll] for (int j = 0; j < 16; j++)
    {
        float2 offset = Disk(j, rotation) * ShadowTexel * radius;
        float depth = receiver + dot(gradient, offset);
        result += ShadowQuality > 1.5 ? FilteredComparison(uv + offset, depth, gradient) :
            step(depth, tex2D(ShadowSampler, uv + offset).r);
    }
    return result / 16;
}
float3 MultiBounceAO(float vis, float3 albedo)
{
    float3 a = 2.0404 * albedo - .3324;
    float3 b = -4.7951 * albedo + .6417;
    float3 c = 2.7552 * albedo + .6903;
    return max(vis.xxx, ((vis * a + b) * vis + c) * vis);
}
float3 EvalEnvIBL(float3 R, float3 N, float nv, float roughness, float clearcoat, float3 F0, float3 skyLin, float3 bounceLin, float3 L, float3 lightLin)
{
    float hemi = smoothstep(-.35, .52, R.y);
    float horizon = exp(-abs(R.y) * 3.4);
    float3 horizonTint = lerp(bounceLin, skyLin, .54);
    float3 envBase = lerp(bounceLin * .92, skyLin * 1.15, hemi);
    envBase = lerp(envBase, horizonTint, horizon * (1 - roughness) * .52);
    float gloss = 1 - roughness;
    float grazing = pow(1 - nv, 4.2) * gloss * (.45 + .55 * gloss);
    float3 fIbl = F0 + (max((float3)(gloss * .62), F0) - F0) * grazing;
    float specAtten = (1 - roughness * .68) * (.38 + .62 * nv);
    float3 specRefl = envBase * fIbl * specAtten;
    if (clearcoat > .01)
    {
        float ccF = (.04 + .52 * pow(1 - nv, 4.5) * (1 - roughness * .55)) * clearcoat * .55;
        float sunMirror = pow(saturate(dot(R, L)), 24) * .55;
        specRefl += (envBase * .85 + lightLin * sunMirror) * ccF;
    }
    return specRefl;
}
float3 SoftVehicleFilmic(float3 x)
{
    // Pre-LightMap highlight-preserving curve: 1:1 faithful in dark camo & midtones (zero dark-crushing!),
    // smooth highlight shoulder above 0.78 so metallic/glass speculars stay crisp before LightMap multiply.
    x = max(0, x);
    float3 shoulder = .78 + .22 * (1 - exp(-max(0, x - .78) * 3.4));
    return min(x, shoulder);
}
float4 BladeStreak(float4 offset, float sweep, float halfWidth, float softWidth)
{
    float4 wrapped = frac(offset + .5) - .5;
    float halfSpan = max(halfWidth + .5 * sweep, softWidth);
    float4 dist = abs(wrapped);
    float4 edge = 1 - smoothstep(max(0, halfSpan - softWidth), halfSpan + softWidth, dist);
    float4 core = exp(-pow(dist / max(halfSpan * .72 + softWidth, .001), 2.0) * 1.35);
    float density = saturate((2 * halfWidth) / max(2 * halfWidth + sweep * .95, .002));
    return saturate(lerp(edge, core, smoothstep(.015, .14, sweep))) * density;
}

float4 RotorPixel(Output v, float3 ambient, float2 footprint)
{
    float r = saturate(v.UV.x);
    bool tail = RotorBlur.z < 0;
    float sweep = RotorBlur.y;
    float chord = abs(RotorBlur.z) * lerp(.72, 1, smoothstep(.14, .30, r)) * lerp(1, .68, smoothstep(.88, 1, r));
    float halfChord = min(.14, atan(chord / max(.22, 2 * r)) * .15915494);
    float theta = v.UV.y * .15915494 - RotorBlur.x;
    float pixelWidth = clamp(.5 * footprint.y * .15915494, .0008, .08);
    float blades = RotorAnglesB.w < 0 ? -RotorAnglesB.w : 3.0;
    float radialSpeedBlur = sweep * (.42 + .95 * r);
    float softEdge = clamp(pixelWidth + radialSpeedBlur * .42 + .008, .004, .32);
    float covered;
    float continuousRatio;
    [branch] if (RotorAnglesB.w < 0)
    {
        float b = -RotorAnglesB.w;
        float bSweep = sweep * b;
        float bHalf = min(.42, halfChord * b);
        float bSoft = clamp(softEdge * b, .012, .45);
        float4 s = BladeStreak((theta - RotorAnglesA.x) * b, bSweep, bHalf, bSoft);
        float meanSolidity = saturate(2 * bHalf * (tail ? 1.35 : 1.15));
        continuousRatio = smoothstep(.24, .78, bSweep * (.65 + .55 * r));
        float shimmer = .88 + .12 * cos((theta - RotorAnglesA.x) * b * 6.2831853);
        covered = lerp(s.x, meanSolidity * shimmer, continuousRatio);
    }
    else
    {
        float4 first = BladeStreak(theta - RotorAnglesA, sweep, halfChord, softEdge) * (1 - step(1.5, RotorAnglesA));
        float4 second = BladeStreak(theta - RotorAnglesB, sweep, halfChord, softEdge) * (1 - step(1.5, RotorAnglesB));
        float streakSum = dot(first + second, float4(1, 1, 1, 1));
        float activeCount = dot(1 - step(1.5, RotorAnglesA), float4(1, 1, 1, 1)) + dot(1 - step(1.5, RotorAnglesB), float4(1, 1, 1, 1));
        float meanSolidity = saturate(2 * halfChord * activeCount * (tail ? 1.25 : 1.10));
        continuousRatio = smoothstep(.24, .78, sweep * max(1.0, activeCount) * (.65 + .55 * r));
        covered = lerp(streakSum, meanSolidity, continuousRatio * .82);
    }
    float tipFade = clamp(footprint.x + (tail ? .065 : .038) * smoothstep(.03, .30, sweep), .010, .095);
    float radial = smoothstep(.10, .23, r) * (1 - smoothstep(1 - tipFade, 1, r));
    float spanFalloff = lerp(1.0, .74, smoothstep(.25, .96, r) * continuousRatio);
    float alpha = saturate(covered * spanFalloff * (tail ? 1.45 : 1.38)) * radial * RotorBlur.w;
    Cutout(alpha - .002);
    if (Thermal > .5) return float4(ThermalColor, alpha * .65);
    float3 normal = normalize(v.Normal);
    float3 view = normalize(EyePosition - v.WorldPosition);
    float tipBand = smoothstep(.88, .925, r) * (1 - smoothstep(.965, .995, r));
    float3 mainPaint = lerp(float3(.14, .16, .17), float3(.78, .68, .28), tipBand * .82);
    float3 tailPaint = lerp(float3(.26, .29, .32), float3(.76, .20, .15), smoothstep(.84, .92, r));
    tailPaint = lerp(tailPaint, float3(.88, .90, .92), smoothstep(.77, .81, r) * (1 - smoothstep(.83, .86, r)) * .85);
    float3 paint = tail ? tailPaint : mainPaint;
    // Leading-edge abrasion strip & dynamic frost sheen on spinning blades
    float edgeSheen = smoothstep(.74, .96, r) * .32;
    paint = lerp(paint, float3(.78, .85, .92), saturate(VehicleIcing * .55 * smoothstep(.20, .88, r)));
    // Anisotropic swept sun/sky glint across circular blade grooves (Kajiya-Kay radial tangent)
    float3 halfSun = normalize(view - LightDirection);
    float ndh = abs(dot(normal, halfSun));
    float aniso = (pow(saturate(ndh), 10) * .42 + pow(saturate(ndh), 36) * .68 * (1 + edgeSheen * 2)) * (.38 + .62 * continuousRatio);
    float3 light = ambient * 1.12 + LightColor * (.58 * abs(dot(normal, LightDirection)) + aniso);
    // Multi-light reflection across spinning rotor disc (searchlights, beacons, station lamps)
    [unroll] for (int li = 0; li < 4; li++)
    {
        float pwr = LocalLightCol[li].w;
        if (pwr > .001)
        {
            float3 lv = LocalLightPos[li].xyz - v.WorldPosition;
            float dist = length(lv);
            float att = saturate(1 - dist * LocalLightPos[li].w);
            att = att * att * pwr;
            float3 ld = lv / max(dist, .001);
            float3 lh = normalize(view + ld);
            float lAniso = pow(saturate(abs(dot(normal, lh))), 14) * .48;
            light += LocalLightCol[li].rgb * att * (.46 * abs(dot(normal, ld)) + lAniso);
        }
    }
    // Subtle blade-tip condensation vortex ring in cold humid air at high RPM
    float vortexRing = smoothstep(.93, .975, r) * (1 - smoothstep(.982, 1.0, r)) * continuousRatio * saturate(.25 + VehicleIcing * .75) * .28;
    float3 finalCol = paint * sqrt(max(light, .08)) + (ambient + LightColor * .65) * (aniso * .22 + vortexRing);
    return float4(saturate(finalCol), saturate(alpha + vortexRing * .55));
}

#if OPENGL
// Separate the rotor constants from SurfacePS to fit the 224 ps_3_0 registers.
float4 RotorPS(Output v) : COLOR0
{
    Cutout(v.WorldPosition.z - DepthSlice.x);
    Cutout(DepthSlice.y > v.WorldPosition.z ? 1 : -1);
    return RotorPixel(v, (SkyAmbient + GroundBounce) * .48, fwidth(v.UV));
}
#endif
float4 SurfacePS(Output v) : COLOR0
{
    Cutout(v.WorldPosition.z - DepthSlice.x);
    Cutout(DepthSlice.y > v.WorldPosition.z ? 1 : -1);
#if !OPENGL
    float2 footprint = fwidth(v.UV);
    [branch]
    if (RotorBlur.w > .005) return RotorPixel(v, (SkyAmbient + GroundBounce) * .48, footprint);
#endif
    float4 texel = tex2D(AlbedoSampler, v.UV);
    Cutout(texel.a * Tint.a - .015);
    float edge = PlateEdge(v.PlatePosition.xy);
    if (Thermal > .5) return float4(ThermalColor, texel.a * Tint.a);
    float3 worldN = dot(v.Normal, v.Normal) > 1e-8 ? normalize(v.Normal) : float3(0, 1, 0);
    float3 view = normalize(EyePosition - v.WorldPosition);
    float3 n = dot(worldN, view) >= 0 ? worldN : -worldN;
    float3 l = -LightDirection;
    float shadow = Visibility(v.LightPosition, saturate(dot(n, l)));
    float3 baseColor = max(0, texel.rgb * Tint.rgb * lerp(float3(1, 1, 1), v.AO.rgb, VertexAlbedo));
    float localSide = v.PlatePosition.z >= 0 ? 1 : -1;
    float grain = ValueNoise(v.PlatePosition.xy * 42 + float2(localSide * 3.7, 1.3));
    float snow = 0, wetRim = 0, snowDepthEdge = 0, snowCrust = saturate(BodySnow.w);
    float3 snowSlope = 0;
    if (WheelSnowEnabled > .5)
    {
        float2 rel = (v.PlatePosition.xy - WheelPivot) / max(.001, WheelRadius);
        float theta = frac(atan2(rel.y, rel.x) / 6.2831853 + 1);
        float wBand = saturate(.5 - localSide * abs(worldN.z) * .48);
        float4 field = tex2D(WheelSnowSampler, float2(theta, WheelSnowRow + (.125 + .75 * wBand) * (1.0 / 3.0)));
        float crownLayer = field.r, grooveLayer = field.g, fracture = field.b, moist = field.a;
        float radial = length(rel);
        float2 polar = float2(cos(theta * 6.2831853), sin(theta * 6.2831853));
        float3 dGrad = ValueGrad(rel * 24 + polar * 2.1);
        float macroPatch = ValueNoise(polar * 4.2 + float2(WheelSnowRow * 7.3, localSide * 1.9));
        float finePatch = ValueNoise(rel * 48 + polar * 3.5);
        float texLum = dot(texel.rgb, float3(.299, .587, .114));
        float groove = saturate(1 - texLum * 2.15) * .64 + (1 - v.AO.r) * .36;
        float crownFace = 1 - smoothstep(.22, .62, abs(worldN.z));
        float shoulderFace = smoothstep(.22, .68, abs(worldN.z)) * (1 - smoothstep(.76, .95, abs(worldN.z)));
        float treadBand = smoothstep(.87, .95, radial) * (1 - smoothstep(1.00, 1.05, radial));
        float lugTipBand = smoothstep(.91, .97, radial) * (1 - smoothstep(1.00, 1.04, radial));
        float clump = dGrad.x * .55 + finePatch * .45;
        float lugGroove = smoothstep(.42, .80, .5 + .5 * sin(theta * 150.79645 + (radial - .92) * 12 * localSide));
        float crackNoise = abs(ValueNoise(rel * 34 + float2(theta * 8, 3.1)) - .5) * 2;
        float crackMask = smoothstep(.14, .72, fracture) * (1 - smoothstep(.05, .28, crackNoise));
        float patchGate = smoothstep(.28, .76, macroPatch * .62 + clump * .38);
        float grooveSnow = smoothstep(.10, .62, grooveLayer) * smoothstep(.22, .68, groove) * (.42 + .58 * lugGroove) * (.48 + .52 * clump);
        float crownCap = smoothstep(.18, .74, crownLayer * (.52 + .64 * patchGate)) * (1 - crackMask * .82) * (.38 + .62 * lugGroove);
        float shoulderPockets = shoulderFace * lugTipBand * lugGroove * smoothstep(.24, .76, max(crownLayer * .85, grooveLayer * .75) * patchGate) * (1 - crackMask * .70) * .68;
        float wheelSnow = saturate(max(treadBand * crownFace * max(grooveSnow, crownCap), shoulderPockets));
        // The sidewall faces the camera. Preserve dark rubber between
        // snow caught on lug edges and the recessed lip of the wheel rim.
        float face = smoothstep(.55, .92, abs(worldN.z));
        float treadEdge = smoothstep(.76, .92, radial) * (1 - smoothstep(.99, 1.04, radial));
        float rimLip = 1 - smoothstep(.012, .065, abs(radial - .54));
        float crystals = smoothstep(.50, .73, .50 * finePatch + .32 * grain + .18 * macroPatch);
        float pockets = saturate(.24 + .92 * lugGroove) * smoothstep(.29, .66, clump);
        float coverage = smoothstep(.035, .57, grooveLayer);
        float shoulder = treadEdge * max(crystals, pockets) + rimLip * crystals * .82;
        wheelSnow = max(wheelSnow, saturate(face * shoulder * coverage));
        snow = wheelSnow;
        wetRim = max(wetRim, wheelSnow * (.25 + moist * .45));
        snowDepthEdge = max(snowDepthEdge, max(smoothstep(.08, .32, wheelSnow) * (1 - smoothstep(.32, .68, wheelSnow)) * .62, crackMask * crownLayer * .72));
        snowSlope += float3(dGrad.y, dGrad.z, (grain - .5) * .30) * wheelSnow * (.26 + .18 * crownLayer);
    }
    if (SnowArchEnabled > .5)
    {
        float innerCorner = saturate((1 - v.AO.r) * 1.15) * smoothstep(.24, .72, -worldN.y) * (1 - smoothstep(.38, .76, abs(worldN.z)));
        if (innerCorner > .06)
        {
            [unroll] for (int axle = 0; axle < 3; axle++)
            {
                float4 arch = SnowArches[axle];
                float2 rel = (v.PlatePosition.xy - arch.xy) / max(.001, arch.z);
                float radial = length(rel);
                float rearPocket = smoothstep(.66, .95, abs(rel.x)) * smoothstep(.05, .36, rel.y) * (1 - smoothstep(.56, .82, rel.y));
                float3 cGrad = ValueGrad(rel * 18 + float2(axle * 3.1, 1.7));
                float spatter = ValueNoise(rel * 38 + float2(cGrad.x * 2.1, axle * 5.3));
                float pocketZone = smoothstep(1.04, 1.11, radial) * (1 - smoothstep(1.16, 1.28, radial)) * rearPocket;
                float breakup = smoothstep(.46, .86, cGrad.x * .58 + spatter * .42);
                float archSnow = pocketZone * arch.w * innerCorner * breakup * .38;
                wetRim = max(wetRim, archSnow * .55);
                snowSlope += float3(cGrad.y, cGrad.z, 0) * archSnow * .15;
                snow = max(snow, archSnow);
            }
        }
    }
    bool truckSurface = v.PlatePosition.w < -.5;
    float skyCatch = saturate(-1 - v.PlatePosition.w) * smoothstep(.40, .79, abs(worldN.y));
    if (BodySnowEnabled > .5 && truckSurface && skyCatch > .001)
    {
        float2 p = v.PlatePosition.xz;
        float3 ridge = ValueGrad(p * float2(1.7, 3.8) + v.PlatePosition.y * float2(.23, .79));
        float3 flake = ValueGrad(p * float2(6.7, 11.3) + ridge.x * .82);
        float pocket = ridge.x * .68 + flake.x * .26 + grain * .06;
        float bonded = min(BodySnow.w, BodySnow.x);
        float powder = max(0, BodySnow.x - bonded);
        float windFace = saturate(abs(BodySnow.y) * .32 - worldN.x * sign(worldN.y) * BodySnow.y * .48);
        float shelter = saturate(1 - v.AO.r);
        float residue = smoothstep(.111, .196, bonded * (.06 + 1.48 * pocket + shelter * .18));
        float fresh = smoothstep(.026, .275, powder * (1 - windFace) * (.33 + 1.02 * pocket));
        float edgeGrip = smoothstep(.042, .474, skyCatch + .68 * pocket - .522);
        float cover = saturate(residue + fresh * (1 - residue)) * edgeGrip * saturate(1.54 * skyCatch);
        float melt = saturate(BodySnow.z * (1.22 - pocket * .37));
        float deposited = cover * (1 - melt);
        wetRim = max(wetRim, cover * melt * (1 - .63 * melt));
        snowDepthEdge = max(snowDepthEdge, deposited * (1 - deposited) * 3.2);
        float2 gradient = (.066 * ridge.yz + .103 * flake.yz) * deposited;
        snowSlope += float3(gradient.x, 0, gradient.y);
        snowCrust = saturate(bonded / max(.01, BodySnow.x));
        snow = max(snow, deposited);
    }
    if (BodySnowEnabled > .5 && !truckSurface)
    {
        float upSlope = smoothstep(.58, .88, worldN.y);
        float windLedge = smoothstep(.50, .90, worldN.x * BodySnow.y) * smoothstep(.20, .60, worldN.y) * .22;
        float seamTrap = saturate((1 - v.AO.r) * 1.18 - .16) * smoothstep(.22, .68, worldN.y) * .45;
        float2 snowUv = v.PlatePosition.xy * 2.1 + float2(localSide * 2.9, 1.1);
        float3 dGrad = ValueGrad(snowUv);
        float3 cGrad = ValueGrad(v.PlatePosition.xy * 7.4 + 4.7);
        float scour = ValueNoise(v.PlatePosition.xy * 1.15 + float2(BodySnow.y * 1.4, localSide * 5.3));
        float clump = dGrad.x * .56 + cGrad.x * .44;
        float patchNoise = scour * .54 + clump * .46;
        float rawCover = saturate(upSlope + windLedge + seamTrap) * BodySnow.x;
        float coat = smoothstep(.30, .66, rawCover * (.44 + .88 * patchNoise)) * smoothstep(.05, .18, BodySnow.x);
        float melt = saturate(BodySnow.z * (1.28 - clump * .38));
        float activeSnow = coat * (1 - melt);
        wetRim = max(wetRim, saturate(coat - activeSnow) * (1 - melt * .65));
        float thickBorder = smoothstep(.04, .24, activeSnow) * (1 - smoothstep(.24, .58, activeSnow));
        snowDepthEdge = max(snowDepthEdge, thickBorder);
        snowSlope += float3((dGrad.y * .45 + cGrad.y * .55) * (.20 + .14 * snowCrust), (dGrad.z * .45 + cGrad.z * .55) * .14, (grain - .5) * .10) * activeSnow;
        snow = max(snow, activeSnow);
    }
    // Analytic tangent-space procedural micro-normal mapping (riveted metal panels, rubber grain, pitted rust, ice crystals)
    float detailScale = MaterialParams.w;
    float panelCrease = 0;
    if (detailScale > .20 && snow < .88)
    {
        float3 tRef = abs(n.y) < .92 ? float3(0, 1, 0) : float3(1, 0, 0);
        float3 T = normalize(cross(tRef, n));
        float3 B = cross(n, T);
        float2 pCoord = v.PlatePosition.xy * lerp(16.0, 32.0, saturate(detailScale)) + float2(localSide * 3.1, 1.7);
        float3 mGrad = ValueGrad(pCoord);
        float2 microSlope = mGrad.yz * (.115 * detailScale * (1 + Charred * 1.4));
        n = normalize(n + (T * microSlope.x + B * microSlope.y) * (1 - snow));
        baseColor *= 1 + (grain - .5) * .055 * detailScale;
    }
    // Dynamic frost/rime icing on leading & upper cold panels (melted near hot engines/exhausts)
    float iceCover = 0;
    if (VehicleIcing > .01)
    {
        float iceMelt = saturate(BodySnow.z * 1.35);
        float iceNoise = ValueNoise(v.PlatePosition.xy * 6.5 + float2(localSide * 4.3, 2.1)) * .62 + grain * .38;
        float iceBias = saturate(worldN.y * .65 + abs(worldN.x) * .35 + .22);
        if (truckSurface) iceBias = skyCatch * saturate(.22 + abs(worldN.y) * .65 + abs(worldN.x) * .35);
        iceCover = smoothstep(.24, .78, VehicleIcing * iceBias * (.55 + .90 * iceNoise)) * (1 - iceMelt) * (1 - snow * .75);
        if (iceCover > .02)
        {
            float3 iGrad = ValueGrad(v.PlatePosition.xy * 36.0 + float2(localSide * 2.3, 5.1));
            n = normalize(n + float3(iGrad.y, iGrad.z, (grain - .5) * .25) * iceCover * .18);
        }
    }
    if (snow > .02) n = normalize(n + snowSlope);
    float3 h = normalize(view + l);
    float nl = saturate(dot(n, l)), nv = max(.001, saturate(dot(n, view)));
    float nh = saturate(dot(n, h)), vh = saturate(dot(view, h));
    float metallic = lerp(MaterialParams.x, 0, saturate(snow * 1.35 + iceCover * .75)) * (1 - .75 * Charred);
    float paintRoughFloor = .44 * (1 - saturate(MaterialParams.z * 1.4)) * (1 - metallic * .45);
    float baseRough = clamp(max(MaterialParams.y, paintRoughFloor) + .18 * wetRim + .28 * Charred, .08, .98);
    float roughness = lerp(lerp(baseRough, .26, iceCover * .68), .78 - .14 * snowCrust, snow);
    float clearcoat = lerp(max(MaterialParams.z * .55, iceCover * .58), .10 * snowCrust, snow) * (1 - .85 * Charred);
    float crystal = saturate(grain * 1.15 - .12);
    float3 snowAlbedo = lerp(float3(.64, .70, .77), float3(.82, .86, .91), crystal * .68 + .32);
    snowAlbedo = lerp(snowAlbedo, float3(.52, .56, .60), wetRim * .42);
    float glint = (snow + iceCover * .65) * pow(nh, 32) * smoothstep(.56, .84, grain) * (.38 + .38 * (1 - snowCrust));
    baseColor = lerp(baseColor, baseColor * .58, saturate(wetRim * .55 + snowDepthEdge * .28));
    baseColor = lerp(baseColor, lerp(baseColor * .75 + float3(.24, .28, .32), float3(.76, .84, .92), .68), iceCover * .72);
    baseColor = lerp(baseColor, snowAlbedo, snow);
    if (Charred > 0) baseColor = lerp(baseColor, Burnt(baseColor, v.PlatePosition.xy, localSide, grain), Charred);
    float3 baseLin = lerp(baseColor / 12.92, pow(max((baseColor + .055) / 1.055, 1e-5), 2.4), step(.04045, baseColor));
    float rim = 1 - smoothstep(0, .22, edge);
    baseLin = lerp(baseLin, float3(.16, .15, .13), rim * .8);
    float3 F0 = lerp(float3(.035, .035, .035), baseLin, metallic);
    // Multi-scattering GGX energy compensation (Fdez-Aguera) restores bright metallic edges on rough aluminum/steel
    float3 msComp = 1.0 + F0 * (1.0 / max(.22, 1.0 - roughness * .46) - 1.0) * roughness;
    float a = roughness * roughness, a2 = max(1e-4, a * a);
    float dDen = nh * nh * (a2 - 1) + 1;
    float d = a2 / max(.001, 3.141593 * dDen * dDen);
    float k = (roughness + 1) * (roughness + 1) * .125;
    float g = nv / (nv * (1 - k) + k) * nl / (nl * (1 - k) + k);
    float3 f = F0 + (1 - F0) * pow(1 - vh, 5);
    float3 specular = (d * g * f * msComp / max(.004, 4 * nl * nv)) * (1 - .75 * Charred) * .76;
    if (clearcoat > .01)
    {
        float ccDen = nh * nh * (.0004 - 1) + 1;
        float ccD = .0004 / max(.001, 3.141593 * ccDen * ccDen);
        float ccF = (.03 + .65 * pow(1 - vh, 5)) * clearcoat;
        specular += ccD * ccF * .18;
    }
    specular = specular * (1 - .82 * saturate(snow * 1.4)) + float3(.18, .20, .24) * glint;
    float2 plate = v.PlatePosition.xy;
    float3 aoVec = lerp(v.AO.rgb, float3(1, 1, 1), VertexAlbedo);
    if (WheelFixed > .5)
    {
        float2 rel = v.PlatePosition.xy - WheelPivot;
        float2 spun = float2(rel.x * WheelSpin.x - rel.y * WheelSpin.y, rel.x * WheelSpin.y + rel.y * WheelSpin.x);
        plate = WheelPivot + spun;
        float arch = 1 - .38 * smoothstep(0, max(.001, WheelRadius), spun.y);
        aoVec = float3(arch, arch, arch);
    }
    float grounded = saturate((plate.y - GroundHeight) / OcclusionHeight);
    float groundOcclusion = lerp(.50, 1, grounded * grounded * (3 - 2 * grounded));
    float aoScalar = dot(aoVec, float3(.3, .5, .2)) * groundOcclusion;
    float3 aoColored = MultiBounceAO(aoScalar * (1 - panelCrease * .12), baseLin);
    float3 lightLin = pow(max(LightColor, 1e-4), 2.0) * 2.45;
    float3 skyLin = pow(max(SkyAmbient, 1e-4), 2.0) * 1.72;
    float3 bounceLin = pow(max(GroundBounce, 1e-4), 2.0) * 1.48;
    float3 ambLin = pow(max(AmbientColor, 1e-4), 2.0) * 1.38;
    float3 diffuseAlb = baseLin * (1 - metallic);
    // Strong 3D hemisphere form modeling: overhead polar sky dome vs bright Antarctic snow-field belly bounce
    float upWeight = smoothstep(-.65, .75, n.y);
    float3 envDiff = lerp(lerp(bounceLin, skyLin, upWeight), ambLin, .18) * (.80 + .20 * groundOcclusion);
    float3 R = reflect(-view, n);
    float3 envSpec = EvalEnvIBL(R, n, nv, roughness, clearcoat, F0 * msComp, skyLin, bounceLin, l, lightLin);
    // Subtle grazing sky-rim separation along curved fuselage silhouettes + cold polar night roof rim
    // so dark steel hulls/cabs/roofs remain readable at night without washing out daytime contrast.
    float rimFresnel = pow(1 - nv, 3.0) * (1 - roughness * .58) * (.48 + .52 * smoothstep(-.2, .6, n.y));
    float3 rimLight = lerp(bounceLin, skyLin, upWeight) * (.10 + .20 * metallic + .24 * clearcoat) * rimFresnel * (1 - .7 * Charred);
    float nightMask = saturate(1.0 - dot(lightLin + skyLin, float3(.30, .50, .20)) * 1.15);
    float upperRim = pow(1.0 - nv, 2.1) * smoothstep(-.16, .72, n.y) * (.42 + .58 * saturate(n.y + .30));
    rimLight += float3(.15, .24, .38) * upperRim * nightMask * (1.0 - .65 * Charred) * (.55 + .45 * grounded);
    float3 snowSss = float3(.44, .58, .78) * ((snow + iceCover * .35) * saturate(-dot(n, l) * .45 + .55) * (.10 + .10 * (1 - shadow)) * dot(skyLin + lightLin * .30, float3(.25, .5, .25)));
    float nlWrap = saturate(lerp((dot(n, l) + .12) / 1.12, (dot(n, l) + .36) / 1.36, snow * .65));
    float3 direct = ((1 - f) * diffuseAlb * .3183099 + specular) * lightLin * nlWrap * lerp(.38, 1.0, shadow) * lerp(.82, 1, groundOcclusion);
    // True Multi-Light Spatial PBR: up to 4 nearest Barotrauma LightSources (floodlights, beacons, headlights, flares)
    float3 localDirect = 0;
    [unroll] for (int li = 0; li < 4; li++)
    {
        float pwr = LocalLightCol[li].w;
        if (pwr > .001)
        {
            float3 lv = LocalLightPos[li].xyz - v.WorldPosition;
            float dist = length(lv);
            float att = saturate(1 - dist * LocalLightPos[li].w);
            att = att * att * (.45 + .55 * att) * pwr;
            if (att > .001)
            {
                float3 ld = lv / max(dist, .001);
                float lnl = saturate(dot(n, ld));
                float lnlWrap = saturate(lerp(lnl, (dot(n, ld) + .32) / 1.32, snow * .55));
                float3 lh = normalize(view + ld);
                float lnh = saturate(dot(n, lh)), lvh = saturate(dot(view, lh));
                float ldDen = lnh * lnh * (a2 - 1) + 1;
                float ldD = a2 / max(.001, 3.141593 * ldDen * ldDen);
                float ldG = nv / (nv * (1 - k) + k) * lnl / (lnl * (1 - k) + k);
                float3 ldF = F0 + (1 - F0) * pow(1 - lvh, 5);
                float3 ldSpec = (ldD * ldG * ldF * msComp / max(.004, 4 * lnl * nv)) * (1 - .75 * Charred) * (1 - .80 * saturate(snow * 1.4)) * .85;
                float3 localEnergy = LocalLightCol[li].rgb * (att * lnlWrap);
                localDirect += ((1 - ldF) * diffuseAlb * .3183099 + ldSpec) * localEnergy;
                if (truckSurface && snow > .01)
                {
                    float sparkle = smoothstep(.66, .90, grain) * pow(lnh, 42) * (1 - .64 * snowCrust);
                    localDirect += localEnergy * snow * (.047 * snowAlbedo + sparkle * .28);
                }
            }
        }
    }
    // Pre-LightMap calibrated PBR radiance (zero L^2 double-darkening when Barotrauma multiplies LightMap!)
    float3 color = (diffuseAlb * envDiff * 1.02 + envSpec * .84 + rimLight) * aoColored + direct + localDirect * lerp(.75, 1, aoScalar) + snowSss;
    // Snow-facing panels receive broad, weakly directional return light.
    color += baseLin * (.13 + .15 * saturate(-n.y)) * aoColored;
    float outAlpha = texel.a * Tint.a;
    if (Tint.a < .95 && RotorBlur.w <= .005)
    {
        // Translucent automotive/cab glass: stay clear straight-on so seated crew read sharply,
        // with crisp polar sky/sun Fresnel reflection along curved edges and grazing angles.
        float glassFresnel = .04 + .96 * pow(1 - nv, 4.0);
        float3 glassTint = lerp(float3(.48, .60, .68), baseLin * 1.35 + float3(.16, .22, .26), .35);
        float3 glassRefl = (envSpec * 1.35 + skyLin * (.26 + .55 * glassFresnel) + direct * .85 + localDirect * .45);
        color = glassTint * (ambLin * .38 + skyLin * .24) + glassRefl;
        float specLuma = saturate(dot(glassRefl, float3(.25, .55, .20)) * .32);
        outAlpha = saturate(Tint.a * .68 + glassFresnel * .44 + specLuma * .24);
    }
    color = SoftVehicleFilmic(max(0, color));
    color = lerp(color * 12.92, 1.055 * pow(max(color, 1e-5), 1.0 / 2.4) - .055, step(.0031308, color));
    return float4(color, outAlpha);
}
struct DepthOutput { float4 Position : SV_POSITION; float Depth : TEXCOORD0; float2 UV : TEXCOORD1; float2 PlatePosition : TEXCOORD2; };
DepthOutput DepthVS(Input v)
{
    v = Articulate(v);
    float3 worldNormal = mul(v.Normal, (float3x3)World);
    worldNormal *= rsqrt(max(1e-8, dot(worldNormal,worldNormal)));
    float4 pos = SnowCapOffset(v, worldNormal);
    DepthOutput o; o.Position = mul(pos, WorldViewProjection);
    o.Depth = o.Position.z / max(.00001, o.Position.w); o.UV = v.UV; o.PlatePosition = v.Position.xy; return o;
}
float4 DepthPS(DepthOutput v) : COLOR0
{
    Cutout(tex2D(AlbedoSampler, v.UV).a - .5);
    PlateEdge(v.PlatePosition);
    return float4(v.Depth, v.Depth, v.Depth, 1);
}
technique Surface { pass P0 { VertexShader = compile VS_PROFILE SurfaceVS(); PixelShader = compile PS_PROFILE SurfacePS(); } }
#if OPENGL
technique Rotor { pass P0 { VertexShader = compile VS_PROFILE SurfaceVS(); PixelShader = compile PS_PROFILE RotorPS(); } }
#endif
technique Depth { pass P0 { VertexShader = compile VS_PROFILE DepthVS(); PixelShader = compile PS_PROFILE DepthPS(); } }
