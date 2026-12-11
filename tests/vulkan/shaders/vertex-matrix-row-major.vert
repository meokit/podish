#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec2 texcoord;
layout(location=2) in vec3 color;
layout(location=1) out vec3 vertexColor;
layout(location=2) out vec2 uv;
layout(set=0,binding=0,std140,row_major) uniform VertexParams { mat4 transform; } params;
void main() {
    gl_Position = params.transform * vec4(position, 0, 1);
    vertexColor = color;
    uv = texcoord;
}
