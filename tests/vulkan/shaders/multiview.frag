#version 450
#extension GL_EXT_multiview : require
layout(location=0) out vec4 color;
void main() {
    // Six distinct colors, using the real per-view fragment builtin.
    color = vec4((gl_ViewIndex & 1) != 0 ? 1.0 : 0.0,
                 (gl_ViewIndex & 2) != 0 ? 1.0 : 0.0,
                 (gl_ViewIndex & 4) != 0 ? 1.0 : 0.0, 1.0);
}
