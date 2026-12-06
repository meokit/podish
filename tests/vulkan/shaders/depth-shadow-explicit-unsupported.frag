#version 450
layout(set=0,binding=3) uniform sampler2DShadow shadow;
layout(location=0) out vec4 result;
void main(){result=vec4(textureLod(shadow,vec3(.5,.5,.5),1.));}
