#version 450
layout(set=0,binding=3) uniform texture2DArray tex;
layout(set=0,binding=7) uniform sampler samp;
layout(location=0) out vec4 result;
void main() {
    vec2 p = gl_FragCoord.xy;
    float layer = p.y < 16.0 ? 0.0 : 1.0;
    float lod = p.x < 16.0 ? 0.0 : 1.0;
    result = textureLod(sampler2DArray(tex,samp), vec3(0.5, 0.5, layer), lod);
}
