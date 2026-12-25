#version 450
layout(location = 0) in vec4 inPosition;
layout(location = 1) in vec2 inUv;
layout(location = 2) in vec4 inColor;
layout(location = 3) in vec4 inColor1;
layout(location = 4) in float inFog;
layout(location = 5) in float inQ;
layout(push_constant) uniform Constants { vec2 size; int flags; int textureFunction; vec4 environment; ivec4 alpha; vec4 fog; ivec4 colorTest; ivec4 dither; } pc;
layout(location = 0) out vec4 vColor;
layout(location = 1) out vec3 vUvq;
layout(location = 2) out vec4 vColor1;
layout(location = 3) out float vFog;
void main()
{
    float w = inPosition.w;
    vec2 ndc = inPosition.xy / pc.size * 2.0 - 1.0;
    gl_Position = vec4(ndc * w, inPosition.z * w, w);
    gl_PointSize = 1.0;
    vColor = inColor;
    vUvq = vec3(inUv, inQ);
    vColor1 = inColor1;
    vFog = inFog;
}