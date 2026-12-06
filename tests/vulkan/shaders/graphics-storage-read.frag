#version 450
layout(location=0) in vec4 color;
layout(location=1) in vec2 texcoord;
layout(location=0) out vec4 result;
layout(set=0,binding=0,std430) readonly buffer Shared { vec4 value; } sharedData[2];
layout(set=0,binding=1,std430) readonly buffer Fragment { vec4 value; } fragData;
layout(set=0,binding=3) uniform sampler2D tex;
void main() { result=texture(tex,texcoord)*(color+0.25*sharedData[1].value+0.5*fragData.value); }
