#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec3 shift;
layout(location=2) in vec4 transform;
layout(location=3) in vec2 extra;
void main() {
    vec2 p = position + shift.xy + transform.xy + extra;
    float z = dot(shift, vec3(0,0,1)) + dot(transform, vec4(0,0,1,0));
    float w = dot(transform, vec4(0,0,0,1));
    gl_Position = vec4(p, z, w);
}
