#version 450
layout(location=0) in vec4 color;
layout(location=1) in vec2 texcoord;
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() { result = color * texture(tex, texcoord); }
