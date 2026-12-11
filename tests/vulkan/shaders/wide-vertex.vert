#version 450
layout(location=0) in vec2 pos;
layout(location=1) in vec2 uv;
layout(location=2) in vec4 a2;
layout(location=3) in vec4 a3;
layout(location=4) in vec4 a4;
layout(location=5) in vec4 a5;
layout(location=6) in vec4 a6;
layout(location=7) in vec4 a7;
layout(location=8) in vec4 a8;
layout(location=9) in vec4 a9;
layout(location=10) in vec4 a10;
layout(location=11) in vec4 a11;
layout(location=12) in vec4 a12;
layout(location=13) in vec4 a13;
layout(location=14) in vec4 a14;
layout(location=15) in vec4 a15;
layout(location=0) out vec4 color;
layout(location=1) out vec2 texcoord;
void main() {
    gl_Position = vec4(pos,0,1);
    texcoord = uv;
    color = a2 * (2.0/16.0) + a3 * (3.0/16.0) + a4 * (4.0/16.0) + a5 * (5.0/16.0) + a6 * (6.0/16.0) + a7 * (7.0/16.0) + a8 * (8.0/16.0) + a9 * (9.0/16.0) + a10 * (10.0/16.0) + a11 * (11.0/16.0) + a12 * (12.0/16.0) + a13 * (13.0/16.0) + a14 * (14.0/16.0) + a15 * (15.0/16.0);
}
