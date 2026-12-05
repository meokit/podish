#version 450
// A smaller triangle, built procedurally rather than indexing a position array.
void main() {
    float x = gl_VertexIndex == 0 ? -0.5 : (gl_VertexIndex == 1 ? 0.5 : 0.0);
    float y = gl_VertexIndex == 2 ? 0.5 : -0.5;
    gl_Position = vec4(x, y, 0.0, 1.0);
}
