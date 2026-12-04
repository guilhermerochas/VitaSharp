using Silk.NET.OpenAL;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;
using VitaSharp.HostDevices;

namespace VitaSharp.Desktop.Host;

/// <summary>The Vita microphone from the OpenAL Soft the desktop app ships for its output.</summary>
public static class DesktopMicrophone
{
    /// <summary>The microphone for a setting: null when OpenAL Soft or its capture API is missing (the port stays silent).</summary>
    public static OpenAlMicrophone? TryCreate(MicrophoneSpec spec)
    {
        try
        {
            var alc = ALContext.GetApi(true);
            return OpenAlMicrophone.TryCreate(spec, name => alc.Context.GetProcAddress(name));
        }
        catch (Exception e)
        {
            Log.Warn($"Microphone: OpenAL unavailable ({e.Message}); the Vita microphone is silent");
            return null;
        }
    }
}
