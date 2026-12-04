using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The compat kernel's message pipes, with and without a buffer. The bytes, counts and errors are the ones
/// pspautotests' threads/msgpipe recorded on a PSP.</summary>
public sealed partial class CompatKernelTests
{
    private const uint Full = 0;
    private const uint Asap = 1;
    private const uint ReceiversByPriority = 0x1000;
    private const string Send = "sceKernelSendMsgPipe";
    private const string Receive = "sceKernelReceiveMsgPipe";

    private static CompatPrxBuilder WithPipe(uint size, uint attributes = 0)
    {
        return WithObject("sceKernelCreateMsgPipe", 2, attributes, size, 0);
    }

    /// <summary>A thread of <see cref="Waiter"/> that receives four bytes into "bytes name".</summary>
    private static void Receiver(CompatPrxBuilder program, string name, uint size = 4, object? timeout = null)
    {
        Waiter(program, name, Receive, "bytes " + name, size, Full, "count " + name, timeout ?? 0).Data("bytes " + name, new byte[(int)size + 4]).Data("count " + name, new byte[4]);
    }

    private static void Sender(CompatPrxBuilder program, string name, string text, uint mode, object? timeout = null)
    {
        Waiter(program, name, Send, "bytes " + name, text.Length, mode, "count " + name, timeout ?? 0).Text("bytes " + name, text).Data("count " + name, new byte[4]);
    }

    /// <summary>The pipe's status goes to "status": the size, then from the tenth word on the attributes, the buffer, what
    /// is free and the two queues.</summary>
    private uint[] PipeStatus(CompatPrxBuilder program)
    {
        Assert.Equal(56u, Word(program, "status"));
        return [.. Enumerable.Range(10, 4).Select(i => Word(program, "status", i))];
    }

    private string? TextAt(CompatPrxBuilder program, string label)
    {
        return _kernel.Memory.ReadText(FirstModule + program.OffsetOf(label));
    }

    /// <summary>The waiting receivers share what is sent, whatever the pieces; with their priorities the best is first.</summary>
    [Theory]
    [InlineData(0x100u, 0u, 1_000_000, "msg1", "msg2", "msg3")]
    [InlineData(0x100u, 0u, 777, "msg1", "msg2", "msg3")]
    [InlineData(0u, 0u, 1_000_000, "msg1", "msg2", "msg3")]
    [InlineData(0u, 0u, 777, "msg1", "msg2", "msg3")]
    [InlineData(9u, ReceiversByPriority, 1_000_000, "msg3", "msg2", "msg1")]
    [InlineData(0u, ReceiversByPriority, 777, "msg3", "msg2", "msg1")]
    [InlineData(0x100u, ByPriority, 1_000_000, "msg1", "msg2", "msg3")]
    public void WhatIsSentGoesToTheReceiversInOrder(uint size, uint attributes, int slice, string first, string second, string third)
    {
        CompatPrxBuilder program = WithPipe(size, attributes);
        StartAndYield(StartAndYield(StartAndYield(program, "A", 0x33), "B", 0x32), "C", 0x31);
        Keep(CallObject(program, Send, "nine", 9, Full, "out", 0));
        KeepWord(program, "out", 0);
        Yield(Keep(CallObject(program, Send, "three", 3, Full, "out", "timeout")));
        KeepWord(program, "timeout", 0);
        CallObject(program, "sceKernelReferMsgPipeStatus", "status");
        ExitGame(program).Text("nine", "msg1msg2m").Text("three", "sg3");
        Receiver(program, "A");
        Receiver(program, "B");
        Receiver(program, "C");

        Assert.Equal([0u, 9u, 0u, 100u], RunSync(program, 4, slice));
        Assert.Equal((first, second, third), (TextAt(program, "bytes A"), TextAt(program, "bytes B"), TextAt(program, "bytes C")));
        Assert.Equal([4u, 4u, 4u], new[] { "A", "B", "C" }.Select(name => Word(program, "count " + name)));
        Assert.Equal([size, size, 0u, 0u], PipeStatus(program));
    }

    /// <summary>The waiting senders in the order they came or by priority; nobody goes past the first, and one that is
    /// content with a part ("as soon as possible") is done with it.</summary>
    [Theory]
    [InlineData(4u, 0u, Full, 1_000_000, "msg1", "msg2", "msg3", "3333")]
    [InlineData(4u, 0u, Full, 777, "msg1", "msg2", "msg3", "3333")]
    [InlineData(4u, ByPriority, Full, 1_000_000, "msgs", "g3g2", "m1ms", "3333")]
    [InlineData(0u, 0u, Full, 1_000_000, "msg1", "msg2", "msg3", "3333")]
    [InlineData(0u, ByPriority, Full, 777, "sg3g", "2m1m", "smsg", "3333")]
    [InlineData(4u, 0u, Asap, 1_000_000, "msg1", "g2ms", "", "3131")]
    [InlineData(0u, 0u, Asap, 777, "msg1", "g2ms", "", "3131")]
    public void TheSendersWaitForTheirTurn(uint size, uint attributes, uint mode, int slice, string first, string second, string third, string sent)
    {
        CompatPrxBuilder program = WithPipe(size, attributes);
        StartAndYield(StartAndYield(StartAndYield(StartAndYield(program, "A", 0x39), "B", 0x38), "C", 0x37), "D", 0x36);
        foreach (string label in new[] { "one", "two", "three" })
        {
            Yield(Keep(CallObject(program, Receive, label, 4, mode, "out", "timeout")));
        }

        ExitGame(program).Data("one", new byte[8]).Data("two", new byte[8]).Data("three", new byte[8]);
        Sender(program, "A", "msg", mode);
        Sender(program, "B", "1ms", mode);
        Sender(program, "C", "g2m", mode);
        Sender(program, "D", "sg3", mode);

        Assert.Equal([0u, 0u, mode == Asap ? CompatKernelError.WaitTimeout : 0u], RunSync(program, 3, slice));
        Assert.Equal((first, second, third), (TextAt(program, "one"), TextAt(program, "two"), TextAt(program, "three")));
        Assert.Equal(sent, string.Concat("ABCD".Select(name => Word(program, "count " + name))));
    }

    /// <summary>A receiver keeps the part it got when its time comes, the pipe is cancelled or it goes away; without a wait
    /// nothing of a part is taken.</summary>
    [Theory]
    [InlineData(8u, "sceKernelDelayThread", CompatKernelError.WaitTimeout)]
    [InlineData(0u, "sceKernelDelayThread", CompatKernelError.WaitTimeout)]
    [InlineData(8u, "sceKernelCancelMsgPipe", CompatKernelError.WaitCancelled)]
    [InlineData(0u, "sceKernelCancelMsgPipe", CompatKernelError.WaitCancelled)]
    [InlineData(8u, "sceKernelDeleteMsgPipe", CompatKernelError.WaitDeleted)]
    [InlineData(0u, "sceKernelDeleteMsgPipe", CompatKernelError.WaitDeleted)]
    public void AWaitThatEndsKeepsItsPart(uint size, string end, uint expected)
    {
        CompatPrxBuilder program = WithPipe(size);
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x30);
        Keep(CallObject(program, Send, "text", 6, Full, 0, 0));
        Keep(CallObject(program, "sceKernelTryReceiveMsgPipe", "one", 1, Full, "out"));
        _ = end == "sceKernelDelayThread" ? program.Set(A0, 20_000).Call(Threads, end) : CallObject(program, end, "sending", "receiving");
        Yield(program);
        KeepWord(KeepWord(program, "sending", 0), "receiving", 0);
        ExitGame(program).Text("text", "abcdef").Data("one", new byte[4]).Data("long", [0x10, 0x27, 0, 0]).Data("sending", [7, 0, 0, 0]).Data("receiving", [7, 0, 0, 0]);
        Receiver(program, "A");
        Receiver(program, "B", 4, "long");

        bool cancelled = expected == CompatKernelError.WaitCancelled;
        Assert.Equal([0u, CompatKernelError.MessagePipeEmpty, cancelled ? 0u : 7u, cancelled ? 1u : 7u], RunSync(program, 4));
        Assert.Equal(("abcd", "ef", 4u, 2u), (TextAt(program, "bytes A"), TextAt(program, "bytes B"), Word(program, "count A"), Word(program, "count B")));
        Assert.Equal((0u, expected), (Word(program, "result A"), Word(program, "result B")));
        uint left = Word(program, "long");
        Assert.True(expected == CompatKernelError.WaitTimeout ? left == 0 : left is > 6000 and < 10_000, $"{left}");
    }

    /// <summary>When the first sender in the queue gives up, the ones behind it that have room go on.</summary>
    [Fact]
    public void AnImpatientSenderDoesNotHoldTheOthersBack()
    {
        CompatPrxBuilder program = WithPipe(8);
        Keep(CallObject(program, Send, "text", 5, Full, 0, 0));
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x30);
        Keep(CallObject(program, "sceKernelTrySendMsgPipe", "text", 1, Full, "out"));
        CallObject(program, "sceKernelReferMsgPipeStatus", "status");
        program.Set(A0, 20_000).Call(Threads, "sceKernelDelayThread");
        Keep(CallObject(program, Receive, "all", 8, Asap, 0, 0));
        ExitGame(program).Text("text", "01234").Data("all", new byte[12]).Data("long", [0x10, 0x27, 0, 0]);
        Sender(program, "A", "abcd", Full, "long");
        Sender(program, "B", "xyz", Full);

        Assert.Equal([0u, CompatKernelError.MessagePipeFull, 0u], RunSync(program, 3));
        Assert.Equal([8u, 3u, 2u, 0u], PipeStatus(program));
        Assert.Equal(("01234xyz", 0u, 3u), (TextAt(program, "all"), Word(program, "count A"), Word(program, "count B")));
        Assert.Equal(("AB", CompatKernelError.WaitTimeout, 0u), (Output, Word(program, "result A"), Word(program, "result B")));
    }

    /// <summary>threads/msgpipe create, send, trysend, receive and tryreceive: the errors and what is free after them.</summary>
    [Fact]
    public void PipeCallsAnswerTheConsolesErrors()
    {
        CompatPrxBuilder program = WithPipe(16, 0x51FF);
        Keep(CallWith(program, "sceKernelCreateMsgPipe", A0, 0, 2, 0, 16, 0));
        Keep(CallWith(program, "sceKernelCreateMsgPipe", A0, "name", 1, 0, 16, 0));
        Keep(CallWith(program, "sceKernelCreateMsgPipe", A0, "name", 7, 0, 16, 0));
        Keep(CallWith(program, "sceKernelCreateMsgPipe", A0, "name", 2, 0x200, 16, 0));
        Keep(CallWith(program, "sceKernelCreateMsgPipe", A0, "name", 2, 0, 0xFFFFFFFF, 0));
        Keep(CallWith(program, Send, A0, 9999, "text", 4, Full, 0, 0));
        Keep(CallObject(program, Send, "text", 17, Asap, "out", 0));
        Keep(CallObject(program, Send, "text", 0xFFFFFFFF, Full, "out", 0));
        Keep(CallObject(program, Send, "text", 4, 2, "out", 0));
        KeepWord(program, "out", 0);
        Keep(CallObject(program, Send, 0, 0, Full, "out", 0));
        KeepWord(program, "out", 0);
        Keep(CallObject(program, "sceKernelTrySendMsgPipe", "text", 15, Full, "out"));
        Keep(CallObject(program, "sceKernelTrySendMsgPipe", "text", 2, Full, "out"));
        KeepWord(program, "out", 0);
        Keep(CallObject(program, Send, "text", 2, Full, "out", "timeout"));
        KeepWord(KeepWord(program, "out", 0), "timeout", 0);
        Keep(CallObject(program, "sceKernelTrySendMsgPipe", "text", 2, Asap, "out"));
        KeepWord(program, "out", 0);
        Keep(CallObject(program, "sceKernelCancelMsgPipe", 0, 0));
        CallObject(program, "sceKernelReferMsgPipeStatus", "status");
        Keep(CallObject(program, "sceKernelTryReceiveMsgPipe", "text", 1, Asap, "out"));
        KeepWord(program, "out", 0);
        Keep(CallObject(program, Receive, "text", 1, Asap, "out", "timeout"));
        Keep(CallObject(program, "sceKernelDeleteMsgPipe"));
        Keep(CallObject(program, "sceKernelDeleteMsgPipe"));
        Keep(CallObject(program, "sceKernelReferMsgPipeStatus", "status"));
        Keep(CallObject(program, "sceKernelCancelMsgPipe", 0, 0));
        for (int i = 0; i < 2; i++)
        {
            // the second one only fits when the first gave its buffer back
            CallWith(program, "sceKernelCreateMsgPipe", A0, "name", 2, 0, 0x1000000, 0).Address(T0, "object").Code(Sw(V0, T0, 0));
            Keep(CallObject(program, "sceKernelDeleteMsgPipe"));
        }

        ExitGame(program).Data("text", new byte[20]);

        Assert.Equal(
            [
                CompatKernelError.NoMemory, CompatKernelError.IllegalPermission, CompatKernelError.IllegalArgument, CompatKernelError.IllegalAttributes, CompatKernelError.NoMemory,
                CompatKernelError.UnknownMessagePipeId, CompatKernelError.IllegalSize, CompatKernelError.IllegalAddress, CompatKernelError.IllegalMode, 0xEE,
                0, 0, 0, CompatKernelError.MessagePipeFull, 15, CompatKernelError.WaitTimeout, 0, 0, 0, 1, 0, CompatKernelError.MessagePipeEmpty, 1, CompatKernelError.WaitTimeout,
                0, CompatKernelError.UnknownMessagePipeId, CompatKernelError.UnknownMessagePipeId, CompatKernelError.UnknownMessagePipeId, 0, 0,
            ],
            RunSync(program, 30));
        Assert.Equal([16u, 16u, 0u, 0u], PipeStatus(program));
        Assert.Equal(0x51FFu, Word(program, "status", 9));
    }

    /// <summary>What is sent while a receiver runs a callback waits for it, and the receiver goes on after its part.</summary>
    [Theory]
    [InlineData(0u)]
    [InlineData(4u)]
    public void ACallbackDoesNotLoseThePipesBytes(uint size)
    {
        CompatPrxBuilder program = WithPipe(size);
        StartAndYield(program, "start", 0x30);
        Keep(CallObject(program, Send, "text", 2, Full, 0, 0));
        Yield(CallCallback(program, "sceKernelNotifyCallback", 5));
        Keep(CallObject(program, Send, "rest", 2, Full, 0, 0));
        program.Set(A0, 20_000).Call(Threads, "sceKernelDelayThread");
        ExitGame(program).Text("text", "ab").Text("rest", "cd").Data("bytes", new byte[8]);
        Waiter(MakeCallback(Callback(program, 0, body => body.Set(A0, 5000).Call(Threads, "sceKernelDelayThread")).Label("start")), "A", Receive + "CB", "bytes", 4, Full, "out", 0);

        Assert.Equal([0u, 0u], RunSync(program, 2));
        Assert.Equal(("cA", "abcd", 4u, 0u), (Output, TextAt(program, "bytes"), Word(program, "out"), Word(program, "result A")));
    }

    /// <summary>The F8 says what a pipe holds and who waits for it to send or receive how much.</summary>
    [Fact]
    public void TheF8ListsThePipes()
    {
        CompatPrxBuilder program = WithPipe(8);
        StartAndYield(CallObject(program, Send, "text", 5, Full, 0, 0), "A", 0x30).Call(Threads, "sceKernelSleepThread");
        Sender(program.Text("text", "01234"), "A", "abcd", Full);
        program.Text("name", "object").Data("object", new byte[4]).Data("results", []);

        Run(Load(program.Build()));

        Assert.Contains(
            $"compat kernel: object {Word(program, "object")} message pipe object: owner none, holds 5 of 8 bytes, waiting object (sends 4 more bytes)",
            _kernel.DiagnosticLines());
    }
}
