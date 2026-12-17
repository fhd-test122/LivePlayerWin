//!DESC LivePlayerWin AMD CAS (Sport Balanced)
//!HOOK OUTPUT
//!BIND HOOKED

#define SHARPNESS 0.45

vec4 hook() {
    vec3 a = HOOKED_texOff(vec2( 0.0, -1.0)).rgb;
    vec3 b = HOOKED_texOff(vec2(-1.0,  0.0)).rgb;
    vec3 c = HOOKED_texOff(vec2( 0.0,  0.0)).rgb;
    vec3 d = HOOKED_texOff(vec2( 1.0,  0.0)).rgb;
    vec3 e = HOOKED_texOff(vec2( 0.0,  1.0)).rgb;

    vec3 mn = min(min(a, b), min(c, min(d, e)));
    vec3 mx = max(max(a, b), max(c, max(d, e)));

    vec3 amp = clamp(min(mn, 1.0 - mx) / max(mx, vec3(0.00001)), 0.0, 1.0);
    amp = sqrt(amp);

    float peak = -1.0 / mix(8.0, 5.0, SHARPNESS);
    vec3 w = amp * peak;

    vec3 color = (c + (a + b + d + e) * w) / (1.0 + 4.0 * w);
    return vec4(clamp(color, 0.0, 1.0), 1.0);
}
