#version 450
layout(set = 0, binding = 0) uniform sampler2D previous;
layout(set = 0, binding = 1) uniform sampler2D drawn;
layout(push_constant) uniform Constants { uint mask; } pc;
layout(location = 0) out vec4 outColor;
void main()
{
    ivec2 pixel = ivec2(gl_FragCoord.xy);
    uvec4 before = uvec4(texelFetch(previous, pixel, 0) * 255.0 + 0.5);
    uvec4 after = uvec4(texelFetch(drawn, pixel, 0) * 255.0 + 0.5);
    uvec3 masked = uvec3(pc.mask & 0xFFu, (pc.mask >> 8) & 0xFFu, (pc.mask >> 16) & 0xFFu);
    uvec3 rgb = (after.rgb & ~masked) | (before.rgb & masked);
    outColor = vec4(vec3(rgb) / 255.0, float(after.a) / 255.0);
}