#version 450
layout(location=0) in vec4 v0;
layout(location=1) in vec4 v1;
layout(location=2) in vec4 v2;
layout(location=3) in vec4 v3;
layout(location=4) in vec4 v4;
layout(location=5) in vec4 v5;
layout(location=6) in vec4 v6;
layout(location=7) in vec4 v7;
layout(location=8) in vec4 v8;
layout(location=9) in vec4 v9;
layout(location=10) in vec4 v10;
layout(location=11) in vec4 v11;
layout(location=12) in vec4 v12;
layout(location=13) in vec4 v13;
layout(location=14) in vec4 v14;
layout(location=15) in vec4 v15;
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() {
    vec4 color = vec4(v0.zw, v0.zw) * .125 + v1 * (1.0/16.0) + v2 * (2.0/16.0) + v3 * (3.0/16.0) + v4 * (4.0/16.0) + v5 * (5.0/16.0) + v6 * (6.0/16.0) + v7 * (7.0/16.0) + v8 * (8.0/16.0) + v9 * (9.0/16.0) + v10 * (10.0/16.0) + v11 * (11.0/16.0) + v12 * (12.0/16.0) + v13 * (13.0/16.0) + v14 * (14.0/16.0) + v15 * (15.0/16.0);
    result = texture(tex, v0.xy) * color;
}
