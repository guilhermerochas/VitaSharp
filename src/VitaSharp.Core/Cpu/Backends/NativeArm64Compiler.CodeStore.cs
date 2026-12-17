using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using VitaSharp.Core.Cpu.Native;

namespace VitaSharp.Core.Cpu.Backends;

/// <summary>
/// The code store (<see cref="CodeStore"/>) in the ARM64 backend: a block whose code an earlier session kept is installed
/// instead of translated, and a translated block is handed over to be kept. Both go into the arena the same way.
/// </summary>
public sealed unsafe partial class NativeArm64Compiler
{
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static StoredCode? t_stored;
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static List<CodeDependency>? t_readCode;

    /// <summary>The translation reads the code of <paramref name="other"/>: rewriting it drops the block
    /// (<paramref name="deps"/>), and a stored block is only used with the same code there.</summary>
    private static void AddDependency(List<uint> deps, Block other)
    {
        deps.Add(other.Start);
        deps.Add(other.End);
        if (CodeStore.Enabled)
        {
            (t_readCode ??= []).Add(new CodeDependency(other.Start, other.End, other.Thumb, other._encodingFingerprint));
        }
    }

    /// <summary>The block's code from the store, with this process's addresses, in the arena; null when it must be
    /// translated. The caller publishes it as any other, which refuses a block rewritten meanwhile.</summary>
    private CompiledBlock? Install(CodeStore store, Block b, Arm64Emitter.Runtime stubs, bool ahead)
    {
        long began = Stopwatch.GetTimestamp();
        StoredCode stored = t_stored ??= new StoredCode();
        if (!store.TryRead(b, stored))
        {
            return null;
        }

        NativeRuntime rt = NativeRuntime.Instance;
        int exits = stored.Exits.Count;
        int slotWords = exits * (stubs.PatchLinks ? 2 : 1);
        nint* slots = rt.AllocateSlots(slotWords);
        HostAddresses addresses = Arm64Emitter.HostAddressesOf(stubs, slots, slotWords);
        if (!CodeRelocation.Apply(stored.Code, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(stored.Relocations), addresses))
        {
            CodeStore.Refuse(CodeStore.Refusal.Damaged);
            return null;
        }

        foreach (uint exit in stored.Exits)
        {
            Jit.StaticExits?.Add((exit & ~1u, (exit & 1) != 0));
        }

        var parts = new EncodedParts(stored.HotBytes, stored.InstructionBytes, stored.FaultSites, stored.PatchSites);
        byte* code = PlaceCode(b, stored.Code, parts, slots, stubs.PatchLinks, ahead, out int size, out ushort moveRecord);
        var installed = new CompiledBlock(this, (nint)code, new NativeCodeInfo(size, exits, stored.UnloggedStores, Arm64: true, moveRecord));
        CodeStore.CountInstalled(stored.Code.Length, Stopwatch.GetTimestamp() - began);
        return installed;
    }

    /// <summary>Hands the block that was just translated over to the store.</summary>
    /// <param name="store">The store of the block's process.</param>
    /// <param name="b">The block.</param>
    /// <param name="ir">What it was translated to (its exits).</param>
    /// <param name="returnStack">Call exits have a second slot (<see cref="Arm64Emitter.UsesReturnStack"/>).</param>
    /// <param name="emitter">The emitter that encoded it, not used since.</param>
    /// <param name="encoded">The code as it was encoded: not linked to anything.</param>
    /// <param name="unlogged">See <see cref="NativeCodeInfo.UnloggedStores"/>.</param>
    /// <param name="mode">The process's mode before the translation (<see cref="CodeStore.ModeOf"/>).</param>
    /// <param name="codeChanges">The process's code changes before the translation.</param>
    private static void KeepCode(CodeStore store, Block b, IrBlock ir, bool returnStack, Arm64Emitter emitter, ReadOnlySpan<byte> encoded, bool unlogged,
        byte mode, long codeChanges)
    {
        StoredCode kept = t_stored ??= new StoredCode();
        kept.ClearLists();
        foreach (IrInst x in ir.Insts)
        {
            if (x.Op != IrOp.ExitStatic)
            {
                continue;
            }

            if ((x.Imm & 1) != 0)
            {
                return; // not an instruction's address: bit 0 of an exit is its instruction set
            }

            kept.Exits.Add(x.Imm | (x.Imm2 != 0 ? 1u : 0u));
            if (returnStack && x.Imm5 != 0)
            {
                kept.Exits.Add(x.Imm5);
            }
        }

        kept.SetCode(encoded);
        kept.Relocations.AddRange(emitter.Relocations);
        if (!CodeRelocation.Clear(kept.Code, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(kept.Relocations)))
        {
            return; // an address that only this process has and that the emitter did not name
        }

        kept.Start = b.Start;
        kept.End = b.End;
        kept.Thumb = b.Thumb;
        kept.Mode = mode;
        kept.Instructions = b._instructionCount;
        kept.Fingerprint = b._encodingFingerprint;
        kept.UnloggedStores = unlogged;
        kept.HotBytes = emitter.HotBytes;
        kept.InstructionBytes = emitter.InstructionBytes;
        kept.PatchSites.AddRange(emitter.PatchSites);
        kept.FaultSites.AddRange(emitter.FaultSites);
        kept.Dependencies.AddRange(t_readCode ??= []);
        store.Keep(b, kept, codeChanges);
    }

    /// <summary>What placing a block's code needs to know of it: see the properties of <see cref="Arm64Emitter"/>.</summary>
    private readonly record struct EncodedParts(int HotBytes, int InstructionBytes, List<(uint Start, uint End, uint Stub)> FaultSites, List<int> PatchSites);

    /// <summary>Puts a block's encoded code in the arena and says where its fault sites, patch sites and bytes are, unless
    /// that waits until the code is moved to where it runs (<paramref name="moveRecord"/> not 0,
    /// <see cref="NativeRuntime.HotCode"/>): a block translated <paramref name="ahead"/>. One that the guest waits for goes
    /// there at once, written a single time.</summary>
    private static byte* PlaceCode(Block b, ReadOnlySpan<byte> bytes, EncodedParts parts, nint* slots, bool patchLinks, bool ahead, out int size, out ushort moveRecord)
    {
        NativeRuntime rt = NativeRuntime.Instance;
        size = bytes.Length;
        moveRecord = 0;
        bool hotCode = NativeRuntime.HotCode && patchLinks && parts.HotBytes > 0;
        if (hotCode && !ahead)
        {
            byte* hot = rt.PlaceInHotCode(b, bytes, parts.HotBytes, parts.InstructionBytes, parts.FaultSites, parts.PatchSites, slots);
            if (hot != null)
            {
                Interlocked.Add(ref NativeX64Compiler.CodeBytes, size);
                NativeX64Compiler.CountBlock(b.InstLength);
                size = parts.HotBytes;
                return hot;
            }
        }
        else if (hotCode)
        {
            bytes = NativeRuntime.WithMoveRecord(bytes, parts.HotBytes, parts.InstructionBytes, parts.FaultSites, slots, out moveRecord);
            size = bytes.Length;
        }

        byte* code = rt.Code.Place(bytes, Jit.ReuseFreedCode);
        if (moveRecord == 0)
        {
            HostFaultAborts.Register((ulong)code, parts.FaultSites); // otherwise once it is where it runs
        }

        Interlocked.Add(ref NativeX64Compiler.CodeBytes, size); // one counter for both native backends (Report)
        NativeX64Compiler.CountBlock(b.InstLength);
        if (patchLinks)
        {
            for (int k = 0; k < parts.PatchSites.Count; k++)
            {
                if (parts.PatchSites[k] >= 0)
                {
                    slots[(k * 2) + 1] = (nint)(code + parts.PatchSites[k]);
                }
            }
        }

        if (moveRecord == 0)
        {
            rt.RegisterCode((nint)code, size, b); // otherwise once it is where it runs, as its fault sites
        }

        return code;
    }
}
