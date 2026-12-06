#version 450
layout(location=0) in vec2 position;
layout(location=1) in vec2 texcoord;
layout(location=2) in vec3 color;
layout(location=1) out vec3 vertexColor;
layout(location=2) out vec2 uv;
layout(set=0,binding=3) uniform texture2DArray tex;
layout(set=0,binding=7) uniform sampler samp;
void main() {
    vec4 t = textureLod(sampler2DArray(tex,samp), vec3(.375,.625,0), 1);
    gl_Position = vec4(position * (.5 * t.g) + vec2(.25*t.g, -.125*t.g), 0, 1);
    vertexColor = color;
    uv = texcoord;
}
