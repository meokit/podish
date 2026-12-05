#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec2 uv;
layout(location=2) in vec4 color;
layout(location=3) in vec4 normal;
layout(location=0) out vec4 packedColor;
void main() {
    gl_Position = vec4(position, 0.0, 1.0);
    vec4 n = normal * 0.5 + 0.5;
    packedColor = vec4(color.r*uv.x, color.g*uv.y,
                       color.b*n.x*n.z, color.a*n.y*n.w);
}
