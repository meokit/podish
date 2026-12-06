#version 450
layout(location=0) in vec2 pos;
layout(location=1) in vec2 uv;
layout(location=0) out vec4 color;
layout(location=1) out vec2 texcoord;
layout(set=0,binding=0,std430) readonly buffer Shared { vec4 value; } sharedData[2];
void main() {
    gl_Position=vec4(pos,0,1);
    texcoord=uv;
    color=sharedData[0].value+0.5*sharedData[1].value;
}
