#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float Time;
float3 LowColor;
float3 HighColor;
float Emissive;
float Opacity;
float2 LightDirection;
float RefractStrength;
float ConcussionStrength;

texture SpriteTexture;
sampler SpriteSampler = sampler_state { Texture = <SpriteTexture>; MinFilter = LINEAR; MagFilter = LINEAR; AddressU = CLAMP; AddressV = CLAMP; };

struct In { float4 Position : POSITION0; float4 Color : COLOR0; float2 UV : TEXCOORD0; };
struct Out { float4 Position : SV_POSITION; float4 Color : COLOR0; float2 UV : TEXCOORD0; float Intensity : TEXCOORD1; float2 Screen : TEXCOORD2; };

Out ParticleVS(In v)
{
    Out o;
    o.Intensity = v.Position.z * 4;
    v.Position.z = 0;
    o.Position = mul(v.Position, MatrixTransform);
    o.Screen = o.Position.xy / o.Position.w * float2(.5, -.5) + .5;
    o.Color = v.Color;
    o.UV = v.UV;
    return o;
}

float Hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
float Noise(float2 p)
{
    float2 i = floor(p), f = frac(p);
    f = f * f * (3 - 2 * f);
    return lerp(lerp(Hash(i), Hash(i + float2(1, 0)), f.x), lerp(Hash(i + float2(0, 1)), Hash(i + 1), f.x), f.y);
}
float Fbm(float2 p)
{
    float value = 0;
    [loop] for (int octave = 0; octave < 3; octave++)
    {
        float2 uv = octave == 0 ? p : octave == 1 ? p * 2.03 + 7.1 : p * 4.07 + 19.3;
        float weight = octave == 0 ? .5 : octave == 1 ? .3 : .2;
        value += Noise(uv) * weight;
    }
    return value;
}
float2 Warp(float2 p, float seed, float t)
{
    return float2(Fbm(p * 1.7 + float2(seed, t)), Fbm(p * 1.7 + float2(t, seed) + 11.3)) - .5;
}

float3 Blackbody(float t)
{
    float3 ember = LowColor * saturate(t * 2.2);
    float3 flame = lerp(LowColor, HighColor, smoothstep(.3, .78, t));
    float3 core = lerp(HighColor, float3(1, .95, .85), smoothstep(.9, 1, t) * .6);
    return t < .3 ? ember : t < .8 ? flame : core;
}

float4 Flash(Out v, float2 p)
{
    float r2 = p.x * p.x * .55 + p.y * p.y * 3.2;
    float core = exp(-r2 * 9);
    float halo = exp(-r2 * 2.2) * .45;
    float spikes = pow(saturate(1 - abs(p.y) * 6), 6) * exp(-abs(p.x) * 2.4) * .7;
    float2 inside = saturate(1 - p * p);
    float window = inside.x * inside.x * inside.y;
    float energy = (core + halo + spikes) * window * v.Color.r * v.Intensity;
    float3 color = lerp(LowColor, HighColor, saturate(core * 1.4 + spikes)) * energy * Emissive;
    return float4(color, 1);
}

float4 Flame(Out v, float2 p, float age, float seed)
{
    float t = Time * 1.6;
    float2 w = Warp(p * 1.2, seed * 31, t - age * 3);
    float2 q = p + w * (.55 + age * .5);
    float density = Fbm(q * 2.6 + float2(seed * 17, -t * 1.8));
    float radius = length(q * float2(1, 1.08));
    float body = 1 - smoothstep(.35 + density * .3, 1, radius);
    float heat = saturate(body * (1.15 - age * .85) + (density - .5) * .7);
    heat *= 1 - smoothstep(.75, 1, radius);
    float alpha = smoothstep(.12, .55, heat) * v.Color.r * v.Color.a;
    float3 color = Blackbody(heat) * Emissive * v.Intensity * alpha;
    return float4(color, 1);
}

float4 Smoke(Out v, float2 p, float age, float seed)
{
    float t = Time * .25;

    float tilt = seed * 6.2832;
    float c = cos(tilt), s = sin(tilt);
    float stretch = lerp(1, 1.45, frac(seed * 7.13));
    float2 e = float2(c * p.x - s * p.y, s * p.x + c * p.y) * float2(stretch, 1);
    float2 towardLight = normalize(LightDirection);
    float2 warpTime = float2(seed * 23, t + age * .6);
    float2 coarse = float2(seed * 13, t), fine = float2(t, seed * 5);
    float4 history = 0;
    float2 q = e;
    [loop] for (int band = 0; band < 5; band++)
    {
        if (band == 2) q = e + (history.zw - .5) * (.6 + age * .45);
        float2 coord = band == 0 ? e * 1.7 + warpTime :
                       band == 1 ? e * 1.7 + warpTime.yx + 11.3 :
                       band == 2 ? q * 3.1 + coarse :
                       band == 3 ? q * 7.3 + fine :
                                   (q + towardLight * .22) * 2.1 + coarse;
        history = float4(history.yzw, Fbm(coord));
    }
    float density = history.y * .7 + history.z * .3, occluder = history.w;
    float angle = atan2(q.y, q.x);
    float lobes = 3 + floor(frac(seed * 3.71) * 3);
    float rim = .7 + .13 * sin(angle * lobes + seed * 40) + .12 * (Noise(float2(angle * 1.9 + seed * 31, seed * 7)) - .5);
    float radius = length(q) / rim;
    float shape = 1 - smoothstep(.2 + density * .55, 1, radius);

    shape *= saturate((density - smoothstep(.2, 1, age) * .5) * 2.4 + .2);
    shape *= 1 - smoothstep(.82, 1, length(p));
    float3 normal = normalize(float3(q * .9, sqrt(saturate(1 - dot(q, q) * .6))));
    float lambert = saturate(dot(normal.xy, -towardLight) * .5 + .55);
    float shade = saturate(lambert * (1.05 - saturate(occluder - density + .25) * .9));
    float3 color = lerp(LowColor, HighColor, shade);
    color += float3(1, .42, .12) * Emissive * exp(-age * 18) * density;
    float alpha = saturate(shape * (.55 + density * .7)) * Opacity * v.Color.r * v.Color.a * saturate(v.Intensity);
    return float4(color, alpha);
}

float4 Spark(Out v, float2 p)
{
    float along = v.UV.x;
    float width = exp(-p.y * p.y * 14);
    float tail = smoothstep(0, .75, along) * (1 - smoothstep(.92, 1, along));
    float energy = width * tail * v.Color.r * v.Intensity;
    float3 color = lerp(LowColor, HighColor, along) * Emissive * energy;
    return float4(color, 1);
}

float4 Debris(Out v, float2 p, float seed)
{
    float angle = atan2(p.y, p.x);
    float edge = .55 + Noise(float2(angle * 1.6 + seed * 40, seed * 9)) * .4;
    float r = length(p);
    float mask = 1 - smoothstep(edge - .08, edge, r);
    float lit = saturate(.55 + dot(normalize(p + .001), -normalize(LightDirection)) * .35 * (r / edge));
    float3 color = lerp(LowColor, HighColor, lit);
    return float4(color, mask * v.Color.r * Opacity);
}

float4 Refracted(float2 screen, float2 offset, float mask)
{
    float2 spread = offset * length(offset) * 30;
    float3 color = float3(tex2D(SpriteSampler, screen + offset + spread).r, tex2D(SpriteSampler, screen + offset).g,
        tex2D(SpriteSampler, screen + offset - spread).b);
    return float4(color, saturate(mask));
}

float4 Shock(Out v, float2 p, float age, float seed)
{
    float r = length(p);
    float2 direction = r > .001 ? p / r : float2(0, 0);
    float medium = Noise(direction * 3.7 + seed * 61);
    float ring = .78 + (medium - .5) * .11 * age;
    float width = .05 + age * .08;
    float g = (r - ring) / width;
    float profile = -g * exp(-g * g) * lerp(.25, .85, medium);
    float2 offset = direction * profile * RefractStrength * v.Color.r * v.Intensity;
    return Refracted(v.Screen, offset, saturate(abs(profile)) * (1 - smoothstep(.9, 1, r)));
}

float4 Haze(Out v, float2 p, float age, float seed)
{
    float t = Time * 1.3;
    float2 q = p * 2.4 + float2(seed * 37, -t * 2.2);
    float e = .08;
    float n = Fbm(q);
    float2 gradient = float2(Fbm(q + float2(e, 0)) - n, Fbm(q + float2(0, e)) - n) / e;
    float mask = (1 - smoothstep(.25, 1, length(p * float2(1.4, 1)))) * v.Color.r;
    return Refracted(v.Screen, gradient * mask * RefractStrength * .25 * v.Intensity, mask);
}

float4 ParticlePS(Out v) : COLOR0 { return Flash(v, v.UV * 2 - 1); }
float4 FlamePS(Out v) : COLOR0 { return Flame(v, v.UV * 2 - 1, v.Color.b, v.Color.g); }
float4 SmokePS(Out v) : COLOR0 { return Smoke(v, v.UV * 2 - 1, v.Color.b, v.Color.g); }
float4 SparkPS(Out v) : COLOR0 { return Spark(v, v.UV * 2 - 1); }
float4 DebrisPS(Out v) : COLOR0 { return Debris(v, v.UV * 2 - 1, v.Color.g); }
float4 ShockPS(Out v) : COLOR0 { return Shock(v, v.UV * 2 - 1, v.Color.b, v.Color.g); }
float4 HazePS(Out v) : COLOR0 { return Haze(v, v.UV * 2 - 1, v.Color.b, v.Color.g); }

float4 ResolvePS(Out v) : COLOR0
{
    float4 pixel = tex2D(SpriteSampler, v.UV);
    return float4(pixel.rgb / max(.001, pixel.a), pixel.a);
}

float4 ConcussionPS(Out v) : COLOR0
{
    float2 d = v.UV - .5;
    float k = saturate(ConcussionStrength);
    float t = Time;

    float2 wobble = float2(sin(v.UV.y * 22 + t * 3.1), cos(v.UV.x * 19 + t * 2.7)) * k * .0032;
    float2 uv = v.UV + wobble;

    float2 blur = d * k * .014 * (1 + dot(d, d) * 4);
    float3 sum = 0;
    [unroll] for (int i = -2; i <= 2; i++)
    {
        float2 at = uv - blur * i;
        float2 shift = d * k * .022 * (1 + dot(d, d) * 5);
        sum += float3(tex2D(SpriteSampler, at + shift).r, tex2D(SpriteSampler, at).g, tex2D(SpriteSampler, at - shift).b);
    }
    float3 color = sum / 5;
    float gray = dot(color, float3(.299, .587, .114));
    color = lerp(color, gray.xxx * float3(1, .98, .94), k * .65);

    float pulse = .5 + .5 * sin(t * 6.4);
    color = lerp(color, float3(1, .97, .9), saturate((k - .78) * 3.2) * .72);
    float tunnel = smoothstep(.16 + .14 * (1 - k), .78, length(d * float2(1.15, 1)));
    color *= 1 - tunnel * k * (.82 + .12 * pulse);
    return float4(color, 1);
}

technique Particle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE ParticlePS(); } }
technique Concussion { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE ConcussionPS(); } }
technique Resolve { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE ResolvePS(); } }
technique FlameParticle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE FlamePS(); } }
technique SmokeParticle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE SmokePS(); } }
technique SparkParticle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE SparkPS(); } }
technique DebrisParticle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE DebrisPS(); } }
technique ShockParticle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE ShockPS(); } }
technique HazeParticle { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE HazePS(); } }

float4 TruckFlowPS(Out v) : COLOR0
{
    float life = v.Color.b, soot = v.Color.g;
    float snow = 1 - step(.25, abs(v.Color.a - .5));
    float dirt = step(.75, v.Color.a);
    float lateral = v.UV.x / max(.001, v.Intensity);
    float2 q = float2(lateral * (.78 + v.Intensity * 1.15), v.UV.y);

    // Multi-scale curl/vorticity advection + domain warping to break up ribbon silhouettes
    float n1 = Noise(q * 1.25 + float2(life * 1.3, -life * 1.1)) - .5;
    float n2 = Noise(q.yx * 2.15 + float2(9.4 - life * 1.7, life * 2.2)) - .5;
    float2 curl = float2(n2, -n1) * (.72 + life * .95);
    float2 warped = q + curl + float2(n1, n2) * (.32 + life * .42);

    float billow = Fbm(warped * 2.25 + float2(.85 * life, -.45 * life));
    float billowUp = Fbm(warped * 2.25 + float2(.85 * life - .10, -.45 * life - .26));
    float fine = Noise(warped * 5.2 + float2(-life * 2.4, life * 1.6));

    // Eroded turbulent lateral profile (eliminates straight horizontal bar edges)
    float d = abs(lateral + .52 * n1 + .26 * n2);
    float core = (1 - smoothstep(.18, .98, abs(lateral))) * exp2(-2.9 * d * d);
    float erode = smoothstep(.14 + .26 * life, .82, billow + .24 * fine + .18 * n2);
    float density = core * erode * v.Color.r;
    clip(density - .004);

    // Volumetric density-gradient lighting: bright sky/headlight-lit top edge + shadowed underside
    float gradLit = saturate(.46 + (billow - billowUp) * 2.1 + .28 * (fine - .45) - .24 * lateral);

    // Frosty diesel exhaust: pale condensed winter vapor on lit crown, cool charcoal soot core under load
    float3 exhaustShadow = lerp(float3(.42, .47, .53), float3(.15, .165, .19), soot);
    float3 exhaustLit = lerp(float3(.88, .92, .96), float3(.48, .51, .55), soot * .78);
    float3 exhaustTint = lerp(exhaustShadow, exhaustLit, gradLit);

    // Snow powder spray: cool arctic blue-grey underside -> crisp lit polar white crown
    float3 snowTint = lerp(float3(.64, .74, .85), float3(.97, .985, 1.0), saturate(.22 + .78 * gradLit));
    float3 dirtTint = lerp(float3(.34, .27, .19), float3(.60, .50, .38), gradLit);

    float3 tint = lerp(exhaustTint, snowTint, snow);
    tint = lerp(tint, dirtTint, dirt);
    float gain = lerp(2.15, 2.75, snow);
    float alpha = saturate((1 - exp2(-gain * density)) * lerp(.84, .82, snow));
    return float4(tint, alpha);
}

float4 TruckLightBeamPS(Out v) : COLOR0
{
    float x = saturate(v.UV.x);
    float y = v.UV.y * 2.0 - 1.0;
    float absY = abs(y);

    // Real dipped-beam halogen profile: soft top cutoff, broad warm lower spread into snow, zero laser core
    float topCutoff = 1.0 - smoothstep(.18, .92, -y);
    float bottomSpread = 1.0 - smoothstep(.42, 1.0, y);
    float radial = exp2(-1.15 * y * y) * topCutoff * bottomSpread;
    float nearFade = smoothstep(0.0, .11, x);
    float axial = pow(1.0 - x, 1.45) / (.78 + 1.35 * x);

    // Frosty air / blowing snow suspension illuminated inside the volumetric cone
    float2 drift = float2(Time * (.45 + abs(LightDirection.x) * .9), Time * .55);
    float2 p1 = float2(x * 3.8, y * (1.2 + x * 2.6)) - drift * .45;
    float2 p2 = float2(x * 8.5, y * (2.4 + x * 4.8)) + float2(-drift.x * 1.15, drift.y * .95);
    float mist = Fbm(p1);
    float flakes = Noise(p2) * Noise(p2 * 1.9 + 4.3);
    float scatter = saturate(v.Intensity);
    float suspension = (.68 + .32 * mist) * (1.0 + scatter * (.42 * mist + .55 * smoothstep(.28, .75, flakes)));

    // Subtle ground-skimming snow bounce along lower edge of beam
    float groundBounce = smoothstep(.10, .85, y) * (1.0 - smoothstep(.75, 1.0, absY)) * .22 * (1.0 - x * .55);
    float energy = (radial * suspension + groundBounce) * nearFade * axial * v.Color.a;
    clip(energy - .002);
    return float4(v.Color.rgb * energy, 0.0);
}

float4 TruckLampLensPS(Out v) : COLOR0
{
    float2 p = v.UV * 2.0 - 1.0;
    float r2 = dot(p, p);
    clip(1.0 - r2);
    float r = sqrt(r2);
    float isTail = step(.5, v.Intensity);

    // Crisp mounted glass lens core + soft physical atmospheric halo (never a blurry airbrush dot)
    float lens = smoothstep(.22, .06, r);
    float innerHalo = exp2(-11.5 * r2) * .65;
    float outerHalo = exp2(-3.6 * r2) * (1.0 - smoothstep(.45, 1.0, r)) * .26;
    float flare = exp2(-5.5 * abs(p.x) - 24.0 * abs(p.y)) * (1.0 - isTail * .65) * .35;
    float glow = (lens * 1.15 + innerHalo + outerHalo + flare) * v.Color.a;

    float3 coreColor = lerp(float3(1.0, .98, .92), float3(1.0, .42, .22), isTail);
    float3 col = lerp(v.Color.rgb, coreColor, saturate(lens * .85));
    return float4(col * glow, 0.0);
}

technique TruckFlow { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE TruckFlowPS(); } }
technique TruckLightBeam { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE TruckLightBeamPS(); } }
technique TruckLampLens { pass P0 { VertexShader = compile VS_PROFILE ParticleVS(); PixelShader = compile PS_PROFILE TruckLampLensPS(); } }
