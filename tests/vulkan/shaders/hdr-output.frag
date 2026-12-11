#version 450
layout(location=0) out vec4 firstColor;
layout(location=1) out vec4 hdrColor;
void main() {
    firstColor=vec4(0,0,0,1);
    hdrColor=vec4(3,0.5,-1,0.75);
}
