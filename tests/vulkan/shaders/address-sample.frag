#version 450
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() {
    vec2 p = gl_FragCoord.xy;
    vec2 uv = vec2(p.x < 16.0 ? -0.25 : 0.75,
                   p.y < 16.0 ? 0.25 : 1.75);
    result = textureLod(tex, uv, 0.0);
}
