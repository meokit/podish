#version 450
layout(location=0) in vec2 pos;
layout(location=1) in vec2 uv;
layout(location=0) out vec4 color;
layout(location=1) out vec2 texcoord;
layout(set=0,binding=3) uniform sampler2D tex[48];
void main() {
    gl_Position=vec4(pos,0,1);
    texcoord=uv;
    vec4 sum =
        textureLod(tex[0],vec2(1.25,0.25),0.0)*(1.0/4096.0) +
        textureLod(tex[1],vec2(1.25,0.25),0.0)*(2.0/4096.0) +
        textureLod(tex[2],vec2(1.25,0.25),0.0)*(3.0/4096.0) +
        textureLod(tex[3],vec2(1.25,0.25),0.0)*(4.0/4096.0) +
        textureLod(tex[4],vec2(1.25,0.25),0.0)*(5.0/4096.0) +
        textureLod(tex[5],vec2(1.25,0.25),0.0)*(6.0/4096.0) +
        textureLod(tex[6],vec2(1.25,0.25),0.0)*(7.0/4096.0) +
        textureLod(tex[7],vec2(1.25,0.25),0.0)*(8.0/4096.0) +
        textureLod(tex[8],vec2(1.25,0.25),0.0)*(9.0/4096.0) +
        textureLod(tex[9],vec2(1.25,0.25),0.0)*(10.0/4096.0) +
        textureLod(tex[10],vec2(1.25,0.25),0.0)*(11.0/4096.0) +
        textureLod(tex[11],vec2(1.25,0.25),0.0)*(12.0/4096.0) +
        textureLod(tex[12],vec2(1.25,0.25),0.0)*(13.0/4096.0) +
        textureLod(tex[13],vec2(1.25,0.25),0.0)*(14.0/4096.0) +
        textureLod(tex[14],vec2(1.25,0.25),0.0)*(15.0/4096.0) +
        textureLod(tex[15],vec2(1.25,0.25),0.0)*(16.0/4096.0) +
        textureLod(tex[16],vec2(1.25,0.25),0.0)*(17.0/4096.0) +
        textureLod(tex[17],vec2(1.25,0.25),0.0)*(18.0/4096.0) +
        textureLod(tex[18],vec2(1.25,0.25),0.0)*(19.0/4096.0) +
        textureLod(tex[19],vec2(1.25,0.25),0.0)*(20.0/4096.0) +
        textureLod(tex[20],vec2(1.25,0.25),0.0)*(21.0/4096.0) +
        textureLod(tex[21],vec2(1.25,0.25),0.0)*(22.0/4096.0) +
        textureLod(tex[22],vec2(1.25,0.25),0.0)*(23.0/4096.0) +
        textureLod(tex[23],vec2(1.25,0.25),0.0)*(24.0/4096.0) +
        textureLod(tex[24],vec2(1.25,0.25),0.0)*(25.0/4096.0) +
        textureLod(tex[25],vec2(1.25,0.25),0.0)*(26.0/4096.0) +
        textureLod(tex[26],vec2(1.25,0.25),0.0)*(27.0/4096.0) +
        textureLod(tex[27],vec2(1.25,0.25),0.0)*(28.0/4096.0) +
        textureLod(tex[28],vec2(1.25,0.25),0.0)*(29.0/4096.0) +
        textureLod(tex[29],vec2(1.25,0.25),0.0)*(30.0/4096.0) +
        textureLod(tex[30],vec2(1.25,0.25),0.0)*(31.0/4096.0) +
        textureLod(tex[31],vec2(1.25,0.25),0.0)*(32.0/4096.0) +
        textureLod(tex[32],vec2(-0.25,0.75),0.0)*(33.0/4096.0) +
        textureLod(tex[33],vec2(-0.25,0.75),0.0)*(34.0/4096.0) +
        textureLod(tex[34],vec2(-0.25,0.75),0.0)*(35.0/4096.0) +
        textureLod(tex[35],vec2(-0.25,0.75),0.0)*(36.0/4096.0) +
        textureLod(tex[36],vec2(-0.25,0.75),0.0)*(37.0/4096.0) +
        textureLod(tex[37],vec2(-0.25,0.75),0.0)*(38.0/4096.0) +
        textureLod(tex[38],vec2(-0.25,0.75),0.0)*(39.0/4096.0) +
        textureLod(tex[39],vec2(-0.25,0.75),0.0)*(40.0/4096.0) +
        textureLod(tex[40],vec2(-0.25,0.75),0.0)*(41.0/4096.0) +
        textureLod(tex[41],vec2(-0.25,0.75),0.0)*(42.0/4096.0) +
        textureLod(tex[42],vec2(-0.25,0.75),0.0)*(43.0/4096.0) +
        textureLod(tex[43],vec2(-0.25,0.75),0.0)*(44.0/4096.0) +
        textureLod(tex[44],vec2(-0.25,0.75),0.0)*(45.0/4096.0) +
        textureLod(tex[45],vec2(-0.25,0.75),0.0)*(46.0/4096.0) +
        textureLod(tex[46],vec2(-0.25,0.75),0.0)*(47.0/4096.0) +
        textureLod(tex[47],vec2(-0.25,0.75),0.0)*(48.0/4096.0);
    color=sum;
}
