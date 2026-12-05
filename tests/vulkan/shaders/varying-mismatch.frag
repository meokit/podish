#version 450
// Standalone-valid; incompatible with mesh's vec2 at location 2.
layout(location=2) in vec3 uv;
layout(location=0) out vec4 result;
void main() { result = vec4(uv, 1.0); }
