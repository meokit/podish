#version 450
layout(location=1) in vec3 vertexColor;
layout(location=2) in vec2 uv;
layout(set=0,binding=3) uniform sampler2D tex;
layout(set=0,binding=0) uniform FragmentParams { vec4 unusedTransform; vec4 tint; } params;
layout(location=0) out vec4 result;
void main() {
    vec4 tint = params.tint;
    result = vec4(texture(tex,uv).rgb * (vec3(.25) + .5 * vertexColor) * tint.rgb, tint.a);
}
