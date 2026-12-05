#version 450
#extension GL_EXT_multiview : require
#extension GL_ARB_shader_draw_parameters : require
const vec2 positions[3] = vec2[3](vec2(-0.75, -0.75), vec2(0.75, -0.75), vec2(0.0, 0.75));
void main() {
    int high = gl_BaseInstanceARB == 134217727 ? 1 : 0;
    float shift = ((gl_ViewIndex ^ high) & 1) != 0 ? 0.125 : -0.125;
    // All draws in this probe have one instance and zero base vertex/draw ID.
    // A mismatch forces the triangle out of the framebuffer, so readback
    // proves the native builtins rather than a constant-output shader.
    if (gl_BaseInstanceARB != gl_InstanceIndex || gl_BaseVertexARB != 0 || gl_DrawIDARB != 0)
        shift += 4.0;
    gl_Position = vec4(positions[gl_VertexIndex] + vec2(shift, 0.0), 0.0, 1.0);
}
