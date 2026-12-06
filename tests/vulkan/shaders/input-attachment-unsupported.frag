#version 450
layout(input_attachment_index=1,set=0,binding=3) uniform subpassInput sourceColor;
layout(location=0) out vec4 result;
void main() { result=subpassLoad(sourceColor); }
