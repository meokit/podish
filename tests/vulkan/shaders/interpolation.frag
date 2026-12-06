#version 450
layout(location=0) flat in float flatValue;
layout(location=1) noperspective in float linearValue;
layout(location=2) in float smoothValue;
layout(location=0) out vec4 color;
void main(){color=vec4(flatValue,linearValue,smoothValue,1.0);}
