#version 450
layout(location = 0) out vec4 color;
void main() {
    // A distinct legal fragment program, with a supported built-in input.
    color = gl_FragCoord.x >= 0.0 ? vec4(0.0, 1.0, 0.0, 1.0) : vec4(1.0, 0.0, 0.0, 1.0);
}
