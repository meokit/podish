#version 450
layout(input_attachment_index=0,set=0,binding=3) uniform subpassInput a;
layout(input_attachment_index=1,set=0,binding=7) uniform subpassInput b;
layout(input_attachment_index=2,set=0,binding=1) uniform subpassInput c;
layout(input_attachment_index=3,set=0,binding=5) uniform subpassInput d;
layout(location=0) out vec4 result;
void main(){result=vec4(subpassLoad(a).r,subpassLoad(b).g,subpassLoad(c).b,subpassLoad(d).a);}
