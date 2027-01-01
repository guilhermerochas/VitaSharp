using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle;

/// <summary>
/// HLE functions implemented as guest ARM code instead of an SVC into C#. On the Vita these are user-mode library code
/// (libgxm's precomputed-state packing: a few loads and stores on memory whose layout is ours; SceLibKernel's TLS lookups
/// and small Clib copies and fills). As guest code they are
/// compiled with the caller's blocks and linked like any other call, so a call costs a few native instructions instead
/// of a round trip through the HLE dispatcher (on the phone, a native-to-managed transition per call; F1 2011 makes
/// thousands per frame). Each routine returns exactly what its C# twin in Gxm.cs returns, checks in the same order.
/// VITASHARP_HLE_GUEST_CODE=0 binds the C# versions again.
/// </summary>
public static class HleGuestCode
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable(EnvVars.HleGuestCode) is not ("0" or "off");

    // A32 encodings used below (condition in bits 31..28: E always, 0 EQ, 1 NE, 2 HS, 3 LO)
    const uint BxLr = 0xE12FFF1E;

    /// <summary>r0 = 0x805B0000 | low, when the condition holds, then return (MOVW, MOVT, BX LR under <paramref name="cond"/>).</summary>
    static uint[] ReturnGxmError(uint cond, uint low) =>
        [(cond << 28) | 0x03000000 | low, (cond << 28) | 0x0348005B, (cond << 28) | 0x012FFF1E];

    const uint ErrInvalidValue = 3, ErrInvalidPointer = 4; // SCE_GXM_ERROR_INVALID_VALUE / _POINTER low halves
    const uint EQ = 0x0, NE = 0x1, HS = 0x2, LO = 0x3;

    /// <summary>sceGxmPrecomputed{Vertex,Fragment}StateSetUniformBuffer(state, index, data) (Gxm.PrecomputedSetUniformBuffer).</summary>
    static readonly uint[] SetUniformBuffer =
    [
        0xE3500000, .. ReturnGxmError(EQ, ErrInvalidPointer), // cmp r0, #0 ; state == NULL
        0xE351000E, .. ReturnGxmError(HS, ErrInvalidValue),   // cmp r1, #14 ; index >= 14
        0xE3520000, .. ReturnGxmError(EQ, ErrInvalidPointer), // cmp r2, #0 ; data == NULL
        0xE1D030BA,                                           // ldrh r3, [r0, #10]   buffer count
        0xE1510003,                                           // cmp r1, r3
        0x3590300C,                                           // ldrlo r3, [r0, #12]  buffer array
        0x37832101,                                           // strlo r2, [r3, r1, lsl #2]
        0xE3A00000,                                           // mov r0, #0
        BxLr,
    ];

    /// <summary>sceGxmPrecomputed{Vertex,Fragment}StateSetAllUniformBuffers(state, bufferDataArray)
    /// (Gxm.PrecomputedSetAllUniformBuffers): NULL state or array is INVALID_POINTER; otherwise min(slot count, 14) words
    /// of the array go to the state's buffer array, forward, one word at a time (an overlapping array copies the same
    /// way as the C# loop). FIFA 13's render thread calls these ~680 times per frame.</summary>
    static readonly uint[] SetAllUniformBuffers =
    [
        0xE3500000,                                           // cmp r0, #0
        0x13510000,                                           // cmpne r1, #0
        .. ReturnGxmError(EQ, ErrInvalidPointer),             // state == NULL || array == NULL
        0xE1D020BA,                                           // ldrh r2, [r0, #10]   buffer count
        0xE352000E,                                           // cmp r2, #14
        0x83A0200E,                                           // movhi r2, #14        the non-default buffers only
        0xE590300C,                                           // ldr r3, [r0, #12]    buffer array
        0xE2522001,                                           // loop: subs r2, r2, #1
        0x2491C004,                                           // ldrhs r12, [r1], #4
        0x2483C004,                                           // strhs r12, [r3], #4
        0x2AFFFFFB,                                           // bhs loop
        0xE3A00000,                                           // mov r0, #0
        BxLr,
    ];

    /// <summary>sceGxmPrecomputed{Vertex,Fragment}StateGetDefaultUniformBuffer(state): buffer 14 when the state has 15 slots.</summary>
    static readonly uint[] GetDefaultUniformBuffer =
    [
        0xE1D010BA, // ldrh r1, [r0, #10]
        0xE351000F, // cmp r1, #15
        0x33A00000, // movlo r0, #0
        0x2590100C, // ldrhs r1, [r0, #12]
        0x25910038, // ldrhs r0, [r1, #56]
        BxLr,
    ];

    /// <summary>sceGxmSetPrecomputed{Vertex,Fragment}State(context, state): the context's guest word
    /// (<see cref="VitaSharp.Core.Gxm.GxmContext.PrecomputedVertexStateOffset"/>); a NULL context is ignored.</summary>
    static uint[] SetContextWord(uint offset) =>
    [
        0xE3500000,               // cmp r0, #0
        0x15801000 | offset,      // strne r1, [r0, #offset]
        BxLr,
    ];

    /// <summary>sceGxmSetCullMode(context, mode): the mode's low byte into the context's cull byte.</summary>
    static uint[] SetContextByte(uint offset) =>
    [
        0xE3500000,               // cmp r0, #0
        0x15C01000 | offset,      // strbne r1, [r0, #offset]
        BxLr,
    ];

    /// <summary>sceGxmSet{Front,Back}PolygonMode(context, mode): (byte)(mode >> 15) into the context's byte.</summary>
    static uint[] SetContextByteShift15(uint offset) =>
    [
        0xE3500000,               // cmp r0, #0
        0x11A017A1,               // lsrne r1, r1, #15
        0x15C01000 | offset,      // strbne r1, [r0, #offset]
        BxLr,
    ];

    /// <summary>sceGxmTextureSet{U,V}AddrModeSafe(texture, mode) (Gxm.cs): a NULL texture is INVALID_POINTER, a linear
    /// strided one is left alone (0), otherwise the 3-bit field at <paramref name="shift"/> of word 0 takes the mode.</summary>
    static uint[] SetAddrModeSafe(int shift) =>
    [
        0xE3500000, .. ReturnGxmError(EQ, ErrInvalidPointer), // cmp r0, #0
        0xE5902004,                                  // ldr r2, [r0, #4]
        0xE1A02EA2,                                  // lsr r2, r2, #29   texture type
        0xE3520006,                                  // cmp r2, #6        SCE_GXM_TEXTURE_LINEAR_STRIDED >> 29
        0x03A00000,                                  // moveq r0, #0
        0x012FFF1E,                                  // bxeq lr
        0xE5902000,                                  // ldr r2, [r0]
        shift == 6 ? 0xE3C22D07u : 0xE3C22038u,      // bic r2, r2, #(7 << shift)
        0xE2011007,                                  // and r1, r1, #7
        0xE1822001u | ((uint)shift << 7),            // orr r2, r2, r1, lsl #shift
        0xE5802000,                                  // str r2, [r0]
        0xE3A00000,                                  // mov r0, #0
        BxLr,
    ];

    /// <summary>The A32 modified-immediate field (rotation and 8 bits) of <paramref name="v"/>.</summary>
    static uint Imm(uint v)
    {
        for (int rot = 0; rot < 16; rot++)
        {
            uint r = rot == 0 ? v : (v << (2 * rot)) | (v >> (32 - 2 * rot));
            if (r <= 0xFF) return ((uint)rot << 8) | r;
        }
        throw new ArgumentException($"0x{v:X} is not an A32 modified immediate");
    }

    /// <summary>Linear strided texture (word 1's type field is SCE_GXM_TEXTURE_LINEAR_STRIDED): return 0 (Gxm.IsStrided).</summary>
    static readonly uint[] SkipStrided =
    [
        0xE5902004, // ldr r2, [r0, #4]
        0xE1A02EA2, // lsr r2, r2, #29
        0xE3520006, // cmp r2, #6
        0x03A00000, // moveq r0, #0
        0x012FFF1E, // bxeq lr
    ];

    /// <summary>sceGxmTextureSet*(texture, value) = Gxm.SetBits(texture, shift, bits, value) on word 0, after the linear
    /// strided check when <paramref name="strided"/>; <paramref name="boolean"/>: the value is value != 0.</summary>
    static uint[] SetTextureField(int shift, int bits, bool strided, bool boolean = false)
    {
        uint low = (1u << bits) - 1;
        return
        [
            .. (strided ? SkipStrided : []),
            0xE3500000, .. ReturnGxmError(EQ, ErrInvalidPointer), // cmp r0, #0
            0xE5902000,                                  // ldr r2, [r0]
            0xE3C22000 | Imm(low << shift),              // bic r2, r2, #mask
            .. (boolean ? (uint[])[0xE3510000, 0x13A01001] : []), // cmp r1, #0 ; movne r1, #1
            0xE2011000 | Imm(low),                       // and r1, r1, #low
            0xE1822001 | ((uint)shift << 7),             // orr r2, r2, r1, lsl #shift
            0xE5802000,                                  // str r2, [r0]
            0xE3A00000,                                  // mov r0, #0
            BxLr,
        ];
    }

    /// <summary>sceGxmTextureSetLodMin(texture, lodMin) (Gxm.cs): bits 0-1 of word 2 take lodMin >> 2, bits 26-27 of word 3
    /// take lodMin &amp; 3, each a SetBits with its own NULL check of the word's address.</summary>
    static readonly uint[] SetLodMin =
    [
        .. SkipStrided,
        0xE2903008,                // adds r3, r0, #8
        Branch(EQ, 6, 22),         // beq error
        0xE5932000,                // ldr r2, [r3]
        0xE3C22003,                // bic r2, r2, #3
        0xE1A0C121,                // lsr r12, r1, #2
        0xE20CC003,                // and r12, r12, #3
        0xE182200C,                // orr r2, r2, r12
        0xE5832000,                // str r2, [r3]
        0xE290300C,                // adds r3, r0, #12
        Branch(EQ, 14, 22),        // beq error
        0xE5932000,                // ldr r2, [r3]
        0xE3C22303,                // bic r2, r2, #0x0C000000
        0xE201C003,                // and r12, r1, #3
        0xE1822D0C,                // orr r2, r2, r12, lsl #26
        0xE5832000,                // str r2, [r3]
        0xE3A00000,                // mov r0, #0
        BxLr,                      // 21
        .. ReturnGxmError(0xE, ErrInvalidPointer), // 22 error
    ];

    /// <summary>sceGxmTextureGetType(texture): word 1 &amp; 0xE0000000.</summary>
    static readonly uint[] GetTextureType = [0xE5900004, 0xE2000000 | Imm(0xE0000000), BxLr]; // ldr r0, [r0, #4] ; and r0, r0, #0xE0000000

    /// <summary>sceGxmProgramGetDefaultUniformBufferSize(program): the word at +0x64, times 4.</summary>
    static readonly uint[] GetDefaultUniformBufferSize = [0xE5900064, 0xE1A00100, BxLr]; // ldr r0, [r0, #0x64] ; lsl r0, r0, #2

    /// <summary>Placeholder for an SVC into the routine's own C# version (<see cref="AddressOf"/> fills the index in):
    /// the cases a routine leaves to C#, entered with the caller's registers and stack.</summary>
    const uint FallbackSvc = 0xEF00FFFF;

    /// <summary>sceGxmSetUniformDataF(buffer, param, componentOffset, componentCount, source): the F32 parameters that
    /// are a single vector or an array of 1, 2 or 4 components (no per-element padding) copy componentCount words to
    /// buffer + resourceIndex * 4 + componentOffset * 4; every other case (and the errors after the NULL checks'
    /// INVALID_VALUE) is the C# version's.</summary>
    static readonly uint[] SetUniformDataF =
    [
        0xE92D0030,                                  // push {r4, r5}
        0xE59DC008,                                  // ldr r12, [sp, #8]   source (5th argument)
        0xE3500000,                                  // cmp r0, #0
        0x13510000,                                  // cmpne r1, #0
        0x135C0000,                                  // cmpne r12, #0
        0x08BD0030,                                  // popeq {r4, r5}
        .. ReturnGxmError(EQ, ErrInvalidPointer),
        0xE5D14004,                                  // ldrb r4, [r1, #4]
        0xE204500F,                                  // and r5, r4, #15
        0xE3550001,                                  // cmp r5, #1          a uniform
        0x18BD0030,                                  // popne {r4, r5}
        .. ReturnGxmError(NE, ErrInvalidValue),
        0xE1B04224,                                  // lsrs r4, r4, #4     type: F32 is 0
        0x1A000011,                                  // bne fallback
        0xE5915008,                                  // ldr r5, [r1, #8]    array size
        0xE3550001,                                  // cmp r5, #1
        0x15D15005,                                  // ldrbne r5, [r1, #5]
        0x1205500F,                                  // andne r5, r5, #15   component count
        0x13550001,                                  // cmpne r5, #1
        0x13550002,                                  // cmpne r5, #2        2 and 4 F32 components: elements
        0x13550004,                                  // cmpne r5, #4        need no padding (contiguous)
        0x1A000009,                                  // bne fallback
        0xE591500C,                                  // ldr r5, [r1, #12]   resource index
        0xE0800105,                                  // add r0, r0, r5, lsl #2
        0xE0800102,                                  // add r0, r0, r2, lsl #2
        0xE2533001,                                  // loop: subs r3, r3, #1
        0x249C5004,                                  // ldrhs r5, [r12], #4
        0x24805004,                                  // strhs r5, [r0], #4
        0x2AFFFFFB,                                  // bhs loop
        0xE3A00000,                                  // mov r0, #0
        0xE8BD0030,                                  // pop {r4, r5}
        BxLr,
        0xE8BD0030,                                  // fallback: pop {r4, r5} (r0-r3 and sp are the caller's)
        FallbackSvc,                                 // svc: the C# version
        BxLr,
    ];

    // ------------------------------------------------------------------ SceLibKernel's hot leaf functions
    //
    // A game's own code calls these thousands of times per frame (Sonic Mania's loader ~4,700 sceClibMemcpy and ~4,600
    // sceKernelGetTLSAddr per frame): through an SVC each one left native code for the C# dispatcher and came back,
    // which cost far more than the work. On the Vita they are user-mode SceLibKernel code too (the TLS lookups read
    // TPIDRURO, Clib's memcpy is a plain copy loop). Like PPSSPP's replacement table (Replace_memcpy & co. charge
    // ~10 + bytes / 4 cycles) and the inline TPIDRRO_EL0 read of Ryujinx's ARMeilleure, the common case never leaves
    // compiled code. Copies and fills longer than SmallCopy (where the host copy wins over the guest loop) and
    // overlapping copies whose destination is above the source (memmove's backward case) take the C# version.

    /// <summary>The longest copy or fill the guest loops below do themselves (bytes; above it the C# version runs).</summary>
    const uint SmallCopy = 256;
    const uint SmallCopyImm = 0xC01; // the A32 modified immediate of SmallCopy (0x01 ror 24)

    /// <summary>A32 B/BL-style branch from word <paramref name="from"/> to word <paramref name="to"/> of the same routine.</summary>
    static uint Branch(uint cond, int from, int to) => (cond << 28) | 0x0A000000 | ((uint)(to - from - 2) & 0xFFFFFF);

    const uint HI = 0x8, MI = 0x4, PL = 0x5;

    /// <summary>sceKernelGetThreadId(): the thread UID from the kernel TLS word TlsThreadId (Kernel/GuestThread.InitTls),
    /// which sits 0x800 - 4 bytes below TPIDRURO (the user TLS: GuestThread.Start).</summary>
    static readonly uint[] GetThreadId =
    [
        0xEE1D0F70, // mrc p15, 0, r0, c13, c0, 3   TPIDRURO
        0xE51007FC, // ldr r0, [r0, #-0x7FC]        kernel TLS word 1
        BxLr,
    ];

    /// <summary>sceKernelGetTLSAddr(key) (ThreadMgr.cs): kernel TLS base + key * 4 for key 0..0xFF, else NULL.</summary>
    static readonly uint[] GetTlsAddr =
    [
        0xE3500C01, // cmp r0, #0x100   (unsigned: a negative key is out of range too)
        0x23A00000, // movhs r0, #0
        0x212FFF1E, // bxhs lr
        0xEE1D1F70, // mrc p15, 0, r1, c13, c0, 3
        0xE2411B02, // sub r1, r1, #0x800
        0xE0810100, // add r0, r1, r0, lsl #2
        BxLr,
    ];

    /// <summary>sceClibMemcpy / _safe / Memmove(dst, src, len) (ProcessMgr.cs: memmove semantics, returns dst): a forward
    /// copy, 16 bytes per loop, then words, then bytes (unaligned word accesses are allowed on ARMv7). A copy whose
    /// destination lies in [src, src + len) needs the backward order: it falls back, like any copy over SmallCopy.</summary>
    static readonly uint[] Memcpy =
    [
        0xE3520000 | SmallCopyImm, //  0 cmp r2, #SmallCopy
        Branch(HI, 1, 31),         //  1 bhi fallback
        0xE040C001,                //  2 sub r12, r0, r1
        0xE15C0002,                //  3 cmp r12, r2         dst - src < len: dst inside the source
        Branch(LO, 4, 31),         //  4 blo fallback
        0xE1A0C000,                //  5 mov r12, r0         destination cursor (r0 is returned)
        0xE2522010,                //  6 subs r2, r2, #16
        Branch(LO, 7, 18),         //  7 blo words
        0xE4913004,                //  8 l16: ldr r3, [r1], #4
        0xE48C3004,                //  9 str r3, [r12], #4
        0xE4913004, 0xE48C3004,    // 10, 11
        0xE4913004, 0xE48C3004,    // 12, 13
        0xE4913004, 0xE48C3004,    // 14, 15
        0xE2522010,                // 16 subs r2, r2, #16
        Branch(HS, 17, 8),         // 17 bhs l16
        0xE292200C,                // 18 words: adds r2, r2, #12   (r2 = left - 4)
        Branch(MI, 19, 24),        // 19 bmi bytes
        0xE4913004,                // 20 w4: ldr r3, [r1], #4
        0xE48C3004,                // 21 str r3, [r12], #4
        0xE2522004,                // 22 subs r2, r2, #4
        Branch(PL, 23, 20),        // 23 bpl w4
        0xE2922004,                // 24 bytes: adds r2, r2, #4   (r2 = left, 0..3)
        0x012FFF1E,                // 25 bxeq lr
        0xE4D13001,                // 26 b1: ldrb r3, [r1], #1
        0xE4CC3001,                // 27 strb r3, [r12], #1
        0xE2522001,                // 28 subs r2, r2, #1
        Branch(NE, 29, 26),        // 29 bne b1
        BxLr,                      // 30
        FallbackSvc,               // 31 fallback: the C# version (r0-r2 untouched)
        BxLr,                      // 32
    ];

    /// <summary>sceClibMemset(dst, ch, len) (ProcessMgr.cs: the low byte of ch, returns dst), in the same shape as
    /// <see cref="Memcpy"/>.</summary>
    static readonly uint[] Memset =
    [
        0xE3520000 | SmallCopyImm, //  0 cmp r2, #SmallCopy
        Branch(HI, 1, 25),         //  1 bhi fallback
        0xE20110FF,                //  2 and r1, r1, #0xFF
        0xE1811401,                //  3 orr r1, r1, r1, lsl #8
        0xE1811801,                //  4 orr r1, r1, r1, lsl #16
        0xE1A0C000,                //  5 mov r12, r0
        0xE2522010,                //  6 subs r2, r2, #16
        Branch(LO, 7, 14),         //  7 blo words
        0xE48C1004,                //  8 l16: str r1, [r12], #4
        0xE48C1004, 0xE48C1004, 0xE48C1004, //  9-11
        0xE2522010,                // 12 subs r2, r2, #16
        Branch(HS, 13, 8),         // 13 bhs l16
        0xE292200C,                // 14 words: adds r2, r2, #12
        Branch(MI, 15, 19),        // 15 bmi bytes
        0xE48C1004,                // 16 w4: str r1, [r12], #4
        0xE2522004,                // 17 subs r2, r2, #4
        Branch(PL, 18, 16),        // 18 bpl w4
        0xE2922004,                // 19 bytes: adds r2, r2, #4
        0x012FFF1E,                // 20 bxeq lr
        0xE4CC1001,                // 21 b1: strb r1, [r12], #1
        0xE2522001,                // 22 subs r2, r2, #1
        Branch(NE, 23, 21),        // 23 bne b1
        BxLr,                      // 24
        FallbackSvc,               // 25 fallback
        BxLr,                      // 26
    ];

    // ------------------------------------------------------------------ lightweight mutexes
    //
    // The uncontended lock and unlock of a lightweight mutex, on its guest work area (Kernel/Sync.cs Mutex: +0 owner UID
    // with bit 31 = a thread sleeps on it, +8 count, +12 attributes, +16 UID, 0 once deleted), as the real SceLibKernel
    // does in user mode (and PPSSPP's/Linux's futex protocol): lock = LDREX/STREX 0 -> own UID, unlock = own UID -> 0.
    // Anything else (taken by another thread, a sleeper to wake, a bad argument, a deleted mutex) is the C# version's,
    // entered with the caller's registers. Games lock and unlock thousands of times per frame (F1 2011, FIFA 13,
    // Sonic Mania's loader), almost always uncontended.

    const uint GT = 0xC;
    const uint Dmb = 0xF57FF05B, Clrex = 0xF57FF01F;

    /// <summary>sceKernelLockLwMutex(CB)(work, count, timeout) / sceKernelTryLockLwMutex(work, count): only a count
    /// of 1 (threadmgr's ILLEGAL_COUNT for a count below 1, or above 1 without the recursive attribute, and the rare
    /// recursive count above 1 are the C# version's).</summary>
    static uint[] LwMutexLock()
    {
        var c = new List<uint>
        {
            0xE3500000,                // cmp r0, #0
            0,                         // beq slow (patched)
            0xE590C010,                // ldr r12, [r0, #16]   UID
            0xE35C0000,                // cmp r12, #0
            0,                         // beq slow
            0xE3510001,                // cmp r1, #1
            0,                         // bne slow
        };
        int loop = c.Count + 2;
        c.AddRange(
        [
            0xEE1D3F70,                // mrc p15, 0, r3, c13, c0, 3   TPIDRURO
            0xE51337FC,                // ldr r3, [r3, #-0x7FC]        thread UID (kernel TLS word 1)
            0xE190CF9F,                // loop: ldrex r12, [r0]
            0xE35C0000,                // cmp r12, #0
            0,                         // bne held
            0xE180CF93,                // strex r12, r3, [r0]
            0xE35C0000,                // cmp r12, #0
            Branch(NE, loop + 5, loop),// bne loop
            Dmb,                       // dmb ish
            0xE5801008,                // str r1, [r0, #8]      count
            0xE3A00000,                // mov r0, #0
            BxLr,
        ]);
        int held = c.Count;
        c.AddRange(
        [
            Clrex,                     // held: clrex
            0xE3CCC102,                // bic r12, r12, #0x80000000
            0xE15C0003,                // cmp r12, r3           ours: a recursive lock
            0,                         // bne slow
            0xE590C00C,                // ldr r12, [r0, #12]    attributes
            0xE31C0002,                // tst r12, #2           SCE_KERNEL_MUTEX_ATTR_RECURSIVE
            0,                         // beq slow (RECURSIVE error)
            0xE590C008,                // ldr r12, [r0, #8]
            0xE08CC001,                // add r12, r12, r1
            0xE580C008,                // str r12, [r0, #8]
            0xE3A00000,                // mov r0, #0
            BxLr,
        ]);
        int slow = c.Count;
        c.AddRange([FallbackSvc, BxLr]);
        c[1] = Branch(EQ, 1, slow);
        c[4] = Branch(EQ, 4, slow);
        c[6] = Branch(NE, 6, slow);
        c[loop + 2] = Branch(NE, loop + 2, held);
        c[held + 3] = Branch(NE, held + 3, slow);
        c[held + 6] = Branch(EQ, held + 6, slow);
        return [.. c];
    }

    /// <summary>sceKernelUnlockLwMutex(2)(work, count): the owner (no sleeper flagged) drops a count of 1; at 0 it
    /// swaps its UID back to 0, unless a sleeper flagged the word meanwhile (then the C# version hands the mutex to the
    /// head of its queue). Any other count is the C# version's (ILLEGAL_COUNT, or a rare recursive unlock).</summary>
    static readonly uint[] LwMutexUnlock =
    [
        0xE3500000,                // 0  cmp r0, #0
        Branch(EQ, 1, 31),         // 1  beq slow
        0xE590C010,                // 2  ldr r12, [r0, #16]
        0xE35C0000,                // 3  cmp r12, #0
        Branch(EQ, 4, 31),         // 4  beq slow
        0xE3510001,                // 5  cmp r1, #1
        Branch(NE, 6, 31),         // 6  bne slow
        0xEE1D3F70,                // 7  mrc p15, 0, r3, c13, c0, 3
        0xE51337FC,                // 8  ldr r3, [r3, #-0x7FC]
        0xE590C000,                // 9  ldr r12, [r0]
        0xE15C0003,                // 10 cmp r12, r3          ours and nobody flagged
        Branch(NE, 11, 31),        // 11 bne slow (NOT_OWNED, or a sleeper to wake)
        0xE5902008,                // 12 ldr r2, [r0, #8]
        0xE1510002,                // 13 cmp r1, r2
        Branch(GT, 14, 31),        // 14 bgt slow (UNLOCK_UDF)
        0xE0522001,                // 15 subs r2, r2, r1
        0x15802008,                // 16 strne r2, [r0, #8]   still held
        0x13A00000,                // 17 movne r0, #0
        0x112FFF1E,                // 18 bxne lr
        0xE5802008,                // 19 str r2, [r0, #8]     count 0, before the owner word frees it
        Dmb,                       // 20 dmb ish
        0xE190CF9F,                // 21 loop: ldrex r12, [r0]
        0xE15C0003,                // 22 cmp r12, r3
        Branch(NE, 23, 29),        // 23 bne contended
        0xE180CF92,                // 24 strex r12, r2, [r0]  (r2 = 0)
        0xE35C0000,                // 25 cmp r12, #0
        Branch(NE, 26, 21),        // 26 bne loop
        0xE3A00000,                // 27 mov r0, #0
        BxLr,                      // 28
        Clrex,                     // 29 contended: clrex
        0xE5801008,                // 30 str r1, [r0, #8]     the count back (it was exactly r1)
        FallbackSvc,               // 31 slow: the C# version
        BxLr,                      // 32
    ];

    /// <summary>sceKernelSignalLwCond / SignalLwCondAll(work): with no waiter queued (work area +8, Kernel/Sync.cs
    /// CondVar.LwQueuedOffset) a signal does nothing and returns 0; a waiter to release, a deleted cond (UID word 0),
    /// a NULL work area or a copy of the work area (+12 is not its own address: only the original carries the waiter
    /// count, CondVar.LwSelfOffset) go to the C# version.</summary>
    static readonly uint[] LwCondSignal =
    [
        0xE3500000,                // 0  cmp r0, #0
        Branch(EQ, 1, 12),         // 1  beq slow
        0xE590C000,                // 2  ldr r12, [r0]        UID
        0xE35C0000,                // 3  cmp r12, #0
        Branch(EQ, 4, 12),         // 4  beq slow
        0xE590C00C,                // 5  ldr r12, [r0, #12]   the work area's own address
        0xE15C0000,                // 6  cmp r12, r0
        Branch(NE, 7, 12),         // 7  bne slow (a copy)
        0xE590C008,                // 8  ldr r12, [r0, #8]    waiters queued
        0xE35C0000,                // 9  cmp r12, #0
        0x03A00000,                // 10 moveq r0, #0
        0x012FFF1E,                // 11 bxeq lr
        FallbackSvc,               // 12 slow
        BxLr,                      // 13
    ];

    // declared before every flag derived from it: static initializers run in textual order
    static readonly string? Mode = Environment.GetEnvironmentVariable(EnvVars.HleGuestCode);

    /// <summary>VITASHARP_HLE_GUEST_CODE=nolw: without the lightweight mutex and cond routines (A/B).</summary>
    static readonly bool LwMutexRoutines = Mode is not ("precomputed" or "gxm" or "nolw");

    static readonly (string Name, string Library, uint[] Code)[] LwMutexRoutineTable =
    [
        ("sceKernelLockLwMutex", LibKernel, LwMutexLock()),
        ("sceKernelLockLwMutexCB", LibKernel, LwMutexLock()),
        ("sceKernelTryLockLwMutex", LibKernel, LwMutexLock()),
        ("sceKernelUnlockLwMutex", LibKernel, LwMutexUnlock),
        ("sceKernelUnlockLwMutex2", LibKernel, LwMutexUnlock),
        ("sceKernelSignalLwCond", LibKernel, LwCondSignal),
        ("sceKernelSignalLwCondAll", LibKernel, LwCondSignal),
    ];

    // ------------------------------------------------------------------ libgxm context state setters
    //
    // Killzone calls these ~1,100 times per frame (program binds, region clip, depth/stencil, viewport and visibility
    // index per draw): on the Vita they are libgxm user code writing the context's state words. An immediate context
    // with the guest layout (Gxm/GxmContext.GuestStateFlagOffset = 1) keeps that state in its own 128 guest bytes, so
    // the setters are stores there; a context without it (deferred contexts, contexts restored from older save states)
    // takes the C# version. A NULL context is ignored, as in C#.

    static uint Ctx(uint offset) => offset; // readability: a GxmContext field offset (all < 0x100)

    /// <summary>The prologue of every context setter: NULL returns, no guest layout goes to C# (the routine's last two
    /// words are FallbackSvc, BxLr; <paramref name="length"/> is the routine's total word count).</summary>
    static uint[] ContextPrologue(int length) =>
    [
        0xE3500000,                // 0 cmp r0, #0
        0x012FFF1E,                // 1 bxeq lr
        0xE5D0C000 | Ctx(VitaSharp.Core.Gxm.GxmContext.GuestStateFlagOffset), // 2 ldrb r12, [r0, #flag]
        0xE31C0000 | VitaSharp.Core.Gxm.GxmContext.GuestStateFlag,         // 3 tst r12, #state in guest memory
        Branch(EQ, 4, length - 2), // 4 beq fallback
    ];

    /// <summary>MOV r12, #1 ; STRB r12, [r0, #mark of <paramref name="group"/>]: the setter marks the group it writes
    /// (Gxm/GxmContext.DirtyOffset), so a draw reads only the marked groups again.</summary>
    static uint[] MarkGroup(int group) =>
    [
        0xE3A0C001,                                                                  // mov r12, #1
        0xE5C0C000 | (VitaSharp.Core.Gxm.GxmContext.DirtyOffset + (uint)group),     // strb r12, [r0, #mark]
    ];

    /// <summary>A setter of the state group (the routine's stores in <paramref name="body"/>, which returns).</summary>
    static uint[] ContextRoutine(params uint[] body) => ContextRoutine(VitaSharp.Core.Gxm.GxmContext.GroupState, body);

    static uint[] ContextRoutine(int group, uint[] body)
    {
        uint[] mark = MarkGroup(group);
        int length = 5 + mark.Length + body.Length + 2;
        return [.. ContextPrologue(length), .. mark, .. body, FallbackSvc, BxLr];
    }

    const uint StrR1 = 0xE5801000, StrbR1 = 0xE5C01000;

    /// <summary>A word argument stored as is (program handles, visibility indices).</summary>
    static uint[] SetCtxWord(uint offset, int group) => ContextRoutine(group, [StrR1 | offset, BxLr]);

    /// <summary>sceGxmSet{Front,Back}DepthFunc: (byte)(func &gt;&gt; 22).</summary>
    static uint[] SetCtxDepthFunc(uint offset) => ContextRoutine(0xE1A01B21, StrbR1 | offset, BxLr); // lsr r1, r1, #22

    /// <summary>sceGxmSet{Front,Back}{DepthWrite,FragmentProgram}Enable: enabled is 0, stored as 1.</summary>
    static uint[] SetCtxEnabledIfZero(uint offset) =>
        ContextRoutine(0xE3510000, 0x03A01001, 0x13A01000, StrbR1 | offset, BxLr); // cmp r1, #0 ; moveq r1, #1 ; movne r1, #0

    /// <summary>sceGxmSetTwoSidedEnable: any non-zero mode is on.</summary>
    static readonly uint[] SetTwoSided =
        ContextRoutine(0xE3510000, 0x13A01001, StrbR1 | VitaSharp.Core.Gxm.GxmContext.TwoSidedOffset, BxLr); // cmp r1, #0 ; movne r1, #1

    const uint FrontRef = VitaSharp.Core.Gxm.GxmContext.FrontStencilOffset + 6, BackRef = VitaSharp.Core.Gxm.GxmContext.BackStencilOffset + 6;

    /// <summary>sceGxmSetFrontStencilRef: the front reference, and the back one too while two-sided mode is off.</summary>
    static readonly uint[] SetFrontStencilRef = ContextRoutine(
        StrbR1 | FrontRef,                                                   // strb r1, [r0, #front ref]
        0xE5D0C000 | VitaSharp.Core.Gxm.GxmContext.TwoSidedOffset,           // ldrb r12, [r0, #two-sided]
        0xE35C0000,                                                          // cmp r12, #0
        0x05C01000 | BackRef,                                                // strbeq r1, [r0, #back ref]
        BxLr);

    /// <summary>sceGxmSet{Front,Back}StencilFunc(ctx, func, stencilFail, depthFail, depthPass, compareMask, writeMask):
    /// func &gt;&gt; 25, the three ops &amp; 7, the masks; the front one also sets the back state while two-sided mode is off
    /// (the six bytes copied, the reference left alone).</summary>
    static uint[] SetCtxStencilFunc(uint b, bool front) =>
        ContextRoutine(
        [
            0xE1A01CA1,                // lsr r1, r1, #25
            StrbR1 | b,                // strb r1, [r0, #b]
            0xE2022007,                // and r2, r2, #7
            0xE5C02000 | (b + 1),      // strb r2, [r0, #b + 1]
            0xE2033007,                // and r3, r3, #7
            0xE5C03000 | (b + 2),      // strb r3, [r0, #b + 2]
            0xE59DC000,                // ldr r12, [sp]       depthPass
            0xE20CC007,                // and r12, r12, #7
            0xE5C0C000 | (b + 3),      // strb r12, [r0, #b + 3]
            0xE59DC004,                // ldr r12, [sp, #4]   compareMask
            0xE5C0C000 | (b + 4),      // strb r12, [r0, #b + 4]
            0xE59DC008,                // ldr r12, [sp, #8]   writeMask
            0xE5C0C000 | (b + 5),      // strb r12, [r0, #b + 5]
            .. (front ?
            (uint[])[
                0xE5D0C000 | VitaSharp.Core.Gxm.GxmContext.TwoSidedOffset, // ldrb r12, [r0, #two-sided]
                0xE35C0000,            // cmp r12, #0
                0x112FFF1E,            // bxne lr
                0xE590C000 | b,        // ldr r12, [r0, #b]        func and the three ops
                0xE580C000 | VitaSharp.Core.Gxm.GxmContext.BackStencilOffset,           // str r12, [r0, #back]
                0xE1D0C0B0 | ((b + 4) & 0xF) | (((b + 4) >> 4) << 8),                   // ldrh r12, [r0, #b + 4]   the masks
                0xE1C0C0B0 | ((VitaSharp.Core.Gxm.GxmContext.BackStencilOffset + 4) & 0xF) | (((VitaSharp.Core.Gxm.GxmContext.BackStencilOffset + 4) >> 4) << 8), // strh
            ] : []),
            BxLr,
        ]);

    const uint ClipBase = VitaSharp.Core.Gxm.GxmContext.ClipOffset, ViewportBase = VitaSharp.Core.Gxm.GxmContext.ViewportOffset,
        SetFlags = VitaSharp.Core.Gxm.GxmContext.SetFlagsOffset;

    /// <summary>sceGxmSetRegionClip(ctx, mode, xMin, yMin, xMax, yMax): mode &gt;&gt; 30, the four bounds, the "region clip
    /// set" flag.</summary>
    static readonly uint[] SetRegionClip = ContextRoutine(
        0xE1A01F21,                                                   // lsr r1, r1, #30
        StrbR1 | VitaSharp.Core.Gxm.GxmContext.RegionClipModeOffset,  // strb r1, [r0, #mode]
        0xE5802000 | ClipBase,                                        // str r2, [r0, #clip]
        0xE5803000 | (ClipBase + 4),                                  // str r3, [r0, #clip + 4]
        0xE59DC000,                                                   // ldr r12, [sp]
        0xE580C000 | (ClipBase + 8),                                  // str r12, [r0, #clip + 8]
        0xE59DC004,                                                   // ldr r12, [sp, #4]
        0xE580C000 | (ClipBase + 12),                                 // str r12, [r0, #clip + 12]
        0xE5D0C000 | SetFlags,                                        // ldrb r12, [r0, #flags]
        0xE38CC000 | VitaSharp.Core.Gxm.GxmContext.RegionClipSetFlag, // orr r12, r12, #region clip set
        0xE5C0C000 | SetFlags,                                        // strb r12, [r0, #flags]
        BxLr);

    /// <summary>VSTR s<paramref name="s"/>, [r0, #offset].</summary>
    static uint Vstr(int s, uint offset) => 0xED800A00 | ((uint)(s & 1) << 22) | ((uint)(s >> 1) << 12) | (offset / 4);

    /// <summary>sceGxmSetViewport(ctx, xOffset, xScale, yOffset, yScale, zOffset, zScale): the six floats (s0-s5, hard-float
    /// ABI) in that order, the "viewport set" flag.</summary>
    static readonly uint[] SetViewport = ContextRoutine(
        Vstr(0, ViewportBase), Vstr(1, ViewportBase + 4), Vstr(2, ViewportBase + 8),
        Vstr(3, ViewportBase + 12), Vstr(4, ViewportBase + 16), Vstr(5, ViewportBase + 20),
        0xE5D0C000 | SetFlags,                                        // ldrb r12, [r0, #flags]
        0xE38CC000 | VitaSharp.Core.Gxm.GxmContext.ViewportSetFlag,   // orr r12, r12, #viewport set
        0xE5C0C000 | SetFlags,                                        // strb r12, [r0, #flags]
        BxLr);

    // ------------------------------------------------------------------ libgxm context binding setters
    //
    // FIFA 13 calls these ~630 times per frame (a stream, uniform buffer or texture per draw): on the Vita, libgxm user
    // code storing into the context. A context with the guest bindings (GuestStateFlagOffset byte & GuestBindingsFlag,
    // Gxm/GxmContext.StreamsOffset) keeps them in its guest memory, so the valid calls are stores there; a NULL context or
    // pointer, an index out of range or a context without the guest bindings goes to the C# version, which returns the
    // error (SCE_GXM_ERROR_INVALID_POINTER / _INVALID_VALUE, in its order) or stores the binding.

    /// <summary>ADD r12, r0, #<paramref name="value"/> (an ARM modified immediate: 8 bits rotated by an even amount).</summary>
    static uint AddR12R0(uint value)
    {
        for (int rotation = 0; rotation < 16; rotation++)
        {
            uint imm8 = System.Numerics.BitOperations.RotateLeft(value, rotation * 2);
            if (imm8 <= 0xFF)
            {
                return 0xE280C000 | ((uint)rotation << 8) | imm8;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>The prologue and epilogue of a binding setter (r0 context, r1 index, r2 pointer): NULL context or pointer,
    /// no guest bindings, index &gt;= <paramref name="limit"/>: the C# version; then <paramref name="body"/>, which
    /// returns.</summary>
    static uint[] BindingRoutine(uint limit, int group, params uint[] body)
    {
        const int Prologue = 9;
        uint[] mark = MarkGroup(group);
        int fallback = Prologue + mark.Length + body.Length;
        return
        [
            0xE3500000,                                                          // 0 cmp r0, #0
            Branch(EQ, 1, fallback),                                             // 1 beq fallback
            0xE3520000,                                                          // 2 cmp r2, #0
            Branch(EQ, 3, fallback),                                             // 3 beq fallback
            0xE5D0C000 | Ctx(VitaSharp.Core.Gxm.GxmContext.GuestStateFlagOffset), // 4 ldrb r12, [r0, #flag]
            0xE31C0000 | VitaSharp.Core.Gxm.GxmContext.GuestBindingsFlag,       // 5 tst r12, #bindings in guest memory
            Branch(EQ, 6, fallback),                                             // 6 beq fallback
            0xE3510000 | limit,                                                  // 7 cmp r1, #limit
            Branch(HS, 8, fallback),                                             // 8 bhs fallback
            .. mark,
            .. body,
            FallbackSvc,
            BxLr,
        ];
    }

    /// <summary>sceGxmSetVertexStream / sceGxmSet{Vertex,Fragment}UniformBuffer(ctx, index, data): the word at
    /// <paramref name="offset"/> + index * 4.</summary>
    static uint[] SetBindingWord(uint offset, uint limit, int group) => BindingRoutine(limit, group,
        AddR12R0(offset),          // add r12, r0, #offset
        0xE78C2101,                // str r2, [r12, r1, lsl #2]
        0xE3A00000,                // mov r0, #0
        BxLr);

    /// <summary>sceGxmSetFragmentTexture(ctx, index, texture): the texture's 16 bytes at the time of the call (the C#
    /// version reads them then too).</summary>
    static readonly uint[] SetFragmentTexture = BindingRoutine(16, VitaSharp.Core.Gxm.GxmContext.GroupFragmentTextures,
        AddR12R0(VitaSharp.Core.Gxm.GxmContext.FragmentTexturesOffset), // add r12, r0, #textures
        0xE08CC201,                // add r12, r12, r1, lsl #4
        0xE5920000,                // ldr r0, [r2]
        0xE5921004,                // ldr r1, [r2, #4]
        0xE5923008,                // ldr r3, [r2, #8]
        0xE592200C,                // ldr r2, [r2, #12]
        0xE58C0000,                // str r0, [r12]
        0xE58C1004,                // str r1, [r12, #4]
        0xE58C3008,                // str r3, [r12, #8]
        0xE58C200C,                // str r2, [r12, #12]
        0xE3A00000,                // mov r0, #0
        BxLr);

    /// <summary>On on the phone (not readonly: tests switch it): the binding setters below are bound and new
    /// immediate contexts keep their bindings in guest memory. Off: their C# versions are bound, as before.</summary>
    internal static bool ContextBindings = Enabled && Mode is not ("precomputed" or "nogxmctx")
        && Gpu.GpuWorkerDefaults.GuestBindings(Gpu.GpuWorkerDefaults.Phone);

    static readonly (string Name, string Library, uint[] Code)[] ContextBindingRoutines =
    [
        ("sceGxmSetVertexStream", Gxm, SetBindingWord(VitaSharp.Core.Gxm.GxmContext.StreamsOffset, 16, VitaSharp.Core.Gxm.GxmContext.GroupStreams)),
        ("sceGxmSetVertexUniformBuffer", Gxm, SetBindingWord(VitaSharp.Core.Gxm.GxmContext.VertexUniformBuffersOffset, VitaSharp.Core.Gxm.GxmContext.BoundUniformBuffers, VitaSharp.Core.Gxm.GxmContext.GroupVertexUniformBuffers)),
        ("sceGxmSetFragmentUniformBuffer", Gxm, SetBindingWord(VitaSharp.Core.Gxm.GxmContext.FragmentUniformBuffersOffset, VitaSharp.Core.Gxm.GxmContext.BoundUniformBuffers, VitaSharp.Core.Gxm.GxmContext.GroupFragmentUniformBuffers)),
        ("sceGxmSetFragmentTexture", Gxm, SetFragmentTexture),
    ];

    /// <summary>VITASHARP_HLE_GUEST_CODE=nogxmctx: contexts without the guest layout, the setters below on SVCs (A/B).</summary>
    public static readonly bool ContextState = Enabled && Mode is not ("precomputed" or "nogxmctx");

    static readonly (string Name, string Library, uint[] Code)[] ContextStateRoutines =
    [
        ("sceGxmSetVertexProgram", Gxm, SetCtxWord(VitaSharp.Core.Gxm.GxmContext.VertexProgramOffset, VitaSharp.Core.Gxm.GxmContext.GroupPrograms)),
        ("sceGxmSetFragmentProgram", Gxm, SetCtxWord(VitaSharp.Core.Gxm.GxmContext.FragmentProgramOffset, VitaSharp.Core.Gxm.GxmContext.GroupPrograms)),
        ("sceGxmSetFrontVisibilityTestIndex", Gxm, SetCtxWord(VitaSharp.Core.Gxm.GxmContext.VisFrontIndexOffset, VitaSharp.Core.Gxm.GxmContext.GroupState)),
        ("sceGxmSetBackVisibilityTestIndex", Gxm, SetCtxWord(VitaSharp.Core.Gxm.GxmContext.VisBackIndexOffset, VitaSharp.Core.Gxm.GxmContext.GroupState)),
        ("sceGxmSetFrontDepthFunc", Gxm, SetCtxDepthFunc(VitaSharp.Core.Gxm.GxmContext.FrontDepthFuncOffset)),
        ("sceGxmSetBackDepthFunc", Gxm, SetCtxDepthFunc(VitaSharp.Core.Gxm.GxmContext.BackDepthFuncOffset)),
        ("sceGxmSetFrontDepthWriteEnable", Gxm, SetCtxEnabledIfZero(VitaSharp.Core.Gxm.GxmContext.FrontDepthWriteOffset)),
        ("sceGxmSetBackDepthWriteEnable", Gxm, SetCtxEnabledIfZero(VitaSharp.Core.Gxm.GxmContext.BackDepthWriteOffset)),
        ("sceGxmSetFrontFragmentProgramEnable", Gxm, SetCtxEnabledIfZero(VitaSharp.Core.Gxm.GxmContext.FrontFragmentEnableOffset)),
        ("sceGxmSetBackFragmentProgramEnable", Gxm, SetCtxEnabledIfZero(VitaSharp.Core.Gxm.GxmContext.BackFragmentEnableOffset)),
        ("sceGxmSetTwoSidedEnable", Gxm, SetTwoSided),
        ("sceGxmSetFrontStencilRef", Gxm, SetFrontStencilRef),
        ("sceGxmSetBackStencilRef", Gxm, ContextRoutine(StrbR1 | BackRef, BxLr)),
        ("sceGxmSetFrontStencilFunc", Gxm, SetCtxStencilFunc(VitaSharp.Core.Gxm.GxmContext.FrontStencilOffset, front: true)),
        ("sceGxmSetBackStencilFunc", Gxm, SetCtxStencilFunc(VitaSharp.Core.Gxm.GxmContext.BackStencilOffset, front: false)),
        ("sceGxmSetRegionClip", Gxm, SetRegionClip),
        ("sceGxmSetViewport", Gxm, SetViewport),
    ];

    // ------------------------------------------------------------------ GXP program parameter queries
    //
    // Reads of the program blob the game owns (VitaSharp.Gxm.Shader/Gxp.cs layout): the parameter table at +0x28 (relative),
    // its count at +0x24, 16 bytes per parameter (name offset, category | type << 4, components | container << 4,
    // semantic, semantic index | cube << 4, array size, resource index). Killzone asks ~80 per frame.

    /// <summary>sceGxmProgramGetParameter(program, index): the index-th entry, NULL past the count (a NULL program: C#).</summary>
    static readonly uint[] ProgramGetParameter =
    [
        0xE3500000,        // 0 cmp r0, #0
        Branch(EQ, 1, 11), // 1 beq fallback
        0xE5902024,        // 2 ldr r2, [r0, #0x24]  count
        0xE1510002,        // 3 cmp r1, r2
        0x23A00000,        // 4 movhs r0, #0
        0x212FFF1E,        // 5 bxhs lr
        0xE5902028,        // 6 ldr r2, [r0, #0x28]  table offset
        0xE0800002,        // 7 add r0, r0, r2
        0xE2800028,        // 8 add r0, r0, #0x28
        0xE0800201,        // 9 add r0, r0, r1, lsl #4
        BxLr,              // 10
        FallbackSvc,       // 11
        BxLr,              // 12
    ];

    static readonly (string Name, string Library, uint[] Code)[] ProgramParameterRoutines =
    [
        ("sceGxmProgramGetParameter", Gxm, ProgramGetParameter),
        ("sceGxmProgramParameterGetName", Gxm, [0xE3500000, 0x15901000, 0x10800001, BxLr]),     // cmp r0, #0 ; ldrne r1, [r0] ; addne r0, r0, r1
        ("sceGxmProgramParameterGetCategory", Gxm, [0xE5D00004, 0xE200000F, BxLr]),             // ldrb r0, [r0, #4] ; and r0, r0, #15
        ("sceGxmProgramParameterGetType", Gxm, [0xE5D00004, 0xE1A00220, BxLr]),                 // ldrb r0, [r0, #4] ; lsr r0, r0, #4
        ("sceGxmProgramParameterGetComponentCount", Gxm, [0xE5D00005, 0xE200000F, BxLr]),       // ldrb r0, [r0, #5] ; and r0, r0, #15
        ("sceGxmProgramParameterGetContainerIndex", Gxm, [0xE5D00005, 0xE1A00220, BxLr]),       // ldrb r0, [r0, #5] ; lsr r0, r0, #4
        ("sceGxmProgramParameterGetSemantic", Gxm, [0xE5D01004, 0xE311000F, 0x05D00006, 0x13A00000, BxLr]), // attributes only: ldrb r1, [r0, #4] ; tst r1, #15 ; ldrbeq r0, [r0, #6] ; movne r0, #0
        ("sceGxmProgramParameterGetSemanticIndex", Gxm, [0xE5D00007, 0xE200000F, BxLr]),        // ldrb r0, [r0, #7] ; and r0, r0, #15
        ("sceGxmProgramParameterGetArraySize", Gxm, [0xE5900008, BxLr]),                        // ldr r0, [r0, #8]
        ("sceGxmProgramParameterGetResourceIndex", Gxm, [0xE590000C, BxLr]),                    // ldr r0, [r0, #12]
        ("sceGxmProgramParameterIsSamplerCube", Gxm, [0xE5D00007, 0xE1A00220, 0xE2000001, BxLr]), // ldrb r0, [r0, #7] ; lsr r0, r0, #4 ; and r0, r0, #1
        // sceGxmPrecomputedDrawSetVertexStream(state, index, data): the C# checks in order; a stream the program does not
        // read (index >= the slot count at +12) has no slot and is not written
        ("sceGxmPrecomputedDrawSetVertexStream", Gxm,
        [
            0xE3500000, .. ReturnGxmError(EQ, ErrInvalidPointer), // cmp r0, #0
            0xE3510010, .. ReturnGxmError(HS, ErrInvalidValue),   // cmp r1, #16
            0xE3520000, .. ReturnGxmError(EQ, ErrInvalidPointer), // cmp r2, #0
            0xE1D030BC,                                           // ldrh r3, [r0, #12]  slots
            0xE1510003,                                           // cmp r1, r3
            0x35903008,                                           // ldrlo r3, [r0, #8]  stream array
            0x37832101,                                           // strlo r2, [r3, r1, lsl #2]
            0xE3A00000,                                           // mov r0, #0
            BxLr,
        ]),
    ];

    /// <summary>VITASHARP_HLE_GUEST_CODE=precomputed: only the precomputed-state routines (not the context's cull and
    /// polygon-mode setters); =gxm: only libgxm's routines (not SceLibKernel's).</summary>
    static readonly bool ContextModes = Mode != "precomputed";
    static readonly bool KernelRoutines = Mode is not ("precomputed" or "gxm");
    /// <summary>=notex: without the texture-control-word and program-header routines (A/B).</summary>
    static readonly bool TextureRoutines = Mode is not ("precomputed" or "notex");

    const string Gxm = "SceGxm", LibKernel = "SceLibKernel";

    static readonly (string Name, string Library, uint[] Code)[] ContextModeRoutines =
    [
        ("sceGxmSetCullMode", Gxm, SetContextByte(VitaSharp.Core.Gxm.GxmContext.CullModeOffset)),
        ("sceGxmSetFrontPolygonMode", Gxm, SetContextByteShift15(VitaSharp.Core.Gxm.GxmContext.FrontPolygonModeOffset)),
        ("sceGxmSetBackPolygonMode", Gxm, SetContextByteShift15(VitaSharp.Core.Gxm.GxmContext.BackPolygonModeOffset)),
    ];

    static readonly (string Name, string Library, uint[] Code)[] KernelLeafRoutines =
    [
        ("sceKernelGetThreadId", LibKernel, GetThreadId),
        ("sceKernelGetTLSAddr", LibKernel, GetTlsAddr),
        ("sceClibMemcpy", LibKernel, Memcpy),
        ("sceClibMemcpy_safe", LibKernel, Memcpy),
        ("sceClibMemmove", LibKernel, Memcpy),
        ("sceClibMemset", LibKernel, Memset),
    ];

    static readonly (string Name, string Library, uint[] Code)[] TextureAndProgramRoutines =
    [
        ("sceGxmTextureGetType", Gxm, GetTextureType),
        ("sceGxmTextureSetUAddrMode", Gxm, SetTextureField(6, 3, strided: false)),
        ("sceGxmTextureSetVAddrMode", Gxm, SetTextureField(3, 3, strided: false)),
        ("sceGxmTextureSetMagFilter", Gxm, SetTextureField(12, 2, strided: false)),
        ("sceGxmTextureSetMinFilter", Gxm, SetTextureField(10, 2, strided: true)),
        ("sceGxmTextureSetMipFilter", Gxm, SetTextureField(9, 1, strided: true, boolean: true)),
        ("sceGxmTextureSetLodBias", Gxm, SetTextureField(21, 6, strided: true)),
        ("sceGxmTextureSetLodMin", Gxm, SetLodMin),
        ("sceGxmProgramGetDefaultUniformBufferSize", Gxm, GetDefaultUniformBufferSize),
    ];

    static readonly (string Name, string Library, uint[] Code)[] SetAllUniformBuffersRoutineTable =
    [
        ("sceGxmPrecomputedVertexStateSetAllUniformBuffers", Gxm, SetAllUniformBuffers),
        ("sceGxmPrecomputedFragmentStateSetAllUniformBuffers", Gxm, SetAllUniformBuffers),
    ];

    static readonly (string Name, string Library, uint[] Code)[] Routines =
    [
        ("sceGxmPrecomputedVertexStateSetUniformBuffer", Gxm, SetUniformBuffer),
        ("sceGxmPrecomputedFragmentStateSetUniformBuffer", Gxm, SetUniformBuffer),
        ("sceGxmPrecomputedVertexStateGetDefaultUniformBuffer", Gxm, GetDefaultUniformBuffer),
        ("sceGxmPrecomputedFragmentStateGetDefaultUniformBuffer", Gxm, GetDefaultUniformBuffer),
        ("sceGxmSetPrecomputedVertexState", Gxm, SetContextWord(VitaSharp.Core.Gxm.GxmContext.PrecomputedVertexStateOffset)),
        ("sceGxmSetPrecomputedFragmentState", Gxm, SetContextWord(VitaSharp.Core.Gxm.GxmContext.PrecomputedFragmentStateOffset)),
        ("sceGxmTextureSetUAddrModeSafe", Gxm, SetAddrModeSafe(6)),
        ("sceGxmTextureSetVAddrModeSafe", Gxm, SetAddrModeSafe(3)),
        ("sceGxmSetUniformDataF", Gxm, SetUniformDataF),
        .. (TextureRoutines ? TextureAndProgramRoutines : []),
        .. (ContextModes ? ContextModeRoutines : []),
        .. (KernelRoutines ? KernelLeafRoutines : []),
        .. (LwMutexRoutines ? LwMutexRoutineTable : []),
        .. (ContextState ? ContextStateRoutines : []),
        .. ContextBindingRoutines,
        .. (TextureRoutines ? ProgramParameterRoutines : []),
        .. SetAllUniformBuffersRoutineTable,
    ];

    static readonly Dictionary<uint, int> RoutineByNid = BuildNidTable();

    static Dictionary<uint, int> BuildNidTable()
    {
        var d = new Dictionary<uint, int>();
        for (int i = 0; i < Routines.Length; i++)
            foreach (var n in NidDatabase.LookupName(Routines[i].Name))
                if (n.Library == Routines[i].Library) d[n.Nid] = i;
        return d;
    }

    /// <summary>True when <paramref name="nid"/> has a guest-code implementation that is in use.</summary>
    public static bool Has(uint nid) => Enabled && RoutineByNid.TryGetValue(nid, out int index) && InUse(index);

    /// <summary>The binding setters are placed with the others and bound only with <see cref="ContextBindings"/>.</summary>
    static bool InUse(int routine) => ContextBindings || !ContextBindingRoutines.Contains(Routines[routine]);

    // the routines of each address space use (AddressSpace.Id) and HLE registry (the SVC numbers of the fallbacks are the
    // registry's: processes sharing one space, or tests, each get their own copy): written once, on the first import
    static readonly Dictionary<(AddressSpace, int, object), uint[]> Placed = new();

    static uint NidOf(int routine) => NidDatabase.LookupName(Routines[routine].Name).First(n => n.Library == Routines[routine].Library).Nid;

    /// <summary>Guest address (ARM) of the routine for <paramref name="nid"/> in the calling thread's address space, or 0.
    /// <paramref name="svcIndexOf"/> gives the SVC number of a NID's C# version (for <see cref="FallbackSvc"/>) in the registry
    /// <paramref name="owner"/> (null: the delegate itself names it).</summary>
    public static uint AddressOf(uint nid, GuestMemory memory, Func<uint, uint> svcIndexOf, object? owner = null)
    {
        if (!Enabled || !RoutineByNid.TryGetValue(nid, out int index) || !InUse(index) || AddressSpace.Current is not { } space) return 0;
        lock (Placed)
        {
            var key = (space, space.Id, owner ?? svcIndexOf);
            if (!Placed.TryGetValue(key, out var addrs)) Placed[key] = addrs = Place(memory, svcIndexOf, reuse: false);
            BoundImports[index]++;
            return addrs[index];
        }
    }

    /// <summary>Per routine: how many times an import was bound to it (<see cref="AddressOf"/>) since the host process
    /// started. Calls into guest code never reach the HLE dispatcher, so they have no per-call count.</summary>
    static readonly long[] BoundImports = new long[Routines.Length];

    /// <summary>The functions bound to guest code, for the "PERF hle calls" line (F8): "name xN" (N = imports bound),
    /// in routine order; empty when none was bound.</summary>
    public static string BoundSummary()
    {
        var parts = new List<string>();
        lock (Placed)
        {
            for (int i = 0; i < Routines.Length; i++)
            {
                if (BoundImports[i] > 0)
                {
                    parts.Add($"{Routines[i].Name} x{BoundImports[i]}");
                }
            }
        }

        return string.Join(", ", parts);
    }

    /// <summary>The process of registry <paramref name="owner"/> ended: its routines' addresses are forgotten (the key
    /// holds the registry, and with it the whole emulated system, for as long as the host process lives).</summary>
    public static void Forget(object owner)
    {
        lock (Placed)
        {
            var ended = new List<(AddressSpace, int, object)>();
            foreach ((AddressSpace, int, object) key in Placed.Keys)
            {
                if (ReferenceEquals(key.Item3, owner))
                {
                    ended.Add(key);
                }
            }

            foreach ((AddressSpace, int, object) key in ended)
            {
                Placed.Remove(key);
            }
        }
    }

    /// <summary>The name of the guest memory block holding the routines (also the name the code cache records them by).</summary>
    public const string BlockName = "HLE guest code";

    /// <summary>The routines were written into the calling thread's address space at (address, size): code outside every
    /// module that the code precompilation records like a module's (<see cref="Cpu.CodeCache.CodeRegionPlaced"/>).</summary>
    public static event Action<uint, uint>? CodePlaced;

    /// <summary>Writes every routine into guest memory (fallback SVCs resolved through <paramref name="svcIndexOf"/>) and
    /// returns their addresses; <paramref name="reuse"/>: a block of the calling space that already holds exactly this
    /// image (a save state of this build) is used instead of a new one.</summary>
    static uint[] Place(GuestMemory memory, Func<uint, uint> svcIndexOf, bool reuse)
    {
        var image = new List<uint>();
        var offsets = new uint[Routines.Length];
        for (int i = 0; i < Routines.Length; i++)
        {
            offsets[i] = (uint)image.Count * 4;
            foreach (uint w in Routines[i].Code) image.Add(w == FallbackSvc ? 0xEF000000 | (svcIndexOf(NidOf(i)) & 0xFFFFFF) : w);
        }
        uint bytes = (uint)image.Count * 4, at = 0;
        if (reuse)
            foreach (var b in OwnBlocks(memory))
                if (b.Size >= bytes && GuestMemory.ReadSpan(b.Address, (int)bytes).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(image))))
                { at = b.Address; break; }
        if (at == 0)
        {
            at = memory.Alloc(bytes, BlockName, MemoryRegion.User, 16);
            for (int i = 0; i < image.Count; i++) GuestMemory.W32(at + (uint)i * 4, image[i]);
            CodePlaced?.Invoke(at, bytes);
        }
        var addrs = new uint[Routines.Length];
        for (int i = 0; i < addrs.Length; i++) addrs[i] = at + offsets[i];
        return addrs;
    }

    /// <summary>The guest-code blocks of the calling thread's address space.</summary>
    static IEnumerable<GuestMemory.Block> OwnBlocks(GuestMemory memory)
    {
        var space = AddressSpace.Current;
        return memory.Blocks().Where(b => b.Name == BlockName && (b.Space == null || ReferenceEquals(b.Space, space)));
    }

    /// <summary>
    /// After a save state load (memory and the HLE function table restored): the routines placed in this session are
    /// gone with the old memory, and the restored memory holds the saved session's, from the build that saved it (or
    /// none: a state from before a routine existed keeps SVC stubs). Places this build's routines again, in the calling
    /// space for registry <paramref name="owner"/> (reusing a restored block that already holds them), and returns a test
    /// for "an address in a guest-code block of the restored memory", for <see cref="Linker.RebindHleStubs"/>.
    /// </summary>
    public static Func<uint, bool> Replace(GuestMemory memory, Func<uint, uint> svcIndexOf, object owner)
    {
        var old = OwnBlocks(memory).Select(b => (b.Address, b.Size)).ToArray();
        bool InOld(uint a) { foreach (var (s, n) in old) if (a - s < n) return true; return false; }
        if (!Enabled || AddressSpace.Current is not { } space) return InOld;
        lock (Placed)
        {
            foreach (var k in Placed.Keys.Where(k => ReferenceEquals(k.Item3, owner)).ToList()) Placed.Remove(k);
            Placed[(space, space.Id, owner)] = Place(memory, svcIndexOf, reuse: true);
        }
        return InOld;
    }
}
