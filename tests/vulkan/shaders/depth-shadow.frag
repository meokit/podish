#version 450
layout(set=0,binding=3) uniform sampler2DShadow shadow;
layout(set=0,binding=7) uniform sampler2D depth;
layout(location=0) out vec4 result;
void main() {
 vec2 uv=gl_FragCoord.xy/32.;
 float d=textureLod(depth,uv,0.).r;
 float c=texture(shadow,vec3(uv,.5));
 result=vec4(d,c,textureLod(shadow,vec3(uv,.5),0.),1.);
}
