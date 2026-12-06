#version 450
layout(location=0) in vec4 color;
layout(location=1) in vec2 texcoord;
layout(location=0) out vec4 result;
layout(set=2,binding=0) uniform sampler2D s0;
layout(set=2,binding=1) uniform sampler2D s1;
layout(set=2,binding=2) uniform sampler2D s2;
layout(set=2,binding=3) uniform sampler2D s3;
layout(set=2,binding=4) uniform sampler2D s4;
layout(set=2,binding=5) uniform sampler2D s5;
layout(set=2,binding=6) uniform sampler2D s6;
layout(set=2,binding=7) uniform sampler2D s7;
layout(set=3,binding=0) uniform sampler2D s8;
layout(set=3,binding=1) uniform sampler2D s9;
layout(set=3,binding=2) uniform sampler2D s10;
layout(set=3,binding=3) uniform sampler2D s11;
layout(set=3,binding=4) uniform sampler2D s12;
layout(set=3,binding=5) uniform sampler2D s13;
layout(set=3,binding=6) uniform sampler2D s14;
layout(set=3,binding=7) uniform sampler2D s15;
void main() {
    vec4 sum =
        texture(s0,vec2(1.25,texcoord.y))*(1.0/512.0) +
        texture(s1,vec2(1.25,texcoord.y))*(2.0/512.0) +
        texture(s2,vec2(1.25,texcoord.y))*(3.0/512.0) +
        texture(s3,vec2(0.25,texcoord.y))*(4.0/512.0) +
        texture(s4,vec2(1.25,texcoord.y))*(5.0/512.0) +
        texture(s5,vec2(1.25,texcoord.y))*(6.0/512.0) +
        texture(s6,vec2(1.25,texcoord.y))*(7.0/512.0) +
        texture(s7,vec2(0.25,texcoord.y))*(8.0/512.0) +
        texture(s8,vec2(1.25,texcoord.y))*(9.0/512.0) +
        texture(s9,vec2(1.25,texcoord.y))*(10.0/512.0) +
        texture(s10,vec2(1.25,texcoord.y))*(11.0/512.0) +
        texture(s11,vec2(0.25,texcoord.y))*(12.0/512.0) +
        texture(s12,vec2(1.25,texcoord.y))*(13.0/512.0) +
        texture(s13,vec2(1.25,texcoord.y))*(14.0/512.0) +
        texture(s14,vec2(1.25,texcoord.y))*(15.0/512.0) +
        texture(s15,vec2(0.25,texcoord.y))*(16.0/512.0);
    result=color+sum;
}
