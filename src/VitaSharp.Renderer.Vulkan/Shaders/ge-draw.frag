#version 450
layout(location = 0) in vec4 vColor;
layout(location = 1) in vec3 vUvq;
layout(location = 2) in vec4 vColor1;
layout(location = 3) in float vFog;
layout(set = 0, binding = 0) uniform sampler2D textureSampler;
layout(push_constant) uniform Constants { vec2 size; int flags; int textureFunction; vec4 environment; ivec4 alpha; vec4 fog; ivec4 colorTest; ivec4 dither; } pc;
layout(location = 0) out vec4 outColor;
bool Compare(int function, int value, int reference)
{
    switch (function)
    {
        case 0: return false;
        case 1: return true;
        case 2: return value == reference;
        case 3: return value != reference;
        case 4: return value < reference;
        case 5: return value <= reference;
        case 6: return value > reference;
        default: return value >= reference;
    }
}
void main()
{
    vec4 color = vColor;
    if ((pc.flags & 1) != 0)
    {
        float q = vUvq.z == 0.0 ? 1.0 : vUvq.z;
        vec2 uv = vUvq.xy / q;
        vec4 texel = pc.colorTest.w == 1 ? textureLod(textureSampler, uv, pc.environment.w) : texture(textureSampler, uv, pc.environment.w);
        bool textureAlpha = (pc.flags & 2) != 0;
        float alpha = textureAlpha ? color.a * texel.a : color.a;
        if (pc.textureFunction == 0)
        {
            color = vec4(color.rgb * texel.rgb, alpha);
        }
        else if (pc.textureFunction == 1)
        {
            color = vec4(textureAlpha ? mix(color.rgb, texel.rgb, texel.a) : texel.rgb, color.a);
        }
        else if (pc.textureFunction == 2)
        {
            color = vec4(mix(color.rgb, pc.environment.rgb, texel.rgb), alpha);
        }
        else if (pc.textureFunction == 3)
        {
            color = vec4(texel.rgb, textureAlpha ? texel.a : color.a);
        }
        else
        {
            color = vec4(color.rgb + texel.rgb, alpha);
        }

        if ((pc.flags & 4) != 0)
        {
            color.rgb *= 2.0;
        }

        color = clamp(color, 0.0, 1.0);
    }

    if ((pc.flags & 32) != 0)
    {
        color.rgb = clamp(color.rgb + vColor1.rgb, 0.0, 1.0);
    }

    if ((pc.flags & 16) != 0)
    {
        color.rgb = mix(pc.fog.rgb, color.rgb, clamp(vFog, 0.0, 1.0));
    }

    if ((pc.flags & 8) != 0)
    {
        int value = int(color.a * 255.0 + 0.5) & pc.alpha.z;
        if (!Compare(pc.alpha.x, value, pc.alpha.y & pc.alpha.z))
        {
            discard;
        }
    }

    if ((pc.flags & 64) != 0)
    {
        ivec3 channels = ivec3(color.rgb * 255.0 + 0.5);
        int packed = (channels.r | (channels.g << 8) | (channels.b << 16)) & pc.colorTest.z;
        int reference = pc.colorTest.y & pc.colorTest.z;
        bool pass = pc.colorTest.x == 1 || (pc.colorTest.x == 2 && packed == reference) || (pc.colorTest.x == 3 && packed != reference);
        if (!pass)
        {
            discard;
        }
    }

    if ((pc.flags & 128) != 0)
    {
        ivec2 cell = ivec2(gl_FragCoord.xy) & 3;
        int offset = (pc.dither[cell.y] >> (cell.x * 4)) & 15;
        offset = offset >= 8 ? offset - 16 : offset;
        color.rgb = clamp(color.rgb + float(offset) / 255.0, 0.0, 1.0);
    }

    outColor = color;
}