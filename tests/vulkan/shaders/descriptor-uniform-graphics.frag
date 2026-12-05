#version 450
layout(location=0) in vec4 color;
layout(location=1) in vec2 texcoord;
layout(set=0,binding=3) uniform sampler2D tex;
layout(location=0) out vec4 result;
layout(set=0,binding=1) uniform Data { vec4 value; } u[36];
void main() {
    vec4 sum =
        u[0].value*(1.0/36.0) + u[1].value*(2.0/36.0) + u[2].value*(3.0/36.0) + u[3].value*(4.0/36.0) +
        u[4].value*(5.0/36.0) + u[5].value*(6.0/36.0) + u[6].value*(7.0/36.0) + u[7].value*(8.0/36.0) +
        u[8].value*(9.0/36.0) + u[9].value*(10.0/36.0) + u[10].value*(11.0/36.0) + u[11].value*(12.0/36.0) +
        u[12].value*(13.0/36.0) + u[13].value*(14.0/36.0) + u[14].value*(15.0/36.0) + u[15].value*(16.0/36.0) +
        u[16].value*(17.0/36.0) + u[17].value*(18.0/36.0) + u[18].value*(19.0/36.0) + u[19].value*(20.0/36.0) +
        u[20].value*(21.0/36.0) + u[21].value*(22.0/36.0) + u[22].value*(23.0/36.0) + u[23].value*(24.0/36.0) +
        u[24].value*(25.0/36.0) + u[25].value*(26.0/36.0) + u[26].value*(27.0/36.0) + u[27].value*(28.0/36.0) +
        u[28].value*(29.0/36.0) + u[29].value*(30.0/36.0) + u[30].value*(31.0/36.0) + u[31].value*(32.0/36.0) +
        u[32].value*(33.0/36.0) + u[33].value*(34.0/36.0) + u[34].value*(35.0/36.0) + u[35].value*(36.0/36.0);
    result = texture(tex, texcoord) * (color+sum);
}
