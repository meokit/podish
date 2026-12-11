#version 450
layout(location=0) in vec2 uv;
layout(set=0,binding=0) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() { result=texture(tex,uv); }
