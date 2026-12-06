#version 450
layout(input_attachment_index=0,set=0,binding=3) uniform subpassInput sourceColor;
layout(location=0) out vec4 result;
void main() { vec4 c=subpassLoad(sourceColor); result=vec4(c.b,c.r,c.g,c.a); }
