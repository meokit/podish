#version 450
layout(location=0) out vec4 a;
layout(location=1) out vec4 b;
layout(location=2) out vec4 c;
layout(location=3) out vec4 d;
void main() {
    a=vec4(16,32,48,64)/255.0;
    b=vec4(80,96,112,128)/255.0;
    c=vec4(144,160,176,192)/255.0;
    d=vec4(208,224,240,255)/255.0;
}
