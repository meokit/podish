#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec2 texcoord;
layout(location=2) in vec3 color;
layout(location=1) out vec3 vertexColor;
layout(location=2) out vec2 uv;
layout(set=0,binding=0) uniform VertexParams { vec4 transform; } params[2];
layout(set=0,binding=2) uniform Bias { vec4 shift; } bias[5];
void main() {
    vec4 t = params[1].transform;
    gl_Position = vec4(position * t.xy + t.zw + bias[4].shift.xy, 0, 1);
    vertexColor = color;
    uv = texcoord;
}
