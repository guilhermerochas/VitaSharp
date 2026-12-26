namespace VitaSharp.Renderer.Vulkan;

/// <summary>The GLSL of the depth passes, whose text depends on the layout of the samples or on a ratio. The other shaders are
/// the text files of this folder (<see cref="BuiltinShaders"/>).</summary>
internal static class DepthShaders
{
    // 4X: Vulkan's standard 4x positions (0 top left, 1 top right, 2 bottom left, 3 bottom right). 2X: Vulkan's 2x
    // positions put sample 1 at (0.25, 0.25) above sample 0 at (0.75, 0.75); in a 4-sample image the 2X scene's upper
    // and lower samples are 0 (0.375, 0.125) and 3 (0.625, 0.875)
    private static readonly string[] s_unpackFetch =
    [
        "texelFetch(src, p >> 1, (p.y & 1) * 2 + (p.x & 1))",
        "texelFetch(src, ivec2(p.x, p.y >> 1), 1 - (p.y & 1))",
        "texelFetch(src, ivec2(p.x, p.y >> 1), (p.y & 1) * 3)",
    ];

    /// <summary>The unpack pass's fragment shader for a VulkanRenderer.UnpackLayout layout.</summary>
    public static string Unpack(int layout) => $$"""
#version 450
layout(set = 0, binding = 0) uniform sampler2DMS src;
void main() {
    ivec2 p = ivec2(gl_FragCoord.xy);
    gl_FragDepth = {{s_unpackFetch[layout]}}.r;
}
""";

    /// <summary>The one-sample depth texel that sample <paramref name="sample"/> of pixel p takes, for a
    /// VulkanRenderer.UnpackLayout layout (the positions of <see cref="s_unpackFetch"/>).</summary>
    private static string PackCoord(int layout, int sample) => layout switch
    {
        0 => $"ivec2(p.x * 2 + {sample & 1}, p.y * 2 + {sample >> 1})",
        1 => $"ivec2(p.x, p.y * 2 + {(sample == 1 ? 0 : 1)})",
        _ => $"ivec2(p.x, p.y * 2 + {(sample < 2 ? 0 : 1)})",
    };

    /// <summary>The pack pass's fragment shader for one sample of a VulkanRenderer.UnpackLayout layout (the draw's sample
    /// mask keeps the other samples).</summary>
    public static string Pack(int layout, int sample) => $$"""
#version 450
layout(set = 0, binding = 0) uniform sampler2D src;
void main() {
    ivec2 p = ivec2(gl_FragCoord.xy);
    gl_FragDepth = texelFetch(src, {{PackCoord(layout, sample)}}, 0).r;
}
""";

    /// <summary>The resample pass's fragment shader: destination texel p takes the source texel under its centre,
    /// <paramref name="ratioX"/> x <paramref name="ratioY"/> source texels per destination texel.</summary>
    public static string Resample(float ratioX, float ratioY) => FormattableString.Invariant($$"""
#version 450
layout(set = 0, binding = 0) uniform sampler2D src;
void main() {
    ivec2 p = ivec2(gl_FragCoord.xy * vec2({{ratioX:0.0###}}, {{ratioY:0.0###}}));
    gl_FragDepth = texelFetch(src, min(p, textureSize(src, 0) - 1), 0).r;
}
""");
}
