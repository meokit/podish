#version 450
layout(set=0,binding=3) uniform samplerCube tex;
layout(location=0) out vec4 result;
void main() {
    vec2 p = gl_FragCoord.xy;
    vec3 dir;
    if (p.y < 12.0)
        dir = p.x < 16.0 ? vec3(1, 0.25, -0.125) : vec3(-1, 0.25, 0.125);
    else if (p.y < 20.0)
        dir = p.x < 16.0 ? vec3(0.25, 1, -0.125) : vec3(-0.25, -1, 0.125);
    else
        dir = p.x < 16.0 ? vec3(0.25, -0.125, 1) : vec3(-0.25, 0.125, -1);
    float lod = floor(p.x) - 2.0 * floor(p.x * 0.5);
    result = textureLod(tex, dir, lod);
}
