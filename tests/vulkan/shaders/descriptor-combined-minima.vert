#version 450
layout(location=0) in vec2 pos;
layout(location=1) in vec2 uv;
layout(location=0) out vec4 color;
layout(location=1) out vec2 texcoord;
layout(set=0,binding=0) uniform sampler2D s0;
layout(set=0,binding=1) uniform sampler2D s1;
layout(set=0,binding=2) uniform sampler2D s2;
layout(set=0,binding=3) uniform sampler2D s3;
layout(set=0,binding=4) uniform sampler2D s4;
layout(set=0,binding=5) uniform sampler2D s5;
layout(set=0,binding=6) uniform sampler2D s6;
layout(set=0,binding=7) uniform sampler2D s7;
layout(set=1,binding=0) uniform sampler2D s8;
layout(set=1,binding=1) uniform sampler2D s9;
layout(set=1,binding=2) uniform sampler2D s10;
layout(set=1,binding=3) uniform sampler2D s11;
layout(set=1,binding=4) uniform sampler2D s12;
layout(set=1,binding=5) uniform sampler2D s13;
layout(set=1,binding=6) uniform sampler2D s14;
layout(set=1,binding=7) uniform sampler2D s15;
void main() {
    gl_Position=vec4(pos,0,1);
    texcoord=uv;
    vec4 sum =
        textureLod(s0,vec2(1.25,0.25),0.0)*(1.0/512.0) +
        textureLod(s1,vec2(1.25,0.25),0.0)*(2.0/512.0) +
        textureLod(s2,vec2(1.25,0.25),0.0)*(3.0/512.0) +
        textureLod(s3,vec2(0.25,0.25),0.0)*(4.0/512.0) +
        textureLod(s4,vec2(1.25,0.25),0.0)*(5.0/512.0) +
        textureLod(s5,vec2(1.25,0.25),0.0)*(6.0/512.0) +
        textureLod(s6,vec2(1.25,0.25),0.0)*(7.0/512.0) +
        textureLod(s7,vec2(0.25,0.25),0.0)*(8.0/512.0) +
        textureLod(s8,vec2(1.25,0.25),0.0)*(9.0/512.0) +
        textureLod(s9,vec2(1.25,0.25),0.0)*(10.0/512.0) +
        textureLod(s10,vec2(1.25,0.25),0.0)*(11.0/512.0) +
        textureLod(s11,vec2(0.25,0.25),0.0)*(12.0/512.0) +
        textureLod(s12,vec2(1.25,0.25),0.0)*(13.0/512.0) +
        textureLod(s13,vec2(1.25,0.25),0.0)*(14.0/512.0) +
        textureLod(s14,vec2(1.25,0.25),0.0)*(15.0/512.0) +
        textureLod(s15,vec2(0.25,0.25),0.0)*(16.0/512.0);
    color=sum;
}
