#version 450
layout(set = 0, binding = 0) uniform sampler2D picture;
layout(push_constant) uniform Mapping {
    vec4 sourceX;
    vec4 sourceY;
    vec2 texel;
} mapping;
layout(location = 0) out vec4 color;
void main() {
    vec2 position = vec2(
        dot(mapping.sourceX.xy, gl_FragCoord.xy) + mapping.sourceX.z,
        dot(mapping.sourceY.xy, gl_FragCoord.xy) + mapping.sourceY.z);
    position = clamp(position, vec2(0.5), vec2(mapping.sourceX.w, mapping.sourceY.w));
    color = textureLod(picture, position * mapping.texel, 0.0);
}