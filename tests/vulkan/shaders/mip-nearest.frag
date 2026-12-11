#version 450
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() {
    vec2 p = gl_FragCoord.xy;
    if (p.y < 16.0)
        result = p.x < 16.0 ? textureLod(tex, vec2(0.5), 0.24) : textureLod(tex, vec2(0.5), 1.24);
    else
        result = p.x < 16.0 ? textureLod(tex, vec2(0.5), 2.24) : textureLod(tex, vec2(0.5), 3.24);
}
