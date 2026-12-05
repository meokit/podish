#version 450
#extension GL_ARB_shader_viewport_layer_array : require
const vec2 positions[3] = vec2[3](vec2(-0.75,-0.75),vec2(0.75,-0.75),vec2(0.0,0.75));
void main() {
    gl_Layer = 3;
    gl_ViewportIndex = 0;
    gl_Position = vec4(positions[gl_VertexIndex], 0.0, 1.0);
}
