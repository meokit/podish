#version 450
layout(location=0) out vec4 firstColor;
layout(location=1) out vec4 secondColor;
void main() {
    firstColor = vec4(0,0,0,1);
    secondColor = vec4(0.25,0.5,0.75,0.625);
}
