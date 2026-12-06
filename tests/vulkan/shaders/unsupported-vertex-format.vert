#version 450
// Legal integer attribute, still outside the float-only profile.
layout(location = 1) in ivec3 position;
void main() { gl_Position = vec4(vec3(position), 1.0); }
