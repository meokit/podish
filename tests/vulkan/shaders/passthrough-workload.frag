#version 450
layout(set=0,binding=0) uniform Frame { vec4 color; } frame;
layout(push_constant) uniform Push { vec4 scale; } push;
layout(location=0) out vec4 color;
void main() { color = frame.color * push.scale; }
