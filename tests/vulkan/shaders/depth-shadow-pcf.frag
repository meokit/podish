#version 450
layout(set=0,binding=3) uniform sampler2DShadow shadow;
layout(set=0,binding=7) uniform sampler2D depth;
layout(set=0,binding=9) uniform sampler2DShadow pcf;
layout(location=0) out vec4 result;
void main() {
    vec2 uv=gl_FragCoord.xy/32.;
    float d=textureLod(depth,uv,0.).r;
    float c=texture(shadow,vec3(uv,.5));
    float f=textureLod(pcf,vec3(uv+vec2(.5/32.),.5),0.);
    result=vec4(d,c,f,1.);
}
