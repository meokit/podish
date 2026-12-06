#version 450
layout(location=0) in float weight;
layout(location=1) in vec3 vertexColor;
layout(location=2) in vec2 uv;
layout(location=3) in vec4 tint;
layout(location=0) out vec4 result;
void main() {
    result = vec4(vertexColor.r * 0.75 + (1.0-tint.r)*0.25,
                  (vertexColor.g+weight)*0.5,
                  vertexColor.b + uv.x*0.25 + (tint.b-0.5)*0.5, tint.a);
}
