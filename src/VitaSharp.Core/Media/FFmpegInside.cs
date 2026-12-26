using FFmpeg.AutoGen;

namespace VitaSharp.Core.Media;

/// <summary>FFmpeg linked into VitaSharp itself: every function is found by its name in the one module, whatever library it
/// belongs to.</summary>
internal sealed class FFmpegInside(Func<string, nint> find) : FunctionResolverBase
{
    /// <summary>The functions that VitaSharp's code calls, but for <see cref="H264Encoder"/>'s: a build with FFmpeg inside
    /// exports each of these. (FFmpegInsideTests compares the list with the code.)</summary>
    internal static readonly string[] s_functions =
    [
        "av_buffer_ref",
        "av_buffer_unref",
        "av_channel_layout_default",
        "av_dict_get",
        "av_find_best_stream",
        "av_frame_alloc",
        "av_frame_free",
        "av_frame_unref",
        "av_free",
        "av_freep",
        "av_hwdevice_ctx_create",
        "av_hwdevice_find_type_by_name",
        "av_hwdevice_get_type_name",
        "av_hwframe_transfer_data",
        "av_log_set_level",
        "av_malloc",
        "av_mallocz",
        "av_packet_alloc",
        "av_packet_free",
        "av_packet_from_data",
        "av_packet_unref",
        "av_read_frame",
        "av_sample_fmt_is_planar",
        "av_seek_frame",
        "av_strerror",
        "avcodec_alloc_context3",
        "avcodec_find_decoder",
        "avcodec_flush_buffers",
        "avcodec_free_context",
        "avcodec_get_hw_config",
        "avcodec_open2",
        "avcodec_parameters_to_context",
        "avcodec_receive_frame",
        "avcodec_send_packet",
        "avcodec_version",
        "avformat_alloc_context",
        "avformat_close_input",
        "avformat_find_stream_info",
        "avformat_open_input",
        "avio_alloc_context",
        "avio_context_free",
    ];

    /// <summary>The first of <see cref="s_functions"/> that the build does not have; null when it has them all.</summary>
    internal string? Missing => Array.Find(s_functions, function => find(function) == 0);

    protected override string GetNativeLibraryName(string libraryName, int version) => libraryName;

    /// <summary>There is nothing to load; any value but 0 says that the library is there.</summary>
    protected override nint LoadNativeLibrary(string libraryName) => 1;

    protected override nint FindFunctionPointer(nint nativeLibraryHandle, string functionName) => find(functionName);
}
