#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float4 SunMoon;
float4 Rayleigh;
float4 Mie;
float4 Observer;
float4 Conditions;
float4 Motion;
float4 Crystals;
float4 Emission;
float4 Ambient;
float4 Sunlight;
float4 View;
float4 Ozone;
float4 Haze;
float2 AtmosphereSize;
texture Texture;
sampler TextureSampler = sampler_state {
    Texture = <Texture>;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

static const float EarthRadius = 6360.0;
static const float AtmosphereRadius = 6420.0;
static const float PI = 3.14159265;

float3 Direction(float azimuth, float elevation) {
    return float3(sin(azimuth) * cos(elevation), sin(elevation), cos(azimuth) * cos(elevation));
}

struct Input { float4 Position : POSITION0; float4 Color : COLOR0; float2 Uv : TEXCOORD0; };
struct Output {
    float4 Position : SV_POSITION;
    float4 Color : COLOR0;
    float2 Uv : TEXCOORD0;
#if OPENGL
    float3 sun : TEXCOORD1;
    float3 moon : TEXCOORD2;
#endif
};
Output VS(Input input) {
    Output output;
    output.Position = mul(input.Position, MatrixTransform);
    output.Color = input.Color;
    output.Uv = input.Uv;
#if OPENGL
    output.sun = Direction(SunMoon.x, SunMoon.y);
    output.moon = Direction(SunMoon.z, SunMoon.w);
#endif
    return output;
}

float hash21(float2 p) {
    float3 q = frac(float3(p.x, p.y, p.x) * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}
float noise(float2 p) {
    float2 i = floor(p), f = frac(p), u = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(hash21(i), hash21(i + float2(1, 0)), u.x),
                lerp(hash21(i + float2(0, 1)), hash21(i + float2(1, 1)), u.x), u.y);
}
float fbm(float2 p) {
    float v = 0, a = 0.5;
    for (int i = 0; i < 5; i++) {
        v += a * noise(p);
        p = float2(0.8 * p.x - 0.6 * p.y, 0.6 * p.x + 0.8 * p.y) * 2.03 + float2(17.1, 9.3);
        a *= 0.5;
    }
    return v;
}
float fbm3(float2 p) {
    float v = 0, a = 0.52;
    for (int i = 0; i < 3; i++) {
        v += a * noise(p);
        p = float2(0.8 * p.x - 0.6 * p.y, 0.6 * p.x + 0.8 * p.y) * 2.07 + float2(11.3, 5.7);
        a *= 0.48;
    }
    return v;
}
float2 Sphere(float3 o, float3 d, float r) {
    float b = dot(o, d), c = dot(o, o) - r * r, h = b * b - c;
    float radius = sqrt(max(0, h));
    return lerp(float2(-1, -1), float2(-b - radius, -b + radius), step(0, h));
}

float3 OpticalDepth(float3 p, float ds) {
    float h = max(0, length(p) - EarthRadius);
    return ds * float3(exp(-h / Rayleigh.w), exp(-h / Mie.y), saturate(1 - abs(h - 25) / 15));
}
float3 Attenuation(float3 depth) {
    return exp(-(Rayleigh.xyz * depth.x + 1.1 * Mie.x * depth.y + Ozone.xyz * depth.z));
}
float3 Scatter(float3 rd, float3 sd, out float3 transmit) {
    float3 ro = float3(0, EarthRadius + Observer.x, 0);
    float far = Sphere(ro, rd, AtmosphereRadius).y;
    float2 ground = Sphere(ro, rd, EarthRadius);
    if (ground.x > 0) far = ground.x;
    float stepLen = far / 8.0;
    float3 depth = 0, sumR = 0, sumM = 0;
    [loop] for (int i = 0; i < 8; i++) {
        float3 p = ro + rd * (stepLen * (i + 0.5));
        float3 segment = OpticalDepth(p, stepLen);
        depth += segment;
        if (Sphere(p, sd, EarthRadius).x <= 0) {
            float path = Sphere(p, sd, AtmosphereRadius).y;
            float lightStep = path / 4.0;
            float3 sunDepth = 0;
            [loop] for (int j = 0; j < 4; j++) {
                sunDepth += OpticalDepth(p + sd * (lightStep * (j + 0.5)), lightStep);
            }
            float3 weight = Attenuation(depth + sunDepth);
            sumR += weight * segment.x;
            sumM += weight * segment.y;
        }
    }
    transmit = Attenuation(depth);
    float mu = dot(rd, sd), g = Mie.z;
    float phaseR = 3.0 / (16.0 * PI) * (1 + mu * mu);
    float phaseM = 3.0 / (8.0 * PI) * (1 - g * g) * (1 + mu * mu) / ((2 + g * g) * pow(max(1 + g * g - 2 * g * mu, 1e-4), 1.5));
    return Mie.w * (sumR * Rayleigh.xyz * phaseR + sumM * Mie.x * phaseM);
}
float square(float x) { return x * x; }
float3 Expose(float3 radiance) {
    // Rich filmic exposure preserving deep cerulean zenith and warm golden horizon glow.
    float3 x = max(0, radiance * Observer.y);
    float3 mapped = (x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14);
    return pow(saturate(mapped), 1.0 / 2.2);
}

// Hue-preserving linear-below-knee shoulder for LightMap*2 pre-compensation:
// Exact 1:1 identity below 0.86 (zero twilight/day crush!), smooth C1 roll-off in [0.86..1.0].
float3 SoftShoulder(float3 lifted) {
    float3 c = max(0, lifted);
    float peak = max(c.r, max(c.g, c.b));
    const float knee = 0.86;
    if (peak <= knee) return c;
    float w = 1.0 - knee;
    float mapped = knee + w * (1.0 - exp(-(peak - knee) / w));
    return c * (mapped / max(peak, 1e-5));
}

float4 AtmospherePS(Output input) : COLOR0 {
    float halfWidth = AtmosphereSize.x * 0.5;
    float x = frac(input.Uv.x * 2) * halfWidth - 0.5;
    float horizontal = saturate(x / (halfWidth - 1));
    float vertical = saturate((input.Uv.y * AtmosphereSize.y - 0.5) / (AtmosphereSize.y - 1));
    float elevation = (1 - vertical) * (1 - vertical) * 1.5;
    float3 transmit;
#if OPENGL
    float3 solarDirection = input.sun;
#else
    float3 solarDirection = Direction(SunMoon.x, SunMoon.y);
#endif
    float3 radiance = Scatter(Direction((horizontal - 0.5) * 6.2831853, elevation), solarDirection, transmit);
#if OPENGL
    float2 cell = floor(input.Uv * AtmosphereSize);
    cell -= step(AtmosphereSize - 1, cell) * (AtmosphereSize - 1);
    float field = hash21(cell);
#else
    float field = 1;
#endif
    return float4(input.Uv.x < 0.5 ? radiance : transmit, field);
}

float3 Atmosphere(float azimuth, float elevation, out float3 transmit) {
    float2 q = float2(saturate(frac(azimuth / 6.2831853 + 0.5)), 1 - sqrt(saturate(max(0, elevation) / 1.5)));
    float2 uv = (q * float2(AtmosphereSize.x * 0.5 - 1, AtmosphereSize.y - 1) + 0.5) / AtmosphereSize;
    transmit = tex2D(TextureSampler, uv + float2(0.5, 0)).rgb;
    return tex2D(TextureSampler, uv).rgb;
}

#if OPENGL
float Field(float2 p) {
    float2 texel = 1.0 / AtmosphereSize;
    float2 uv = frac(p) * (1.0 - texel) + 0.5 * texel;
    return tex2Dlod(TextureSampler, float4(uv, 0, 0)).a;
}
float4 PS(Output input) : COLOR0 {
    float2 angles = float2(View.w, View.z) + (input.Uv - 0.5) * float2(View.x, -View.y);
    float az = angles.x, el = clamp(angles.y, -1.5, 1.5);
    float3 rd = Direction(az, el), sd = input.sun;
    float3 transmit;
    // Continuous across el = 0: never branch into a sharp horizon cut!
    float3 sky = Atmosphere(az, max(el, 0.0005), transmit);
    float above = smoothstep(-0.045, 0.055, el);
    float cloud = saturate(Conditions.x), night = Conditions.y;
    float mu = dot(rd, sd);
    float sunCos = saturate(mu);
    float sun2 = dot(rd - sd, rd - sd);

    // 3D perspective-projected polar stratocumulus with 2-tap directional sun self-shadowing.
    float2 p = (rd.xz / (max(0.0, rd.y) + 0.13) * 2.2 + Motion.yz * 1.4) * float2(0.0014, 0.009);
    float2 warp = (Field(p * 0.51 + 0.1) - 0.5) * float2(0.0035, -0.018);
    float fBase = 0.54 * Field(p + warp) + 0.30 * Field(p * 2.15 + 0.22 - warp) + 0.16 * Field(p * 4.55);
    // Sample slightly toward sun direction for self-shadowing relief!
    float2 sunStep = sd.xz * float2(0.0016, 0.010);
    float fSun = 0.62 * Field(p + warp + sunStep) + 0.38 * Field(p * 2.15 + 0.22 + sunStep);

    float thresh = lerp(0.76, 0.28, cloud);
    float density = saturate((fBase - thresh) * lerp(2.6, 1.85, cloud)) * smoothstep(0.06, 0.24, cloud);
    float dSun = saturate((fSun - thresh) * 2.1) * cloud;
    float tau = density * (0.75 + 2.8 * cloud);
    float through = exp(-tau);
    float sunLit = exp(-dSun * 2.3) * (0.35 + 0.65 * (1.0 - exp(-tau * 2.2)));
    float forward = 0.065 / max(0.11, 1.15 - sunCos);
    float3 cloudDark = Ambient.rgb * float3(0.46, 0.54, 0.68) * (0.72 + 0.28 * saturate(el * 2.4));
    float3 cloudRim = Sunlight.rgb * (max(0.0, sd.y) + 0.06) * (0.22 + forward * (1.1 - 0.55 * cloud)) * sunLit;
    float3 overcast = lerp(cloudDark, Ambient.rgb * float3(1.12, 1.16, 1.22), 0.35 + 0.45 * sunLit) + cloudRim;
    sky = lerp(sky, overcast, above * (1.0 - through) * smoothstep(-0.02, 0.12, el));

    // Smooth polar twilight Belt-of-Venus & low-sun amber horizon curve (full dynamic range, no 8-bit clipping).
    float lowSun = smoothstep(-0.14, 0.04, SunMoon.y) * (1.0 - smoothstep(0.06, 0.30, SunMoon.y));
    float twilightBand = exp(-abs(el - 0.03) * 8.5) * lowSun * (1.0 - 0.55 * cloud);
    float3 twilightTint = lerp(float3(0.32, 0.18, 0.36), float3(0.86, 0.44, 0.18), saturate(0.35 + 0.65 * sunCos));
    sky += twilightTint * twilightBand * 0.42;

    // Smooth glacial ice-blink below horizon (seamless brightness match, no dark trough at character boots).
    float3 groundMist = Ambient.rgb * float3(0.74, 0.81, 0.90) + Sunlight.rgb * max(0.0, sd.y) * 0.08;
    sky = lerp(groundMist, sky, above);

    // Calibrated altitude-stratified storm haze (0 in clear frost -> crisp Arctic sky!;
    // in heavy blizzards converges upper overcast to Haze.yzw so sky and fog share one luminance).
    float elevFade = lerp(1.0, 0.22, smoothstep(0.0, 0.42, max(el, 0.0)));
    float stormOvercast = smoothstep(0.6, 2.8, Haze.x);
    float haze = exp(-min(Haze.x, 4.5) * lerp(elevFade, 1.0, stormOvercast * 0.65) / max(0.32, 0.32 + 3.6 * max(0.0, rd.y)));
    float veil = saturate(1.0 - haze) * lerp(lerp(0.76, 0.90, stormOvercast), lerp(0.24, 0.84, stormOvercast), smoothstep(0.02, 0.36, max(el, 0.0)));
    float sunGlow = pow(sunCos, 5.0) * (1.0 - night);
    float3 hazeColor = Haze.yzw * lerp(float3(0.72, 0.80, 0.92), float3(0.96, 0.94, 0.91), saturate(exp(-max(el, 0.0) * 3.5) * 0.65 + sunGlow * 0.6));
    float3 color = lerp(Expose(sky), hazeColor, veil);

    // Broad distant Antarctic ice-shelf horizon silhouette (gentle scale cue, subtle at night).
    float farH = 0.008 + 0.014 * Field(float2(az * 0.014 + 0.11, 0.27)) + 0.005 * Field(float2(az * 0.036, 0.58));
    float nearH = 0.002 + 0.009 * Field(float2(az * 0.022 + 0.63, 0.41)) + 0.004 * Field(float2(az * 0.052, 0.77));
    float farMask = smoothstep(farH + 0.014, farH - 0.008, el) * smoothstep(-0.08, -0.006, el);
    float nearMask = smoothstep(nearH + 0.010, nearH - 0.006, el) * smoothstep(-0.09, -0.008, el);
    float ridgeVis = (1.0 - 0.86 * night) * (1.0 - 0.68 * veil);
    float3 farCol = lerp(hazeColor * float3(0.76, 0.83, 0.93), hazeColor * 0.96, saturate(veil * 0.75 + 0.28));
    float3 nearCol = lerp(hazeColor * float3(0.66, 0.75, 0.87), hazeColor * 0.92, saturate(veil * 0.70 + 0.18));
    color = lerp(color, farCol, farMask * 0.28 * ridgeVis);
    color = lerp(color, nearCol, nearMask * 0.34 * ridgeVis);

    float clear = above * through * haze;
    float discLight = clear * (1 - smoothstep(.000017, .000034, sun2)) * smoothstep(0, .01, sd.y);
    float halo = exp(-square((sun2 - .1456) * 94)) + .7 * exp(-abs(az - SunMoon.x) * 145 - abs(el - SunMoon.y) * 10);
    color += float3(1, .89, .73) * (.11 * (Crystals.x + 0.25 * (1.0 - cloud)) * halo * clear * saturate(25 * sd.y));

    float2 star = (angles + float2(Observer.w, 0)) * Crystals.z;
    float seed = Field((floor(star) + 17) / (AtmosphereSize - 1));
    float2 q = frac(star) - .18 - .64 * frac(seed * float2(59, 127));
    float spot = saturate(1 - 37 * dot(q, q));
    float stars = saturate((seed - .94) * 18) * spot;
    float folds = Field(float2(az * .006 + Motion.x * .00002, .05));
    float ray = Field(float2(az * .17 + Motion.x * .00001, .24));
    float altitude = el - .27 - .19 * (folds - .5);
    float ribbon = exp(-square(altitude * 18));
    float3 aurora = ribbon * float3(.14, .85, .56) + exp(-square((altitude - .12) * 9)) * float3(.42, .22, .58);
    color += night * clear * (stars + aurora * (Conditions.z * ray * 0.85));

    float3 md = input.moon;
    float moon2 = dot(rd - md, rd - md);
    float3 limb = sd - md * dot(sd, md);
    float k = 2 * Motion.w - 1;
    float z = sqrt(saturate(1 - moon2 / 0.00002025));
    float side = dot(rd - md, limb) * rsqrt(max(.0000001, dot(limb, limb))) / .0045;
    float phase = smoothstep(-.06, .06, side * sqrt(saturate(1 - k * k)) + k * z);
    float moon = phase * (1 - smoothstep(.000014, .000026, moon2));
    color += night * clear * (moon + .05 * Motion.w * exp(-moon2 * 145)) * float3(.85, .90, 1);
    color += night * float3(.014, .022, .048) * (1 - .55 * cloud);

    float3 mapped = SoftShoulder(color * Emission.rgb);
    mapped = lerp(mapped, float3(1, .987, .930), discLight);
    float dither = frac(52.9829189 * frac(dot(floor(input.Uv * float2(1920, 1080)), float2(.06711056, .00583715))));
    return float4(saturate(mapped + (dither - .5) / 255), 1);
}
#else
float CloudField(float2 cp, float cover) {
    float2 warp = float2(fbm3(cp * 0.12 + 3.1), fbm3(cp * 0.12 + 7.7)) * 2.8;
    float billows = fbm(cp * 0.19 + warp * 0.85);
    float streaks = fbm3(float2(cp.x * 0.075, cp.y * 0.52) + warp * 0.35);
    float shape = lerp(billows, streaks, 0.30);
    // Keep genuine sculpting and bright breaks at high cover; stay clean and cloud-free in clear frost (<0.06).
    float lowCut = lerp(0.76, 0.24, cover);
    float d = saturate((shape - lowCut) / max(0.22, 0.86 - lowCut));
    return d * d * (3.0 - 2.0 * d) * smoothstep(0.06, 0.24, cover);
}

float4 PS(Output input) : COLOR0 {
    float2 uv = input.Uv;
    float time = Motion.x;
    float az = View.w + (uv.x - 0.5) * View.x;
    float el = clamp(View.z + (0.5 - uv.y) * View.y, -1.5, 1.5);
    float3 rd = Direction(az, el), sd = Direction(SunMoon.x, SunMoon.y), md = Direction(SunMoon.z, SunMoon.w);
    float cloud = saturate(Conditions.x), night = Conditions.y, aurora = Conditions.z;

    float3 transmit = 1;
    // Continuous atmospheric LUT across el = 0 (no razor-sharp horizon cut!).
    float3 radiance = Atmosphere(az, max(el, 0.0005), transmit);
    float above = smoothstep(-0.055, 0.055, el);
    float3 sunLight = Sunlight.rgb;
    float mu = dot(rd, sd);
    float sunCos = saturate(mu);
    float sunAngle = acos(clamp(mu, -1, 1));
    float3 skyUp = Ambient.rgb;

    float thickness = 0, cloudAlpha = 0;
    float3 cloudy = 0;
    float cover = saturate(cloud * 1.02);
    [branch] if (cover > 0.06 && above > 0.001) {
        // World-anchored perspective cloud plane (pure rd + wind Motion.yz — zero double View.w pan drift!).
        float invY = 1.0 / (max(rd.y, 0.0) + 0.16);
        float2 cp = float2(rd.x, rd.z) * (2.6 * invY) + float2(Motion.y * 1.35, Motion.z * 1.35);
        float density = CloudField(cp, cover);

        // 2-tap directional self-shadowing toward active celestial light (sun by day, moon by night)
        float2 lightXZ = lerp(sd.xz, md.xz, night);
        float2 sunOffset = normalize(lightXZ + float2(1e-4, 0)) * 0.55;
        float dSun1 = CloudField(cp + sunOffset, cover);
        float dSun2 = CloudField(cp + sunOffset * 2.1, cover);
        float sunOptical = (dSun1 * 0.65 + dSun2 * 0.35) * (0.85 + 2.2 * cover);

        // High windswept ice-cirrus wisps above the storm deck (fades smoothly to 0 in clear night).
        float2 cirrusUv = float2(rd.x, rd.z) * (4.4 / (max(rd.y, 0.0) + 0.18)) + float2(Motion.y * 0.55, Motion.z * 0.45);
        float cirrus = smoothstep(0.56, 0.88, fbm3(float2(cirrusUv.x * 0.14, cirrusUv.y * 0.55))) * smoothstep(0.08, 0.28, cover);

        thickness = density * (0.65 + 2.85 * cover) + cirrus * 0.18 * (1.0 - 0.5 * cover);
        cloudAlpha = (1.0 - exp(-thickness * 2.15)) * smoothstep(-0.02, 0.10, el);

        // Dual-lobe Henyey-Greenstein silver lining + beer-powder scatter.
        float g1 = 0.72, g2 = -0.25;
        float hg1 = (1.0 - g1 * g1) / pow(max(1.0 + g1 * g1 - 2.0 * g1 * mu, 1e-4), 1.5);
        float hg2 = (1.0 - g2 * g2) / pow(max(1.0 + g2 * g2 - 2.0 * g2 * mu, 1e-4), 1.5);
        float phase = 0.042 * (0.72 * hg1 + 0.28 * hg2);

        float beer = exp(-sunOptical * 1.65);
        float powder = 1.0 - exp(-thickness * 2.6);
        float sunPower = max(0.0, sd.y) + 0.04 * (1.0 - night);
        float moonPower = max(0.0, md.y) * Motion.w * night;

        // Deep arctic slate-blue storm bellies contrasting against luminous silver-amber sunlit tops (dark at night).
        float3 baseDark = skyUp * float3(0.40, 0.50, 0.68) * (0.78 + 0.32 * saturate(el * 2.2)) * lerp(1.0, 0.35, night);
        float3 baseBright = skyUp * float3(1.18, 1.24, 1.32) * lerp(1.0, 0.42, night) + float3(0.04, 0.05, 0.07) * sunPower;
        float3 sunDirect = sunLight * sunPower * (0.14 + phase * (1.25 - 0.45 * cover)) * beer * (0.38 + 0.62 * powder);
        float3 moonDirect = float3(0.28, 0.38, 0.58) * moonPower * 0.09 * beer * (0.4 + 0.6 * powder);
        cloudy = lerp(baseDark, baseBright, saturate(0.26 + 0.54 * beer + 0.24 * cirrus * (1.0 - density))) + sunDirect + moonDirect;

        float distHaze = 1.0 - exp(-invY * 0.055);
        cloudy = lerp(cloudy, radiance * 0.92 + skyUp * 0.16 * (1.0 - 0.7 * night), distHaze * 0.55);
    }

    float disc = 1.0 - smoothstep(0.0042, 0.0058, sunAngle);
    float limb = sqrt(saturate(1.0 - square(sunAngle / 0.0047)));
    float sunAtten = exp(-thickness * 2.4);
    radiance += sunLight * (110.0 * disc * (0.6 + 0.4 * limb) + 0.42 * exp(-sunAngle / 0.016) + 0.09 * exp(-sunAngle / 0.09)) * sunAtten * above;

    float dust = (Crystals.x + 0.18 * (1.0 - cover)) * (1.0 - cover * 0.65);
    float ring = exp(-square((sunAngle - 0.384) / 0.013));
    float inner = exp(-square((sunAngle - 0.376) / 0.008));
    float dogAzimuth = 0.384 / max(cos(SunMoon.y), 0.3);
    float dogs = exp(-square((abs(az - SunMoon.x) - dogAzimuth) / 0.022)) * exp(-square((el - SunMoon.y) / 0.028));
    float pillar = exp(-square((az - SunMoon.x) * cos(el) / 0.009)) * exp(-abs(el - SunMoon.y) * 8.5) * saturate(1.0 - SunMoon.y * 4.5);
    float3 halo = (float3(1.0, 0.82, 0.62) * inner + float3(0.85, 0.95, 1.0) * ring + float3(1.0, 0.9, 0.78) * dogs * 2.5 + float3(1.0, 0.85, 0.65) * pillar * 1.5) * sunLight * 0.0045 * dust * above;
    radiance = lerp(radiance, cloudy, cloudAlpha) + halo;

    // Polar twilight Belt-of-Venus & low-sun warm amber horizon glow (full dynamic range emissive sky).
    float lowSun = smoothstep(-0.14, 0.04, SunMoon.y) * (1.0 - smoothstep(0.06, 0.30, SunMoon.y));
    float twilightBand = exp(-abs(el - 0.03) * 8.5) * lowSun * (1.0 - 0.55 * cover);
    float3 twilightTint = lerp(float3(0.34, 0.18, 0.38), float3(0.88, 0.44, 0.18), saturate(0.35 + 0.65 * sunCos));
    radiance += twilightTint * twilightBand * 0.44 * above;

    // Continuous glacial ice-sheet reflection below el = 0 (seamless horizon match, no dark trough at character boots!).
    float3 belowHorizon = skyUp * float3(0.74, 0.82, 0.91) + sunLight * max(0.0, sd.y) * 0.06;
    radiance = lerp(belowHorizon, radiance, above);

    // Calibrated altitude-stratified & sun-anisotropic aerial perspective (0 in clear frost -> crisp sky!;
    // in heavy blizzards converges upper storm overcast to Haze.yzw so sky and fog match seamlessly).
    float elevDecay = lerp(1.0, 0.22, smoothstep(0.0, 0.42, max(el, 0.0)));
    float stormOvercast = smoothstep(0.6, 2.8, Haze.x);
    float airMass = el > 0 ? 1.0 / max(sin(el) * 3.8 + 0.32, 0.32) : lerp(2.8, 1.15, smoothstep(0.0, 0.18, -el));
    float veil = (1.0 - exp(-min(Haze.x, 4.5) * airMass * lerp(elevDecay, 1.0, stormOvercast * 0.65)))
               * lerp(lerp(0.76, 0.90, stormOvercast), lerp(0.24, 0.84, stormOvercast), smoothstep(0.02, 0.36, max(el, 0.0)));
    float sunHorizonGlow = pow(sunCos, 4.0) * exp(-abs(el - max(0.0, SunMoon.y)) * 5.0) * (1.0 - night);
    float3 hazeGrad = Haze.yzw * lerp(float3(0.70, 0.79, 0.92), float3(0.96, 0.94, 0.91), exp(-max(el, 0.0) * 3.4));
    hazeGrad += float3(0.18, 0.11, 0.06) * sunHorizonGlow * (1.0 - 0.5 * cover);
    float3 color = lerp(Expose(radiance), hazeGrad, saturate(veil));

    // Broad distant Antarctic mountain plateau & ice-shelf horizon silhouette (gentle scale cue, never jagged night teeth).
    float farMassif = 0.008 + 0.015 * fbm3(float2(az * 0.95 + 0.7, 0.4)) + 0.005 * noise(float2(az * 2.8, 1.8));
    float nearRidge = 0.002 + 0.009 * fbm3(float2(az * 1.55 + 4.1, 0.9)) + 0.003 * noise(float2(az * 4.2, 3.3));
    float farMask = smoothstep(farMassif + 0.014, farMassif - 0.008, el) * smoothstep(-0.08, -0.006, el);
    float nearMask = smoothstep(nearRidge + 0.010, nearRidge - 0.006, el) * smoothstep(-0.09, -0.008, el);
    float ridgeVis = (1.0 - 0.86 * night) * (1.0 - 0.68 * saturate(veil));
    float3 farMassifCol = lerp(hazeGrad * float3(0.76, 0.83, 0.93), hazeGrad * 0.96, saturate(veil * 0.75 + 0.26));
    float3 nearRidgeCol = lerp(hazeGrad * float3(0.66, 0.75, 0.87), hazeGrad * 0.92, saturate(veil * 0.70 + 0.16));
    color = lerp(color, farMassifCol, farMask * 0.28 * ridgeVis);
    color = lerp(color, nearRidgeCol, nearMask * 0.34 * ridgeVis);

    // Clean storm horizon aerial perspective (zero scrolling noise band; wind is conveyed by physical snow particles).

    if (el > 0) {
        float sinLat = sin(Observer.z), cosLat = cos(Observer.z);
        float absolute = -az + Crystals.w;
        float dec = asin(clamp(sinLat * sin(el) + cosLat * cos(el) * cos(absolute), -1, 1));
        float hour = atan2(-sin(absolute) * cos(el), cosLat * sin(el) - sinLat * cos(el) * cos(absolute));
        float ra = Observer.w - hour;
        float2 star = float2(ra * cos(dec), dec) * Crystals.z;
        float2 id = floor(star);
        float2 within = frac(star) - float2(hash21(id + 1.7), hash21(id + 4.2)) * 0.7 - 0.15;
        float present = step(.933, hash21(id));
        float bright = pow(hash21(id + 9.1), 6.0) * 0.9 + 0.1;
        float twinkle = 0.7 + 0.3 * sin(time * (3.0 + 4.0 * hash21(id + 2.2)) + hash21(id) * 30.0);
        float spot = 1.0 - smoothstep(.021, .13, length(within));
        float decP = 0.4734, raP = 3.366;
        float galactic = asin(clamp(sin(dec) * sin(decP) + cos(dec) * cos(decP) * cos(ra - raP), -1, 1));
        float milky = exp(-square(galactic / 0.22)) * (0.5 + fbm3(float2(ra * 4.0, dec * 6.0))) * 0.065;
        float clear = (1.0 - cloud * 0.92) * night * smoothstep(0.0, 0.08, el) * (1.0 - saturate(veil));
        color += (float3(0.86, 0.91, 1.0) * present * bright * twinkle * spot + float3(0.55, 0.62, 0.78) * milky) * clear;
        if (aurora > 0.001) {
            float fold1 = fbm3(float2(az * 2.1 + time * 0.015, 3.0)) * 2.0;
            float fold2 = fbm3(float2(az * 3.4 - time * 0.011, 8.7)) * 1.6;
            float rays1 = noise(float2(az * 58.0 + fold1 * 9.0, time * 0.24)) * 0.58 + noise(float2(az * 155.0 + fold1 * 21.0, time * 0.42)) * 0.42;
            float rays2 = noise(float2(az * 72.0 + fold2 * 11.0, time * 0.19 + 4.1)) * 0.65 + noise(float2(az * 185.0 - fold2 * 17.0, time * 0.35)) * 0.35;
            float base1 = 0.26 + (fold1 - 1.0) * 0.12;
            float base2 = 0.40 + (fold2 - 0.8) * 0.11;
            float fringe = exp(-square((el - (base1 - 0.012)) / 0.022));
            float curtain1 = smoothstep(base1 - 0.022, base1 + 0.028, el) * exp(-max(el - base1, 0.0) * 6.4);
            float curtain2 = smoothstep(base2 - 0.025, base2 + 0.035, el) * exp(-max(el - base2, 0.0) * 5.6) * 0.58;
            float crown = smoothstep(base1 + 0.11, base1 + 0.29, el) * exp(-max(el - base1 - 0.29, 0.0) * 4.6);
            float3 glow1 = float3(0.24, 0.34, 0.62) * fringe * 0.24 + float3(0.14, 1.0, 0.50) * curtain1 + float3(0.76, 0.22, 0.36) * crown * 0.48;
            float3 glow2 = float3(0.12, 0.88, 0.80) * curtain2;
            float3 auroraGlow = glow1 * (0.34 + 0.66 * rays1) + glow2 * (0.38 + 0.62 * rays2);
            color += auroraGlow * aurora * night * (1.0 - cloud * 0.84) * 0.72 * (1.0 - saturate(veil) * 0.85);
        }
        float moonAngle = acos(clamp(dot(rd, md), -1, 1));
        float moonUp = smoothstep(-0.02, 0.02, SunMoon.w);
        float moonDisc = smoothstep(0.0048, 0.0042, moonAngle);
        float3 side = normalize(sd - md * dot(sd, md) + float3(1e-4, 0, 0));
        float phaseEdge = dot(normalize(rd - md + float3(1e-5, 0, 0)), side);
        float litPart = smoothstep(-0.1, 0.1, phaseEdge - (1 - 2 * Motion.w));
        float crater = 0.8 + 0.2 * noise((rd.xy - md.xy) * 900.0);
        color += float3(0.92, 0.94, 0.99) * moonDisc * litPart * crater * moonUp * (1 - cloud * 0.9) * night;
        color += float3(0.36, 0.44, 0.64) * exp(-moonAngle * 8.5) * 0.10 * Motion.w * moonUp * night * (1 - cloud * 0.5);
    }
    color += (float3(0.012, 0.019, 0.044) + float3(0.022, 0.038, 0.036) * exp(-max(el, 0.0) * 7.5)) * night * (1 - cloud * 0.55);

    color = SoftShoulder(color * Emission.rgb);

    // Gjol (GDC 2016) inverse-CDF T-PDF IGN dithering eliminates 8-bit sky gradient banding.
    float2 skyPx = floor(uv * float2(1920.0, 1080.0));
    float dU = frac(52.9829189 * frac(dot(skyPx, float2(0.06711056, 0.00583715))));
    float dTri = (dU < 0.5) ? (sqrt(2.0 * dU) - 1.0) : (1.0 - sqrt(2.0 * (1.0 - dU)));
    return float4(saturate(color + dTri * (1.0 / 255.0)), 1.0);
}
#endif
technique MeteredBackdrop {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); }
}
technique Atmosphere {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE AtmospherePS(); }
}
