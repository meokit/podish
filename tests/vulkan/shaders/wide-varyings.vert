#version 450
layout(location=0) in vec2 pos;
layout(location=1) in vec2 uv;
layout(location=0) out vec4 v0;
layout(location=1) out vec4 v1;
layout(location=2) out vec4 v2;
layout(location=3) out vec4 v3;
layout(location=4) out vec4 v4;
layout(location=5) out vec4 v5;
layout(location=6) out vec4 v6;
layout(location=7) out vec4 v7;
layout(location=8) out vec4 v8;
layout(location=9) out vec4 v9;
layout(location=10) out vec4 v10;
layout(location=11) out vec4 v11;
layout(location=12) out vec4 v12;
layout(location=13) out vec4 v13;
layout(location=14) out vec4 v14;
layout(location=15) out vec4 v15;
void main() {
    gl_Position = vec4(pos,0,1);
    v0 = vec4(uv, .125, .25);
    v1 = vec4(2.0/256.0 + uv.x/32.0, 15.0/256.0 + uv.y/16.0, 2.0/128.0, 2.0/128.0);
    v2 = vec4(3.0/256.0 + uv.x/32.0, 14.0/256.0 + uv.y/16.0, 3.0/128.0, 3.0/128.0);
    v3 = vec4(4.0/256.0 + uv.x/32.0, 13.0/256.0 + uv.y/16.0, 4.0/128.0, 4.0/128.0);
    v4 = vec4(5.0/256.0 + uv.x/32.0, 12.0/256.0 + uv.y/16.0, 5.0/128.0, 5.0/128.0);
    v5 = vec4(6.0/256.0 + uv.x/32.0, 11.0/256.0 + uv.y/16.0, 1.0/128.0, 6.0/128.0);
    v6 = vec4(7.0/256.0 + uv.x/32.0, 10.0/256.0 + uv.y/16.0, 2.0/128.0, 7.0/128.0);
    v7 = vec4(8.0/256.0 + uv.x/32.0, 9.0/256.0 + uv.y/16.0, 3.0/128.0, 1.0/128.0);
    v8 = vec4(9.0/256.0 + uv.x/32.0, 8.0/256.0 + uv.y/16.0, 4.0/128.0, 2.0/128.0);
    v9 = vec4(10.0/256.0 + uv.x/32.0, 7.0/256.0 + uv.y/16.0, 5.0/128.0, 3.0/128.0);
    v10 = vec4(11.0/256.0 + uv.x/32.0, 6.0/256.0 + uv.y/16.0, 1.0/128.0, 4.0/128.0);
    v11 = vec4(12.0/256.0 + uv.x/32.0, 5.0/256.0 + uv.y/16.0, 2.0/128.0, 5.0/128.0);
    v12 = vec4(13.0/256.0 + uv.x/32.0, 4.0/256.0 + uv.y/16.0, 3.0/128.0, 6.0/128.0);
    v13 = vec4(14.0/256.0 + uv.x/32.0, 3.0/256.0 + uv.y/16.0, 4.0/128.0, 7.0/128.0);
    v14 = vec4(15.0/256.0 + uv.x/32.0, 2.0/256.0 + uv.y/16.0, 5.0/128.0, 1.0/128.0);
    v15 = vec4(16.0/256.0 + uv.x/32.0, 1.0/256.0 + uv.y/16.0, 1.0/128.0, 2.0/128.0);
}
