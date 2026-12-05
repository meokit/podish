#version 450
#extension GL_EXT_multiview : require
const vec2 positions[3] = vec2[3](vec2(-0.75, -0.75), vec2(0.75, -0.75), vec2(0.0, 0.75));
void main() {
    // The large firstInstance test must preserve the exact minimum index, so view 0 shifts right and
    // view 1 shifts left. All indices are used only for bounded arithmetic.
    int high = gl_InstanceIndex == 134217727 ? 1 : 0;
    float shift = ((gl_ViewIndex ^ high) & 1) != 0 ? 0.125 : -0.125;
    gl_Position = vec4(positions[gl_VertexIndex] + vec2(shift, 0.0), 0.0, 1.0);
}
