#version 450
layout(location=1) in vec3 vertexColor;
layout(location=2) in vec2 uv;
layout(set=0,binding=3) uniform texture2DArray tex;
layout(set=0,binding=7) uniform sampler samp;
layout(location=0) out vec4 result;
void main() {
    vec4 tint = vec4(.5,.75,1,.625);
    result = vec4(textureLod(sampler2DArray(tex,samp),vec3(uv,1),1).rgb * (vec3(.25) + .5 * vertexColor) * tint.rgb, tint.a);
}
