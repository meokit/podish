#version 450
layout(location=2) in vec2 uv;
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() {
    result = texture(tex, uv);
}
