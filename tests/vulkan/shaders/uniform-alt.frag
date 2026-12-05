#version 450
layout(set = 0, binding = 3) uniform Palette {
    vec4 color;
    vec4 scale;
} palette;
layout(location = 0) out vec4 result;
void main() { result = palette.color * palette.scale; }
