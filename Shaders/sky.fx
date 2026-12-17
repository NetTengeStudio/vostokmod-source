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
// This is an authored *background weather layer* along orthographic Z.
// Direction-dependent molecular extinction is already integrated in Scatter.
float BackgroundTransmission() { return exp(-max(0, Haze.x)); }

float3 Direction(float azimuth, float elevation) { return float3(sin(azimuth) * cos(elevation), sin(elevation), cos(azimuth) * cos(elevation)); }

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
    // Both celestial vectors are constant across the draw. Keep the
    // trigonometry in the vertex program for the SM3 path.
    output.sun = Direction(SunMoon.x,SunMoon.y);
    output.moon = Direction(SunMoon.z,SunMoon.w);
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
    return lerp(lerp(hash21(i), hash21(i + float2(1, 0)), u.x), lerp(hash21(i + float2(0, 1)), hash21(i + float2(1, 1)), u.x), u.y);
}
float fbm(float2 p) {
    float v = 0, a = 0.5;
    for (int i = 0; i < 5; i++) {
        v += a * noise(p);
        p = float2(0.8 * p.x - 0.6 * p.y, 0.6 * p.x + 0.8 * p.y) * 2.04 + float2(17.1, 9.3);
        a *= 0.5;
    }
    return v;
}
float2 Sphere(float3 o, float3 d, float r) {
    float b = dot(o, d), c = dot(o, o) - r * r, h = b * b - c;
    float radius = sqrt(max(0,h));
    return lerp(float2(-1,-1),float2(-b-radius,-b+radius),step(0,h));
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
    float3 depth = 0, sumR = 0, sumM = 0;
    // Keep the 8x4 LUT sample budget. Quadratic spacing resolves the
    // short Mie scale height near the observer, including grazing rays.
    [loop] for (int i = 0; i < 8; i++) {
        float ds = far * (2*i+1) / 64;
        float3 p = ro + rd * (far * (i*i) / 64 + .5 * ds);
        float3 segment = OpticalDepth(p, ds);
        // No ground-crossing exponential through the Earth at night.
        if (Sphere(p, sd, EarthRadius).x <= 0) {
            float path = Sphere(p, sd, AtmosphereRadius).y;
            float3 sunDepth = 0;
            [loop] for (int j = 0; j < 4; j++) {
                float du = path * (2*j+1) / 16;
                sunDepth += OpticalDepth(p + sd * (path * (j*j) / 16 + .5 * du), du);
            }
            // Source radiance is evaluated at the segment midpoint,
            // not attenuated by the entire segment a second time.
            float3 weight = Attenuation(depth + .5 * segment + sunDepth);
            sumR += weight * segment.x;
            sumM += weight * segment.y;
        }
        depth += segment;
    }
    transmit = Attenuation(depth);
    float mu = dot(rd, sd), g = Mie.z;
    float phaseR = 3.0 / (16.0 * PI) * (1 + mu * mu);
    float phaseM = 3.0 / (8.0 * PI) * (1 - g * g) * (1 + mu * mu) / ((2 + g * g) * pow(max(1 + g * g - 2 * g * mu, 1e-4), 1.5));
    return Mie.w * (sumR * Rayleigh.xyz * phaseR + sumM * Mie.x * phaseM);
}
float square(float x) { return x * x; }
// Only the distant backdrop is metered here. Keep the sky LUT in power
// through the distant weather column; don't clip each wavelength, apply a
// gamma/shoulder and then square that display colour to do transport.
float3 BackdropAmplitude(float3 skyPower, float transmission) {
    float3 lit = max(0, skyPower * Observer.y);
    return sqrt(lerp(Haze.yzw * Haze.yzw, lit, transmission));
}
float3 EncodeBackdrop(float3 layers, float3 transmit, float discFraction) {
    // Fractional visible solar area contributes POWER once, through the
    // same LUT visibility. The disc doesn't bypass the shoulder on DX11.
    float3 solar = max(0, transmit) * float3(1,.987,.930) * (Mie.w * Observer.y * saturate(discFraction));
    float3 a = sqrt(max(0, layers * layers + solar)) * max(0, Emission.rgb);
    float peak = max(a.r, max(a.g, a.b));
    if (peak <= .68) return a;
    float tail = peak - .68;
    return (a / peak) * (.68 + .30 * tail / (.30 + tail));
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
// The atmosphere LUT's alpha is a periodic scalar field. Reuse its
// hardware-filtered values for cloud octaves, ice, stars and aurora;
// expanding their procedural hashes per pixel exceeds the SM3 budget.
float Field(float2 p) {
    float2 texel = 1 / AtmosphereSize;
    float2 uv = frac(p) * (1 - texel) + .5 * texel;
    return tex2Dlod(TextureSampler,float4(uv,0,0)).a;
}
float4 PS(Output input) : COLOR0 {
    float2 angles = float2(View.w,View.z) + (input.Uv - .5) * float2(View.x,-View.y);
    float az = angles.x, el = clamp(angles.y,-1.5,1.5);
    float3 rd = Direction(az,el), sd = input.sun;
    float3 transmit;
    float3 sky = Atmosphere(az,el,transmit);
    float above = smoothstep(-.012,.03,el);
    float cloud = saturate(Conditions.x), night = Conditions.y;
    float mu = saturate(dot(rd,sd));
    float sun2 = dot(rd-sd,rd-sd);

    // Advect a stratified cloud deck in azimuth, not screen coordinates.
    float2 p = (rd.xz / max(.06,rd.y) * 2.8 + Motion.yz) * float2(.001,.008);
    p += .0028 * (Field(p*.51+.1)-.5) * float2(1,-6);
    float field = .55 * Field(p) + .29 * Field(p*2.15+.22) + .16 * Field(p*4.62);
    float density = saturate((field - .74 * (1-cloud))*2.2) * saturate(5*cloud);
    float tau = density * (.6 + 4*cloud);
    float through = exp(-tau);
    float forward = .045 / max(.12,1.15-mu);
    float3 overcast = Ambient.rgb * (1.14 + .48*field) +
        Sunlight.rgb * max(0,sd.y) * (.05 + forward*(1-cloud)) * exp(-.28*tau);
    sky = lerp(sky,overcast,above*(1-through));
    sky = lerp(sky,Ambient.rgb * float3(.6,.66,.74),smoothstep(0,.25,-el));
    float haze = BackgroundTransmission();
    float3 color = BackdropAmplitude(sky, haze);

    float clear = above * through * haze;
    float discLight = clear * (1-smoothstep(.000017,.000034,sun2)) * smoothstep(0,.01,sd.y);
    float halo = exp(-square((sun2-.1456)*94)) + .7 * exp(-abs(az-SunMoon.x)*145-abs(el-SunMoon.y)*10);
    color += float3(1,.89,.73) * (.095 * Crystals.x * halo * clear * saturate(25*sd.y));

    // Sidereal drift and sparse compact stars use one stable cell hash.
    float2 star = (angles+float2(Observer.w,0)) * Crystals.z;
    float seed = Field((floor(star)+17)/(AtmosphereSize-1));
    float2 q = frac(star) - .18 - .64 * frac(seed*float2(59,127));
    float spot = saturate(1-37*dot(q,q));
    float stars = saturate((seed-.94)*18)*spot;
    float folds = Field(float2(az*.006+Motion.x*.00002,.05));
    float ray = Field(float2(az*.17+Motion.x*.00001,.24));
    float altitude = el - .27 - .19*(folds-.5);
    float ribbon = exp(-square(altitude*18));
    float3 aurora = ribbon * float3(.14,.81,.54) + exp(-square((altitude-.12)*9)) * float3(.36,.20,.53);
    color += night * clear * (stars + aurora * (Conditions.z * ray));

    float3 md = input.moon;
    float moon2 = dot(rd-md,rd-md);
    float3 limb = sd - md * dot(sd,md);
    float k = 2*Motion.w - 1;
    float z = sqrt(saturate(1-moon2/0.00002025));
    float side = dot(rd-md,limb) * rsqrt(max(.0000001,dot(limb,limb))) / .0045;
    float phase = smoothstep(-.06,.06,side*sqrt(saturate(1-k*k)) + k*z);
    float moon = phase * (1-smoothstep(.000014,.000026,moon2));
    color += night * clear * (moon + .04 * Motion.w * exp(-moon2*145)) * float3(.85,.89,1);
    color += night * float3(.015,.021,.045) * (1-.6*cloud);
    float3 mapped = EncodeBackdrop(color, transmit, discLight);
    float dither = frac(52.9829189 * frac(dot(floor(input.Uv * float2(1920,1080)),float2(.06711056,.00583715))));
    return float4(saturate(mapped + (dither-.5)/255),1);
}
#else
float4 PS(Output input) : COLOR0 {
    float2 uv = input.Uv;
    float time = Motion.x;
    float az = View.w + (uv.x - 0.5) * View.x;
    float el = clamp(View.z + (0.5 - uv.y) * View.y, -1.5, 1.5);
    float3 rd = Direction(az, el), sd = Direction(SunMoon.x, SunMoon.y), md = Direction(SunMoon.z, SunMoon.w);
    float cloud = Conditions.x, night = Conditions.y, aurora = Conditions.z;
    float discLight = 0;
    float3 transmit = 1;
    float3 radiance = Atmosphere(az, max(el, .000001), transmit);
    // Transmittance comes from the same view LUT as sky radiance.
    // Keep the irradiance on the cloud layer independent of camera rays.
    float3 sunLight = Sunlight.rgb;
    float sunAngle = acos(clamp(dot(rd, sd), -1, 1));
    float3 skyUp = Ambient.rgb;
    if (el < 0) {
        radiance = lerp(radiance, skyUp * float3(.60,.66,.74), smoothstep(.0,.25,-el));
    }
    else {
        float cover = saturate(cloud * 1.05);
        float thickness = 0, alpha = 0;
        float3 cloudy = 0;
        [branch] if (cover > 0.005) {
            float height = 3.0 / max(sin(el), 0.035);
            float2 cp = float2(rd.x, rd.z) / max(rd.y, 0.035) * 3.0 + Motion.yz;
            float2 warp = float2(fbm(cp * 0.11 + 3.1), fbm(cp * 0.11 + 7.7)) * 4.0;
            float layer = fbm(cp * 0.18 + warp);
            float streaks = fbm(float2(cp.x * 0.06, cp.y * 0.6) + warp * 0.3);
            float shape = lerp(layer, streaks, 0.35);
            float density = saturate((shape - (1.0 - cover) * 0.8) * 2.4) * smoothstep(0.0, 0.25, cover);
            density = lerp(density, 0.75 + 0.25 * shape, smoothstep(0.6, 0.95, cover));
            thickness = density * (0.5 + 3.0 * cover);
            alpha = 1 - exp(-thickness * 2.2);
            float g = 0.6, mu = dot(rd, sd);
            float forward = (1 - g * g) / pow(max(1 + g * g - 2 * g * mu, 1e-4), 1.5) * 0.05;
            float sunPower = max(0.0, sd.y) + 0.02;
            float3 through = sunLight * sunPower * 0.09 * exp(-thickness * 0.22);
            float3 edges = sunLight * sunPower * (0.08 + forward) * (1 - exp(-thickness * 3.0)) * (1 - cover);
            cloudy = through + edges + skyUp * (1.1 + 0.6 * (1 - cover)) * (0.85 + 0.15 * shape);
            float haze = 1 - exp(-height * 0.012);
            cloudy = lerp(cloudy, radiance, haze * 0.7);
        }
        float disc = 1 - smoothstep(0.0042, 0.0058, sunAngle);
        float limb = sqrt(saturate(1 - square(sunAngle / .0047)));
        discLight = disc * (.8 + .2 * limb) * exp(-thickness * 3.0) * smoothstep(0,.01,sd.y);
        radiance += sunLight * (0.35 * exp(-sunAngle / 0.012) + 0.05 * exp(-sunAngle / 0.06)) * exp(-thickness * 3.0);
        float dust = Crystals.x * (1 - cover);
        float ring = exp(-square((sunAngle - 0.384) / 0.012));
        float inner = exp(-square((sunAngle - 0.376) / 0.008));
        float dogAzimuth = 0.384 / max(cos(SunMoon.y), 0.3);
        float dogs = exp(-square((abs(az - SunMoon.x) - dogAzimuth) / 0.02)) * exp(-square((el - SunMoon.y) / 0.025));
        float pillar = exp(-square((az - SunMoon.x) * cos(el) / 0.008)) * exp(-abs(el - SunMoon.y) * 9.0) * saturate(1 - SunMoon.y * 5.0);
        float3 halo = (float3(1.0, 0.82, 0.62) * inner + float3(0.85, 0.95, 1.0) * ring + float3(1.0, 0.9, 0.78) * dogs * 2.5 + float3(1.0, 0.85, 0.65) * pillar * 1.5) * sunLight * 0.004 * dust;
        radiance = lerp(radiance, cloudy, alpha) + halo;
    }
    float veil = 1 - BackgroundTransmission();
    // Haze carries encoded ambient amplitude. Mix scattered light and
    // transmitted sky as power rather than averaging display values.
    float3 color = BackdropAmplitude(radiance, 1 - veil);
    if (el > 0) {
        // Thin high-altitude ice veils, stretched across the wind.
        float2 ice = float2(az * 2.4 + Motion.y * .28, el * 17 + Motion.z * .16);
        float bend = noise(ice * .35);
        float veilShape = .6 * noise(ice + bend * 2.2) + .4 * noise(ice * 2.3 + bend);
        float veilAlpha = smoothstep(.45, .90, veilShape) * smoothstep(.01,.13,el) * (1 - cloud);
        float3 iceLight = lerp(float3(.72,.80,.93), float3(1,.63,.40), exp(-abs(sd.y) * 10));
        color = lerp(color, iceLight, veilAlpha * (.18 - .15 * night) * (1 - saturate(veil)));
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
        // A star is a compact point source. Stop inside its cell so it
        // cannot turn into a cut-off disc or a block of static speckle.
        float spot = 1.0 - smoothstep(.021, .13, length(within));
        float decP = 0.4734, raP = 3.366;
        float galactic = asin(clamp(sin(dec) * sin(decP) + cos(dec) * cos(decP) * cos(ra - raP), -1, 1));
        float milky = exp(-square(galactic / 0.22)) * (0.5 + fbm(float2(ra * 4.0, dec * 6.0))) * 0.06;
        float clear = (1 - cloud) * night * smoothstep(0.0, 0.08, el) * (1 - saturate(veil));
        color += (float3(0.85, 0.9, 1.0) * present * bright * twinkle * spot + float3(0.55, 0.6, 0.75) * milky) * clear;
        if (aurora > 0.001) {
            // Altitude-stratified polar aurora curtains: N2+ magenta lower edge, 557.7nm O emerald ribbon, 630.0nm crimson corona
            float fold1 = fbm(float2(az * 2.1 + time * 0.015, 3.0)) * 2.0;
            float fold2 = fbm(float2(az * 3.4 - time * 0.011, 8.7)) * 1.6;
            float rays1 = noise(float2(az * 58.0 + fold1 * 9.0, time * 0.24)) * 0.58 + noise(float2(az * 155.0 + fold1 * 21.0, time * 0.42)) * 0.42;
            float rays2 = noise(float2(az * 72.0 + fold2 * 11.0, time * 0.19 + 4.1)) * 0.65 + noise(float2(az * 185.0 - fold2 * 17.0, time * 0.35)) * 0.35;
            float base1 = 0.28 + (fold1 - 1.0) * 0.16 + .045 * sin(az * 6.2 + time * .04);
            float base2 = 0.42 + (fold2 - 0.8) * 0.11;
            float fringe = exp(-square((el - (base1 - 0.012)) / 0.022));
            float curtain1 = smoothstep(base1 - 0.022, base1 + 0.028, el) * exp(-max(el - base1, 0.0) * 6.8);
            float curtain2 = smoothstep(base2 - 0.025, base2 + 0.035, el) * exp(-max(el - base2, 0.0) * 5.8) * 0.55;
            float crown = smoothstep(base1 + 0.11, base1 + 0.29, el) * exp(-max(el - base1 - 0.29, 0.0) * 4.8);
            float3 glow1 = float3(0.24, 0.34, 0.62) * fringe * 0.22 + float3(0.14, .87, 0.58) * curtain1 + float3(0.76, 0.22, 0.34) * crown * 0.44;
            float3 glow2 = float3(0.12, 0.86, 0.78) * curtain2;
            float3 auroraGlow = glow1 * (0.34 + 0.66 * rays1) + glow2 * (0.38 + 0.62 * rays2);
            color += auroraGlow * aurora * night * (1 - cloud * 0.88) * 0.92 * (1 - saturate(veil));
        }
        float moonAngle = acos(clamp(dot(rd, md), -1, 1));
        float moonUp = smoothstep(-0.02, 0.02, SunMoon.w);
        float moonDisc = 1 - smoothstep(0.0042, 0.0048, moonAngle);
        float3 side = sd - md * dot(sd, md);
        side *= rsqrt(max(1e-9, dot(side, side)));
        float phaseEdge = dot(rd - md, side) * rsqrt(max(1e-9, dot(rd - md, rd - md)));
        float litPart = smoothstep(-0.1, 0.1, phaseEdge - (1 - 2 * Motion.w));
        float crater = 0.8 + 0.2 * noise((rd.xy - md.xy) * 900.0);
        color += float3(0.92, 0.93, 0.98) * moonDisc * litPart * crater * moonUp * (1 - cloud) * night;
        color += float3(0.35, 0.42, 0.6) * exp(-moonAngle * 9.0) * 0.08 * Motion.w * moonUp * night * (1 - cloud * 0.5);
    }
    color += (float3(0.012, 0.018, 0.04) + float3(0.02, 0.035, 0.03) * exp(-max(el, 0.0) * 8.0)) * night * (1 - cloud * 0.6);
    color = EncodeBackdrop(color, transmit, discLight * (1 - veil));
    // Gjol (GDC 2016) exact inverse-CDF T-PDF IGN dithering eliminates 8-bit polar twilight banding
    float2 skyPx = floor(uv * float2(1920.0, 1080.0));
    float dU = frac(52.9829189 * frac(dot(skyPx, float2(0.06711056, 0.00583715))));
    float dTri = (dU < 0.5) ? (sqrt(2.0 * dU) - 1.0) : (1.0 - sqrt(2.0 * (1.0 - dU)));
    return float4(saturate(color + dTri * (1.0 / 255.0)), 1.0);
}
#endif
technique MeteredBackdrop {
    pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE PS(); }
}
technique Atmosphere { pass P0 { VertexShader = compile VS_PROFILE VS(); PixelShader = compile PS_PROFILE AtmospherePS(); } }
