using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.SaveState;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>Which application has the voice ports and the microphone (SceAppMgr 3.74, 0x81005d00): the one in front or the
/// system's chat behind it, by the chat's priority.</summary>
[Collection("guest")]
public sealed class AppMgrVoiceOwnerTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int None = -1, Voice = 2;

    private readonly HleHarness _harness = new(fixture, "appmgr-voice");
    private Emulator? _chat;

    public void Dispose()
    {
        _chat?.Dispose();
        _harness.Dispose();
    }

    private VitaSystem Vita => _harness.Emu.Vita;

    private void PrioritizeChat(int enable) => Assert.Equal(0, Call(_harness.Module<AppMgrShell>(), "sceAppMgrEnablePrioritizingSystemChat", enable));

    /// <summary>A second process of the system, declared as the system's chat, with the microphone open.</summary>
    private Emulator StartChat()
    {
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _chat = (Emulator)constructor.Invoke([_harness.Emu, null]);
        _chat.Access = ProgramAccess.Of(0, fromSystemSoftware: true, retailApplication: false);
        Assert.Equal(0, Call(_chat.Hle.Modules.OfType<AppMgr>().Single(), "sceAppMgrDeclareSystemChatApp"));
        Assert.True(Call(_chat.Hle.Modules.OfType<Audio>().Single(), "sceAudioInOpenPort", 0, 256, 16000, 0) > 0);
        Vita.SetForeground(_harness.Emu);
        return _chat;
    }

    [Fact]
    public void WithoutAChatTheApplicationInFrontTalks()
    {
        Audio audio = _harness.Module<Audio>();
        Vita.SetForeground(_harness.Emu);
        int main = Call(audio, "sceAudioOutOpenPort", 0, 256, 48000, 1);
        Assert.Equal((None, None), (Vita.VoiceOwner, Vita.SystemChatPid)); // another port is not a voice port
        int port = Call(audio, "sceAudioOutOpenPort", Voice, 256, 16000, 0);
        Assert.Equal(_harness.Emu.Pid, Vita.VoiceOwner);
        _harness.Emu.Suspend();
        Assert.Equal(None, Vita.VoiceOwner);
        _harness.Emu.Resume();
        Assert.Equal(_harness.Emu.Pid, Vita.VoiceOwner);
        Assert.Equal(0, Call(audio, "sceAudioOutReleasePort", port));
        Assert.Equal(None, Vita.VoiceOwner);
        Assert.Equal(0, Call(audio, "sceAudioOutReleasePort", main));
    }

    [Fact]
    public void AGameIsNotTheSystemsChat()
    {
        _harness.Emu.Access = new ProgramAccess(0x210000101CC404D8UL, new byte[ProgramAccess.CapabilitySize], false);
        Assert.Equal(unchecked((int)0x8080201F), Call(_harness.Module<AppMgr>(), "sceAppMgrDeclareSystemChatApp"));
        Assert.Equal(None, Vita.SystemChatPid);
    }

    [Fact]
    public void ThePriorityDecidesBetweenTheChatAndTheApplicationInFront()
    {
        Emulator chat = StartChat();
        Assert.Equal(None, Vita.VoiceOwner); // behind, without priority and without the ports before
        PrioritizeChat(1);
        Assert.Equal(chat.Pid, Vita.VoiceOwner);
        PrioritizeChat(0);
        Assert.Equal(chat.Pid, Vita.VoiceOwner); // it keeps them while nobody in front talks
        int port = Call(_harness.Module<Audio>(), "sceAudioOutOpenPort", Voice, 256, 16000, 0);
        Assert.Equal(_harness.Emu.Pid, Vita.VoiceOwner);
        PrioritizeChat(1);
        Assert.Equal(chat.Pid, Vita.VoiceOwner);
        Assert.Equal(0, Call(_harness.Module<Audio>(), "sceAudioOutReleasePort", port));
    }

    [Fact]
    public void AChatThatEndsLeavesThePorts()
    {
        Emulator chat = StartChat();
        PrioritizeChat(1);
        int pid = chat.Pid;
        Assert.Equal(pid, Vita.VoiceOwner);
        chat.EndProcess(0);
        Vita.WaitForProcessTasks();
        Assert.Equal((None, pid), (Vita.VoiceOwner, Vita.SystemChatPid)); // SceAppMgr keeps who declared itself
    }

    /// <summary>A save state has both; one of a build before them has no chat.</summary>
    [Fact]
    public void ASaveStateHasTheOwner()
    {
        Emulator chat = StartChat();
        PrioritizeChat(1);
        var writer = new SnapshotWriter();
        Vita.SaveAppMgr(writer);
        byte[] section = writer.Data.ToArray();
        Vita.DeclareSystemChat(None);
        Assert.Equal((None, None), (Vita.VoiceOwner, Vita.SystemChatPid));
        Vita.LoadAppMgr(section);
        Assert.Equal((chat.Pid, chat.Pid), (Vita.VoiceOwner, Vita.SystemChatPid));
        Vita.LoadAppMgr(section[..^8]);
        Assert.Equal((None, None), (Vita.VoiceOwner, Vita.SystemChatPid));
    }
}
