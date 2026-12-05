#version 450
#ifndef COLORS
#define COLORS 2
#endif
layout(location=0) out vec4 c0;
layout(location=1) out vec4 c1;
#if COLORS >= 4
layout(location=2) out vec4 c2;
layout(location=3) out vec4 c3;
#endif
#if COLORS >= 8
layout(location=4) out vec4 c4;
layout(location=5) out vec4 c5;
layout(location=6) out vec4 c6;
layout(location=7) out vec4 c7;
#endif
void main() {
    c0=vec4(0,0,0,1);
    c1=vec4(1,0,0,1);
#if COLORS >= 4
    c2=vec4(0,1,0,1);
    c3=vec4(1,1,0,1);
#endif
#if COLORS >= 8
    c4=vec4(0,0,1,1);
    c5=vec4(1,0,1,1);
    c6=vec4(0,1,1,1);
    c7=vec4(1,1,1,1);
#endif
}
