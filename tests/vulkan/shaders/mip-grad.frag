#version 450
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() {
    vec2 quadrant = floor(gl_FragCoord.xy / 16.0);
    float scale = exp2(quadrant.x + 2.0 * quadrant.y) / 16.0;
    result = textureGrad(tex, vec2(0.5), vec2(scale, 0.0), vec2(0.0, scale));
}
