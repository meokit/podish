#version 450
layout(location=0) in vec4 color;
layout(location=1) in vec2 texcoord;
layout(location=0) out vec4 result;
layout(set=1,binding=3) uniform sampler2D tex[48];
void main() {
    vec4 sum =
        texture(tex[0],vec2(1.25,texcoord.y))*(1.0/4096.0) +
        texture(tex[1],vec2(1.25,texcoord.y))*(2.0/4096.0) +
        texture(tex[2],vec2(1.25,texcoord.y))*(3.0/4096.0) +
        texture(tex[3],vec2(1.25,texcoord.y))*(4.0/4096.0) +
        texture(tex[4],vec2(1.25,texcoord.y))*(5.0/4096.0) +
        texture(tex[5],vec2(1.25,texcoord.y))*(6.0/4096.0) +
        texture(tex[6],vec2(1.25,texcoord.y))*(7.0/4096.0) +
        texture(tex[7],vec2(1.25,texcoord.y))*(8.0/4096.0) +
        texture(tex[8],vec2(1.25,texcoord.y))*(9.0/4096.0) +
        texture(tex[9],vec2(1.25,texcoord.y))*(10.0/4096.0) +
        texture(tex[10],vec2(1.25,texcoord.y))*(11.0/4096.0) +
        texture(tex[11],vec2(1.25,texcoord.y))*(12.0/4096.0) +
        texture(tex[12],vec2(1.25,texcoord.y))*(13.0/4096.0) +
        texture(tex[13],vec2(1.25,texcoord.y))*(14.0/4096.0) +
        texture(tex[14],vec2(1.25,texcoord.y))*(15.0/4096.0) +
        texture(tex[15],vec2(1.25,texcoord.y))*(16.0/4096.0) +
        texture(tex[16],vec2(1.25,texcoord.y))*(17.0/4096.0) +
        texture(tex[17],vec2(1.25,texcoord.y))*(18.0/4096.0) +
        texture(tex[18],vec2(1.25,texcoord.y))*(19.0/4096.0) +
        texture(tex[19],vec2(1.25,texcoord.y))*(20.0/4096.0) +
        texture(tex[20],vec2(1.25,texcoord.y))*(21.0/4096.0) +
        texture(tex[21],vec2(1.25,texcoord.y))*(22.0/4096.0) +
        texture(tex[22],vec2(1.25,texcoord.y))*(23.0/4096.0) +
        texture(tex[23],vec2(1.25,texcoord.y))*(24.0/4096.0) +
        texture(tex[24],vec2(1.25,texcoord.y))*(25.0/4096.0) +
        texture(tex[25],vec2(1.25,texcoord.y))*(26.0/4096.0) +
        texture(tex[26],vec2(1.25,texcoord.y))*(27.0/4096.0) +
        texture(tex[27],vec2(1.25,texcoord.y))*(28.0/4096.0) +
        texture(tex[28],vec2(1.25,texcoord.y))*(29.0/4096.0) +
        texture(tex[29],vec2(1.25,texcoord.y))*(30.0/4096.0) +
        texture(tex[30],vec2(1.25,texcoord.y))*(31.0/4096.0) +
        texture(tex[31],vec2(1.25,texcoord.y))*(32.0/4096.0) +
        texture(tex[32],vec2(-0.25,1.0-texcoord.y))*(33.0/4096.0) +
        texture(tex[33],vec2(-0.25,1.0-texcoord.y))*(34.0/4096.0) +
        texture(tex[34],vec2(-0.25,1.0-texcoord.y))*(35.0/4096.0) +
        texture(tex[35],vec2(-0.25,1.0-texcoord.y))*(36.0/4096.0) +
        texture(tex[36],vec2(-0.25,1.0-texcoord.y))*(37.0/4096.0) +
        texture(tex[37],vec2(-0.25,1.0-texcoord.y))*(38.0/4096.0) +
        texture(tex[38],vec2(-0.25,1.0-texcoord.y))*(39.0/4096.0) +
        texture(tex[39],vec2(-0.25,1.0-texcoord.y))*(40.0/4096.0) +
        texture(tex[40],vec2(-0.25,1.0-texcoord.y))*(41.0/4096.0) +
        texture(tex[41],vec2(-0.25,1.0-texcoord.y))*(42.0/4096.0) +
        texture(tex[42],vec2(-0.25,1.0-texcoord.y))*(43.0/4096.0) +
        texture(tex[43],vec2(-0.25,1.0-texcoord.y))*(44.0/4096.0) +
        texture(tex[44],vec2(-0.25,1.0-texcoord.y))*(45.0/4096.0) +
        texture(tex[45],vec2(-0.25,1.0-texcoord.y))*(46.0/4096.0) +
        texture(tex[46],vec2(-0.25,1.0-texcoord.y))*(47.0/4096.0) +
        texture(tex[47],vec2(-0.25,1.0-texcoord.y))*(48.0/4096.0);
    result=color+sum;
}
