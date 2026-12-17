//!DESC LivePlayerWin AMD CAS (4K Ultra Sharp)
//!HOOK OUTPUT
//!BIND HOOKED

#define SHARPNESS 0.85

vec4 hook() {
    vec3 a = HOOKED_texOff(vec2(-1.0, -1.0)).rgb;
    vec3 b = HOOKED_texOff(vec2( 0.0, -1.0)).rgb;
    vec3 c = HOOKED_texOff(vec2( 1.0, -1.0)).rgb;
    vec3 d = HOOKED_texOff(vec2(-1.0,  0.0)).rgb;
    vec3 e = HOOKED_texOff(vec2( 0.0,  0.0)).rgb;
    vec3 f = HOOKED_texOff(vec2( 1.0,  0.0)).rgb;
    vec3 g = HOOKED_texOff(vec2(-1.0,  1.0)).rgb;
    vec3 h = HOOKED_texOff(vec2( 0.0,  1.0)).rgb;
    vec3 i = HOOKED_texOff(vec2( 1.0,  1.0)).rgb;

    vec3 mn = min(min(d, e), min(f, min(b, h)));
    vec3 mx = max(max(d, e), max(f, max(b, h)));

    vec3 mn2 = min(mn, min(min(a, c), min(g, i)));
    vec3 mx2 = max(mx, max(max(a, c), max(g, i)));

    mn += mn2;
    mx += mx2;

    vec3 amp = clamp(min(mn, 2.0 - mx) / max(mx, vec3(0.00001)), 0.0, 1.0);
    amp = sqrt(amp);

    float peak = -1.0 / mix(8.0, 5.0, SHARPNESS);
    vec3 w = amp * peak;

    vec3 color = (e + (b + d + f + h) * w) / (1.0 + 4.0 * w);
    return vec4(clamp(color, 0.0, 1.0), 1.0);
}
