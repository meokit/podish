#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec2 translation;
layout(location=2) in vec4 shade;
layout(location=0) out vec4 packedColor;
void main() {
    gl_Position = vec4(position + translation, 0.0, 1.0);
    packedColor = vec4(shade.rgb, shade.a * float(gl_InstanceIndex + 1) * 0.125);
}
