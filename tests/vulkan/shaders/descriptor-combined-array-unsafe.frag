#version 450
layout(set=0,binding=3) uniform sampler2D tex[4];
layout(location=0) out vec4 result;
void main() { result=texture(tex[int(gl_FragCoord.x)%4],vec2(.25)); }
