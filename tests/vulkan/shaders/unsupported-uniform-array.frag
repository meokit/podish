#version 450
layout(set = 0, binding = 0) uniform Palette { vec4 colors[2]; } palette;
layout(location = 0) out vec4 result;
void main() { result = palette.colors[int(gl_FragCoord.x) & 1]; }
