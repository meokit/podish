#version 450
layout(set = 0, binding = 0) uniform Data { vec4 selector; } data;
layout(location = 0) out vec4 result;
void main() {
    vec4 colors[2] = vec4[2](vec4(1.0,0.0,0.0,1.0),vec4(0.0,1.0,0.0,1.0));
    vec4 selector = data.selector;
    result = colors[int(selector.x)];
}
