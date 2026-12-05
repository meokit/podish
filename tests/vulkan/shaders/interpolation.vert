#version 450
layout(location=0) in vec4 position;
layout(location=1) in vec3 values;
#ifdef DECORATED
layout(location=0) flat out float flatValue;
layout(location=1) noperspective out float linearValue;
#else
layout(location=0) out float flatValue;
layout(location=1) out float linearValue;
#endif
layout(location=2) out float smoothValue;
void main(){
    gl_Position=position;
    flatValue=values.x;
    linearValue=values.y;
    smoothValue=values.z;
}
