#version 450
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() {
    vec2 quadrant = floor(gl_FragCoord.xy / 16.0);
    float lod = quadrant.x + 2.0 * quadrant.y + 0.24;
    result = textureLod(tex, vec2(0.5), lod);
}
