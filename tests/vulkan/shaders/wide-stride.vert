#version 450
layout(location=0) in vec2 pos;
layout(location=15) in float a;
layout(location=0) out vec4 color;
layout(location=1) out vec2 texcoord;
void main() {
    gl_Position = vec4(pos,0,1);
    texcoord = (pos + vec2(.75)) / 1.5;
    color = vec4(a, .25 + .5 * a, .5, 1);
}
