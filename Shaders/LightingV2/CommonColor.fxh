#ifndef VOSTOK_V2_COLOR
#define VOSTOK_V2_COLOR
// Colour only: never apply these transfer functions to coverage, light-map amplitude or material data.
float V2Decode1(float c) { return c <= .04045 ? c / 12.92 : pow((c + .055) / 1.055, 2.4); }
float V2Encode1(float c) { return c <= .0031308 ? 12.92 * c : 1.055 * pow(c, 1.0 / 2.4) - .055; }
float3 V2Decode(float3 c) { return float3(V2Decode1(c.r), V2Decode1(c.g), V2Decode1(c.b)); }
float3 V2Encode(float3 c) { return float3(V2Encode1(c.r), V2Encode1(c.g), V2Encode1(c.b)); }
float V2Luma(float3 c) { return dot(c,float3(.2126,.7152,.0722)); }
// C=x(1+.45x)/(1+x+.45x²). Evaluate h*C(m/h) with the smaller ratio,
// avoiding overflow and loss of precision in the high-exposure tail.
float V2Shoulder(float m,float h) {
    if (h <= 0 || m <= 0) return 0;
    if (m <= h) { float x=m/h; return m*(1+.45*x)/(1+x+.45*x*x); }
    float i=h/m; return h*(i+.45)/(i*i+i+.45);
}
float3 V2AddLight(float3 base,float3 d) {
    float ceiling=V2Decode1(253.5/255.0);
    float3 room=max(0,ceiling-base);
    // A native channel already at its ceiling cannot accept more energy. Pin it
    // there, without deleting still-representable green/blue or darkening the anchor.
    d*=float3(room.r>0,room.g>0,room.b>0);
    float peak=max(d.r,max(d.g,d.b));
    if (peak<=0) return base;
    float3 dir=d/peak;
    float h=min(dir.r>0?room.r/max(dir.r,1e-20):1e20,
            min(dir.g>0?room.g/max(dir.g,1e-20):1e20,dir.b>0?room.b/max(dir.b,1e-20):1e20));
    return base+dir*V2Shoulder(peak,h);
}
#endif
