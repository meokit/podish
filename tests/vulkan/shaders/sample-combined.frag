#version 450
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
void main() { result = texture(tex, gl_FragCoord.xy / 32.0); }
