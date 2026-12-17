#if OPENGL
#define SV_POSITION POSITION
#define VS_PROFILE vs_3_0
#define PS_PROFILE ps_3_0
#else
#define VS_PROFILE vs_4_0
#define PS_PROFILE ps_4_0
#endif

float4x4 MatrixTransform;
float4 Rig;
float4 Beat;
float4 Air;
float4 Soot;
float4 Heat;
#define UNITS 100.0
#define TAU 6.2831853

struct Input { float4 Position : POSITION0; };
struct Output { float4 Position : SV_POSITION; float4 A : TEXCOORD0; float4 B : TEXCOORD1; };

float hash11(float p) { p = frac(p * 0.1031); p *= p + 33.33; p *= p + p; return frac(p); }
float4 PlaneHash(float4 x, float4 y, float z) {
    float4 value = x*(y+33.33) + y*(z+33.33) + z*(x+33.33);
    return frac(((x+value)+(y+value)) * (z+value));
}
float vnoise(float3 x) {
    float3 cell = floor(x), f = frac(x);
    f *= f * (3 - 2*f);
    float4 u = frac((cell.x + float4(0,1,0,1)) * .1031);
    float4 v = frac((cell.y + float4(0,0,1,1)) * .1031);
    float2 w = frac((cell.z + float2(0,1)) * .1031);
    float4 corners = lerp(PlaneHash(u,v,w.x),PlaneHash(u,v,w.y),f.z);
    float2 rows = lerp(corners.xz,corners.yw,f.x);
    return lerp(rows.x,rows.y,f.y);
}
float fbm(float3 p) {
    float v = 0, a = 0.5;
    [loop] for (int k = 0; k < 4; k++) { v += a * vnoise(p); p = p * 2.02 + float3(11.3, 7.1, 3.7); a *= 0.5; }
    return v;
}

float3 blackbody(float kelvin) {
    float t = clamp(kelvin, 1000.0, 40000.0) / 100.0;
    float r = t <= 66.0 ? 255.0 : 329.698727446 * pow(max(t - 60.0, 1.0), -0.1332047592);
    float g = t <= 66.0 ? 99.4708025861 * log(t) - 161.1195681661 : 288.1221695283 * pow(max(t - 60.0, 1.0), -0.0755148492);
    float b = t >= 66.0 ? 255.0 : (t <= 19.0 ? 0.0 : 138.5177312231 * log(t - 10.0) - 305.0447927307);
    float3 s = saturate(float3(r, g, b) / 255.0);
    return lerp(s / 12.92, pow((s + 0.055) / 1.055, 2.4), step(0.04045, s));
}
float radiance(float kelvin) { float x = kelvin / 1500.0; x *= x; return x * x; }

Output place(float2 metres, float4 a, float4 b) {
    Output o;
    float2 display = float2(Rig.x + metres.x * UNITS, Rig.y - metres.y * UNITS);
    o.Position = mul(float4(display, 0, 1), MatrixTransform);
    o.A = a; o.B = b;
    return o;
}

Output VSFlame(Input input) {
    float2 c = input.Position.xy;
    // Reserve space for the leeward tip and the radiance below the rim.
    float halfWidth = Rig.z * 2.35 + Rig.w * (.35 + min(1.0, abs(Air.x * Heat.w)));
    float top = Rig.w * 1.7;
    float2 m = float2(c.x * halfWidth, lerp(-Rig.z * .68, top, c.y * 0.5 + 0.5));
    return place(m, float4(m, c), float4(0, 0, 0, 0));
}
float4 PSFlame(Output i) : COLOR0 {
    float R = Rig.z, L = Rig.w, t = Beat.x, vigour = Beat.z, seed = Air.z;
    float2 p = i.A.xy;
    float vigourLength = lerp(0.35, 1.0, vigour);
    float h = p.y / (L * vigourLength);
    float up = saturate(h);

    float puff = 0.5 + 0.5 * cos(TAU * (Beat.y * t - h * 1.15));
    float breath = 1.0 + 0.12 * cos(TAU * Beat.y * t);
    h /= breath; up = saturate(h);

    float x = p.x - Air.x * Heat.w * L * up * up;
    float3 q = float3(x / R * 0.9, p.y / L * 1.7 - t * 1.7, t * 0.35 + seed);
    float w1 = 0, w2 = 0, n = 0;
    [loop] for (int band = 0; band < 3; band++) {
        float3 coord = q;
        if (band == 1) coord = q * 2.1 + 7.7;
        if (band == 2) {
            x += (w1 * .9 + w2 * .45) * R * (.25 + 1.6 * up);
            coord = float3(x/R*1.8,p.y/L*2.6-t*2.4,t*.5+3.1+seed);
        }
        float detail = fbm(coord);
        if (band == 0) w1 = detail - .5;
        if (band == 1) w2 = detail - .5;
        if (band == 2) n = detail;
    }
    float width = R * (1.0 - 0.72 * pow(up, 0.85)) * (1.0 + 0.22 * (puff - 0.5));

    float inside = saturate(1.0 - abs(x) / max(width * 1.3, 1e-3));
    // Fuel-rich tongues rise with the plume and separate at the tips.
    float eddy = vnoise(float3(6.7 * x / R + 2.4 * w1, p.y / L * 3.8 - t * 3.1, seed + .64 * t));
    float filaments = smoothstep(.18, .77, eddy + .48 * w2);
    float field = inside * (1.0 - up * up) * (.85 + .3 * puff)
                * lerp(1, .41 + .97 * filaments, smoothstep(.04, .62, up));
    float body = smoothstep(0.05, 0.34, field + (n - 0.5) * (0.5 + 0.9 * up)) * saturate(field * 8.0);
    body *= smoothstep(-0.012, 0.03, p.y) * vigour;

    float heat = saturate(field * 1.12 + (n - .5) * .55 + .22 * filaments);
    float kelvin = lerp(Heat.x, Heat.y, heat) * (0.9 + 0.1 * vigour);
    float3 emission = blackbody(kelvin) * radiance(kelvin) * body;

    float halo = exp(-dot(float2(p.x / (R * 2.2), (p.y - L * 0.35) / (L * 1.1)), float2(p.x / (R * 2.2), (p.y - L * 0.35) / (L * 1.1))) * 2.2) * 0.1 * vigour;
    emission += float3(1.0, 0.33, 0.08) * halo * (0.6 + 0.4 * puff);
    float2 margin = 1.0 - abs(i.A.zw);
    float coverage = smoothstep(.035,.18,margin.x) * smoothstep(.015,.23,margin.y);
    float3 mapped = (1.0 - exp(-emission * 1.64)) * coverage;
    return float4(mapped, 0);
}

Output VSSpark(Input input) {
    float2 c = input.Position.xy; float id = input.Position.z + 1.0;
    float t = Beat.x, vigour = Beat.z, R = Rig.z, L = Rig.w;
    float period = lerp(0.9, 2.8, hash11(id * 3.7 + Air.z));
    float phase = hash11(id * 7.3 + 1.1);
    float cycle = t / period + phase, born = floor(cycle), age = frac(cycle) * period;
    float h1 = hash11(id + born * 0.173 + Air.z), h2 = hash11(id * 1.7 + born * 0.91 + 3.3), h3 = hash11(id * 2.3 + born * 1.37 + 8.1), h4 = hash11(id * 4.1 + born * 2.11 + 5.9);
    float launch = (born - phase) * period;
    float puffAtLaunch = 0.5 + 0.5 * cos(TAU * Beat.y * launch);
    float alive = step(h4, Air.w * vigour * (0.3 + 0.9 * puffAtLaunch));
    float k = 0.8, vt = 0.9, g = 0.6;
    float2 v0 = float2((h3 - 0.5) * 1.0, 1.0 + 2.6 * h2);
    float x0 = (h1 * 2.0 - 1.0) * R * 0.85, y0 = L * (0.05 + 0.3 * h2);
    float e = exp(-k * age), drift = (1.0 - e) / k;
    float wob = 0.05 * (0.4 + h3) * sin(TAU * (0.7 + h1 * 1.6) * age + h2 * 6.0) * (1.0 - exp(-2.0 * age));
    float2 pos = float2(x0 + Air.x * age + (v0.x - Air.x) * drift + wob, y0 + (vt + Air.y) * age + (v0.y - vt - Air.y) * drift - 0.5 * g * age * age * 0.5);
    float2 vel = float2(Air.x + (v0.x - Air.x) * e, (vt + Air.y) + (v0.y - vt - Air.y) * e - g * 0.5 * age);
    float kelvin = Heat.z + (1700.0 + 600.0 * h3 - Heat.z) * exp(-age / (0.45 + 0.7 * h1));
    kelvin *= 1.0 + 0.12 * sin(38.0 * age + h4 * 20.0);
    float visible = smoothstep(650.0, 950.0, kelvin) * smoothstep(0.0, 0.05, age) * alive;
    float speed = length(vel);
    float2 dir = speed > 1e-4 ? vel / speed : float2(0, 1);
    float radius = (0.005 + 0.009 * h2) * (1.0 - 0.55 * age / period);
    float floorRadius = max(radius, Beat.w * 1.5);
    float along = floorRadius + speed * 0.012;
    float2 corner = pos + dir * c.x * along + float2(-dir.y, dir.x) * c.y * floorRadius;

    float energy = radius / floorRadius;
    float gain = visible * radiance(kelvin) * energy * Soot.z * (floorRadius / along);
    Output o = place(corner, float4(c, kelvin, gain), float4(0, 0, 0, 0));
    if (visible <= 0.0) o.Position = float4(2, 2, 2, 1);
    return o;
}
float4 PSSpark(Output i) : COLOR0 {
    float d2 = dot(i.A.xy, i.A.xy);
    float glow = exp(-d2 * 3.2) + 0.6 * exp(-d2 * 14.0);
    float3 colour = blackbody(i.A.z) * i.A.w * glow * (1 - smoothstep(.50, .94, d2));
    return float4(1.0 - exp(-colour * 2.0), 0);
}

Output VSSmoke(Input input) {
    float2 c = input.Position.xy; float id = input.Position.z + 1.0;
    float t = Beat.x, vigour = Beat.z, R = Rig.z, L = Rig.w;
    float life = lerp(3.4, 5.6, hash11(id * 5.1 + Air.z));
    float phase = id / max(1.0, Soot.y), cycle = t / life + phase, born = floor(cycle), u = frac(cycle), age = u * life;
    float h1 = hash11(id * 1.3 + born * 0.37 + Air.z), h2 = hash11(id * 2.9 + born * 0.71 + 2.2), h3 = hash11(id * 4.3 + born * 1.13 + 9.4);
    float rise = 0.9 * 2.5 * (1.0 - exp(-age / 2.5));
    float meander = 0.07 * sin(TAU * (0.25 + 0.2 * h2) * age + h3 * 6.0) * (0.3 + age);
    float2 pos = float2((h1 * 2.0 - 1.0) * R * 0.5 + Air.x * age * 0.8 + meander, L * 0.72 + rise + Air.y * age * 0.5);
    float radius = lerp(0.12, 0.55, sqrt(u)) * (R / 0.28) * (0.8 + 0.4 * h2);
    float opacity = smoothstep(0.0, 0.14, u) * pow(1.0 - u, 1.6) * Soot.x * vigour * step(id, Soot.y);
    float hot = exp(-age * 1.9);
    Output o = place(pos + c * radius, float4(c, id * 1.618 + born, opacity), float4(u, hot, age, h3));
    return o;
}
float4 PSSmoke(Output i) : COLOR0 {
    float2 c = i.A.xy;
    float spin = i.A.z * 2.3, s = sin(spin), co = cos(spin);
    float2 r = float2(c.x * co - c.y * s, c.x * s + c.y * co);
    float d = length(c);
    float n = vnoise(float3(r * 2.2 + i.A.z, i.B.z * 0.35));
    float body = saturate((1.0 - d) * 1.7 + (n - 0.5) * 0.9);
    float alpha = i.A.w * body * body * (1 - smoothstep(.70, .97, d));
    float3 colour = float3(0.095, 0.088, 0.082) + float3(1.0, 0.36, 0.1) * i.B.y * 0.55 * saturate(1.0 - d);
    return float4(colour, alpha);
}

Output VSRamp(Input input) {
    Output o; o.Position = mul(float4(input.Position.xy, 0, 1), MatrixTransform); o.A = float4(input.Position.xy, 0, 0); o.B = 0; return o;
}
float4 PSRamp(Output i) : COLOR0 { return float4(blackbody(1000.0 + 4000.0 * i.A.x), 1); }

technique Flame { pass P0 { VertexShader = compile VS_PROFILE VSFlame(); PixelShader = compile PS_PROFILE PSFlame(); } }
technique Sparks { pass P0 { VertexShader = compile VS_PROFILE VSSpark(); PixelShader = compile PS_PROFILE PSSpark(); } }
technique Smoke { pass P0 { VertexShader = compile VS_PROFILE VSSmoke(); PixelShader = compile PS_PROFILE PSSmoke(); } }
technique Ramp { pass P0 { VertexShader = compile VS_PROFILE VSRamp(); PixelShader = compile PS_PROFILE PSRamp(); } }
