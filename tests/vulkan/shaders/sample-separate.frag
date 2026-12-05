#version 450
layout(set=0,binding=3) uniform texture2D tex;
layout(set=0,binding=7) uniform sampler texSampler;
layout(location=0) out vec4 result;
void main() { result = texture(sampler2D(tex, texSampler), gl_FragCoord.xy / 32.0); }
