#version 450
layout(push_constant) uniform Color {
    vec4 rgba;
} constants;
layout(location = 0) out vec4 result;
void main() { result = constants.rgba; }
