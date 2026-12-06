#version 450
layout(location=0) in vec2 position;
const vec2 shifts[1] = vec2[1](vec2(0,0));
void main() {
    gl_Position = vec4(position + shifts[gl_InstanceIndex], 0.0, 1.0);
}
