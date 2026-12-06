#version 450
layout(set=0,binding=0,std430) buffer A { vec4 value; } data;
layout(location=0) out vec4 result;
void main() { data.value=vec4(1); result=data.value; }
