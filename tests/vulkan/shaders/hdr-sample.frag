#version 450
layout(set=0,binding=3) uniform sampler2D hdr;
layout(location=0) out vec4 result;
void main() {
    vec4 t=textureLod(hdr,gl_FragCoord.xy/32.,0.);
    result=vec4(t.rgb*.25+vec3(.25),t.a);
}
