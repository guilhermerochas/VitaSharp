using FFmpeg.AutoGen;

namespace VitaSharp.Core.Media;

/// <summary>The FFmpeg functions of <see cref="H264Encoder"/>, all from the same libraries. They are not the ones of
/// <see cref="ffmpeg"/> when the decoders are inside VitaSharp (<see cref="FFmpegLoader.EncoderLibraries"/>).</summary>
internal sealed class H264EncoderFunctions(IFunctionResolver libraries)
{
    public readonly vectors.avcodec_find_encoder_by_name_delegate FindEncoderByName =
        libraries.GetFunctionDelegate<vectors.avcodec_find_encoder_by_name_delegate>("avcodec", "avcodec_find_encoder_by_name", true);

    public readonly vectors.avcodec_find_encoder_delegate FindEncoder =
        libraries.GetFunctionDelegate<vectors.avcodec_find_encoder_delegate>("avcodec", "avcodec_find_encoder", true);

    public readonly vectors.avcodec_alloc_context3_delegate AllocContext =
        libraries.GetFunctionDelegate<vectors.avcodec_alloc_context3_delegate>("avcodec", "avcodec_alloc_context3", true);

    public readonly vectors.avcodec_open2_delegate Open =
        libraries.GetFunctionDelegate<vectors.avcodec_open2_delegate>("avcodec", "avcodec_open2", true);

    public readonly vectors.avcodec_free_context_delegate FreeContext =
        libraries.GetFunctionDelegate<vectors.avcodec_free_context_delegate>("avcodec", "avcodec_free_context", true);

    public readonly vectors.avcodec_send_frame_delegate SendFrame =
        libraries.GetFunctionDelegate<vectors.avcodec_send_frame_delegate>("avcodec", "avcodec_send_frame", true);

    public readonly vectors.avcodec_receive_packet_delegate ReceivePacket =
        libraries.GetFunctionDelegate<vectors.avcodec_receive_packet_delegate>("avcodec", "avcodec_receive_packet", true);

    public readonly vectors.av_packet_alloc_delegate AllocPacket =
        libraries.GetFunctionDelegate<vectors.av_packet_alloc_delegate>("avcodec", "av_packet_alloc", true);

    public readonly vectors.av_packet_unref_delegate UnrefPacket =
        libraries.GetFunctionDelegate<vectors.av_packet_unref_delegate>("avcodec", "av_packet_unref", true);

    public readonly vectors.av_packet_free_delegate FreePacket =
        libraries.GetFunctionDelegate<vectors.av_packet_free_delegate>("avcodec", "av_packet_free", true);

    public readonly vectors.av_frame_alloc_delegate AllocFrame =
        libraries.GetFunctionDelegate<vectors.av_frame_alloc_delegate>("avutil", "av_frame_alloc", true);

    public readonly vectors.av_frame_get_buffer_delegate GetFrameBuffer =
        libraries.GetFunctionDelegate<vectors.av_frame_get_buffer_delegate>("avutil", "av_frame_get_buffer", true);

    public readonly vectors.av_frame_make_writable_delegate MakeFrameWritable =
        libraries.GetFunctionDelegate<vectors.av_frame_make_writable_delegate>("avutil", "av_frame_make_writable", true);

    public readonly vectors.av_frame_free_delegate FreeFrame =
        libraries.GetFunctionDelegate<vectors.av_frame_free_delegate>("avutil", "av_frame_free", true);

    public readonly vectors.av_opt_set_delegate SetOption =
        libraries.GetFunctionDelegate<vectors.av_opt_set_delegate>("avutil", "av_opt_set", true);
}
