#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec2 texcoord;
layout(location=2) in vec3 color;
layout(location=0) out float weight;
layout(location=1) out vec3 vertexColor;
layout(location=2) out vec2 uv;
layout(location=3) out vec4 tint;
void main() {
    gl_Position = vec4(position, 0.0, 1.0);
    weight = texcoord.y;
    vertexColor = color;
    uv = texcoord;
    tint = vec4(vec2(1.0) - color.rg, 0.5, 1.0);
}
