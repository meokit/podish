#version 450
#extension GL_ARB_gpu_shader_fp64 : require
layout(location = 0) out vec4 color;
void main() {
    double x = double(gl_FragCoord.x);
    color = vec4(float(x*x), 0.0, 0.0, 1.0);
}
