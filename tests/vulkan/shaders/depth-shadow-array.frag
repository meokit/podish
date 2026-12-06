#version 450
layout(set=0,binding=3) uniform sampler2DArrayShadow shadow;
layout(set=0,binding=7) uniform sampler2DArray depth;
layout(location=0) out vec4 result;
void main() {
    vec2 uv=gl_FragCoord.xy/32.;
    float layer=gl_FragCoord.x<16. ? 0. : 1.;
    float d=textureLod(depth,vec3(uv,layer),0.).r;
    float c=texture(shadow,vec4(uv,layer,.5));
    result=vec4(d,c,layer,1.);
}
