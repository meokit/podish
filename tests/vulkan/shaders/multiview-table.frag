#version 450
#extension GL_EXT_multiview : require
layout(location=0) out vec4 color;
const vec4 colors[6] = vec4[6](vec4(0,0,0,1), vec4(1,0,0,1), vec4(0,1,0,1),
                              vec4(1,1,0,1), vec4(0,0,1,1), vec4(1,0,1,1));
void main() {
    // Direct ViewIndex has the host-proven bound 0..5.
    color = colors[gl_ViewIndex];
}
