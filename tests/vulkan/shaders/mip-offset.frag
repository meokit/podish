#version 450
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
// Valid SPIR-V, but outside the reviewed normalized-Lod/Grad profile.
void main() {
    result = textureLodOffset(tex, vec2(0.5), 1.0, ivec2(1, 0));
}
