#version 450
layout(location=0) in vec4 color;
layout(location=1) in vec2 texcoord;
layout(location=0) out vec4 result;
layout(set=0,binding=0) uniform texture2D img0;
layout(set=0,binding=4) uniform sampler s0;
layout(set=0,binding=1) uniform texture2D img1;
layout(set=0,binding=5) uniform sampler s1;
layout(set=0,binding=2) uniform texture2D img2;
layout(set=0,binding=6) uniform sampler s2;
layout(set=0,binding=3) uniform texture2D img3;
layout(set=0,binding=7) uniform sampler s3;
layout(set=1,binding=0) uniform texture2D img4;
layout(set=1,binding=4) uniform sampler s4;
layout(set=1,binding=1) uniform texture2D img5;
layout(set=1,binding=5) uniform sampler s5;
layout(set=1,binding=2) uniform texture2D img6;
layout(set=1,binding=6) uniform sampler s6;
layout(set=1,binding=3) uniform texture2D img7;
layout(set=1,binding=7) uniform sampler s7;
layout(set=2,binding=0) uniform texture2D img8;
layout(set=2,binding=4) uniform sampler s8;
layout(set=2,binding=1) uniform texture2D img9;
layout(set=2,binding=5) uniform sampler s9;
layout(set=2,binding=2) uniform texture2D img10;
layout(set=2,binding=6) uniform sampler s10;
layout(set=2,binding=3) uniform texture2D img11;
layout(set=2,binding=7) uniform sampler s11;
layout(set=3,binding=0) uniform texture2D img12;
layout(set=3,binding=4) uniform sampler s12;
layout(set=3,binding=1) uniform texture2D img13;
layout(set=3,binding=5) uniform sampler s13;
layout(set=3,binding=2) uniform texture2D img14;
layout(set=3,binding=6) uniform sampler s14;
layout(set=3,binding=3) uniform texture2D img15;
layout(set=3,binding=7) uniform sampler s15;
void main() {
    vec4 sum =
        texture(sampler2D(img0,s0),vec2(1.25,texcoord.y))*(1.0/512.0) +
        texture(sampler2D(img1,s1),vec2(1.25,texcoord.y))*(2.0/512.0) +
        texture(sampler2D(img2,s2),vec2(1.25,texcoord.y))*(3.0/512.0) +
        texture(sampler2D(img3,s3),vec2(0.25,texcoord.y))*(4.0/512.0) +
        texture(sampler2D(img4,s4),vec2(1.25,texcoord.y))*(5.0/512.0) +
        texture(sampler2D(img5,s5),vec2(1.25,texcoord.y))*(6.0/512.0) +
        texture(sampler2D(img6,s6),vec2(1.25,texcoord.y))*(7.0/512.0) +
        texture(sampler2D(img7,s7),vec2(0.25,texcoord.y))*(8.0/512.0) +
        texture(sampler2D(img8,s8),vec2(1.25,texcoord.y))*(9.0/512.0) +
        texture(sampler2D(img9,s9),vec2(1.25,texcoord.y))*(10.0/512.0) +
        texture(sampler2D(img10,s10),vec2(1.25,texcoord.y))*(11.0/512.0) +
        texture(sampler2D(img11,s11),vec2(0.25,texcoord.y))*(12.0/512.0) +
        texture(sampler2D(img12,s12),vec2(1.25,texcoord.y))*(13.0/512.0) +
        texture(sampler2D(img13,s13),vec2(1.25,texcoord.y))*(14.0/512.0) +
        texture(sampler2D(img14,s14),vec2(1.25,texcoord.y))*(15.0/512.0) +
        texture(sampler2D(img15,s15),vec2(0.25,texcoord.y))*(16.0/512.0);
    result=color+sum;
}
