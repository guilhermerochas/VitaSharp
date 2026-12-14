using System.Buffers.Binary;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Translated code kept by one session and installed by the next (<see cref="CodeStore"/>). A session here is a sandbox of
/// its own (another trampoline, another dispatch table, other link slots) with its own block cache and store; the second one
/// must run the installed code as the interpreter runs the guest code, and translate whenever the guest code, the code
/// after it or the module's address is not the one of the file.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const uint StoredTarget = CodeBase + 0x40;
    private const ulong StoredImage = 0x5353_0001;

    /// <summary>add r0, r0, #3; b StoredTarget: its translation reads the target, which overwrites r1 and the flags.</summary>
    private static readonly uint[] s_branchToTarget = [0xE280_0003, 0xEA00_000D];

    private static readonly uint[] s_storedTarget = [0xE3A0_1005, 0xE350_0000, 0xE12F_FF1E]; // mov r1, #5; cmp r0, #0; bx lr

    private sealed class StoredSession : IDisposable
    {
        public IArm64Runner Runner { get; } = Arm64Runner.Create();
        public BlockCache Cache { get; } = new();
        public CodeStore Store { get; }

        public StoredSession(string directory, uint moduleStart = CodeBase, ulong image = StoredImage)
        {
            Store = new CodeStore(directory, Cache, CodeStore.KeyOf(Runner.Stubs));
            Cache.Store = Store;
            Store.Open(new LoadedModule
            {
                Name = "stored",
                ImageHash = image,
                Segments = { [0] = new SegmentInfo(moduleStart, 0x8100_0000, 0x1000) },
            });
        }

        /// <summary>The block's code, from the store or translated; the block counts as one that ran.</summary>
        public (Block Block, nint Entry, bool Installed) Compile(uint address, bool thumb)
        {
            long before = CodeStore.Installed;
            Block block = Cache.Get(address, thumb);
            block.FirstRan = 1;
            CompiledBlock compiled = NativeArm64Compiler.Instance.Compile(block, Runner.Stubs, successors: Cache.Successors)!;
            return (block, compiled.NativeEntry, CodeStore.Installed != before);
        }

        public void Dispose()
        {
            Store.Dispose();
            Cache.Store = null;
            Runner.Dispose();
        }
    }

    /// <summary>Runs <paramref name="test"/> with the store on and an empty folder.</summary>
    private void WithStore(Action<string> test)
    {
        EnsureGuestPages();
        string directory = Path.Combine(Path.GetTempPath(), "vitasharp-codestore-" + Guid.NewGuid().ToString("N"));
        bool enabled = CodeStore.Enabled;
        CodeStore.Enabled = true;
        try
        {
            GuestMemory.Span(CodeBase, 0x1000).Clear();
            test(directory);
        }
        finally
        {
            CodeStore.Enabled = enabled;
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static void WriteWords(uint address, uint[] words)
    {
        foreach (uint word in words)
        {
            GuestMemory.Write(address, word);
            address += 4;
        }
    }

    /// <summary>A session that translates the block at the code base and writes the file; the target was decoded before, as
    /// it is in a game whose code already ran.</summary>
    private static void FirstSession(string directory, bool thumb = false, ulong image = StoredImage)
    {
        using var session = new StoredSession(directory, image: image);
        session.Cache.Get(StoredTarget, false);
        Assert.False(session.Compile(CodeBase, thumb).Installed);
        session.Store.Save(final: true);
    }

    /// <summary>The state after the code at <paramref name="entry"/> is the interpreter's, from the same random state.</summary>
    private static void AssertAsInterpreted(StoredSession session, Block block, nint entry)
    {
        CpuState* s = CpuState.Allocate();
        try
        {
            var state = new RandomState(new Random(11));
            void Start()
            {
                state.Apply(s, block.Thumb);
                s->MemBase = GuestMemory.Base;
                s->R[15] = block.Start;
                s->R[0] = DataBase + 0x200;
                s->R[1] = DataBase + 0x300;
                s->R[13] = DataBase + 0x100;
            }

            // the interpreter gets a block decoded now: the code in memory is what counts
            Start();
            Snapshot interpreted = Take(s, Guard(() => CpuCore.Interpret(s, BlockBuilder.Build(block.Start, block.Thumb))));
            Start();
            Snapshot native = Take(s, Guard(() => RunArm64(session.Runner, s, entry)));
            Assert.Equal("", Diff(interpreted, native));
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    [Arm64SandboxTheory]
    [InlineData("E3500000,0A000001")]                   // cmp r0, #0; beq
    [InlineData("E2800001,EB000010")]                   // add; bl
    [InlineData("E5901004,E5802008,E12FFF1E")]          // ldr, str, bx lr
    [InlineData("F2220411,E12FFF1E")]                   // vqshl.s32: a callout
    [InlineData("E1910F9F,E2800001,E1812F90,EAFFFFFE")] // ldrex, add, strex
    [InlineData("E3000000,E3470100,E0811000,E12FFF1E")] // movw/movt: a constant in the literal pool
    public void AStoredBlockRunsAsTheOneTranslatedNow(string words)
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, [.. words.Split(',').Select(word => Convert.ToUInt32(word, 16))]);
            FirstSession(directory);
            using var second = new StoredSession(directory);
            (Block block, nint entry, bool installed) = second.Compile(CodeBase, false);
            Assert.True(installed, CodeStore.Text());
            AssertAsInterpreted(second, block, entry);
        });
    }

    /// <summary>The second session has its guest memory somewhere else on the host.</summary>
    [Arm64SandboxFact]
    public void AStoredBlockRunsWithAnotherMemoryBase()
    {
        if (!fx.Memory.SeparateSpaces)
        {
            return;
        }

        WithStore(directory =>
        {
            uint[] words = [0xE590_1004, 0xE580_2008, 0xE12F_FF1E]; // ldr r1, [r0, #4]; str r2, [r0, #8]; bx lr
            WriteWords(CodeBase, words);
            FirstSession(directory);
            byte* firstBase = GuestMemory.Base;
            AddressSpace space = fx.Memory.CreateSpace("stored code");
            try
            {
                using AddressSpace.Activation activation = AddressSpace.Use(space);
                Assert.True(firstBase != GuestMemory.Base);
                fx.Memory.MapFixed(CodeBase, 0x1000, "stored code");
                fx.Memory.MapFixed(DataBase, DataSize, "stored data");
                WriteWords(CodeBase, words);
                using var second = new StoredSession(directory);
                second.Cache.Space = space;
                (Block block, nint entry, bool installed) = second.Compile(CodeBase, false);
                Assert.True(installed, CodeStore.Text());
                AssertAsInterpreted(second, block, entry);
            }
            finally
            {
                fx.Memory.ReleaseSpace(space);
            }
        });
    }

    [Arm64SandboxTheory]
    [InlineData(false)] // the block's own code
    [InlineData(true)]  // the code its translation read after it
    public void AStoredBlockWhoseGuestCodeChangedIsTranslated(bool target)
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            WriteWords(StoredTarget, s_storedTarget);
            FirstSession(directory);
            using (var same = new StoredSession(directory))
            {
                (Block unchanged, _, bool installed) = same.Compile(CodeBase, false);
                Assert.True(installed, CodeStore.Text());
                Assert.NotNull(unchanged._deps); // the case does depend on the target
            }

            if (target)
            {
                GuestMemory.Write(StoredTarget, 0xE1A0_2001u); // mov r2, r1: r1 is read now
            }
            else
            {
                GuestMemory.Write(CodeBase, 0xE280_0004u); // add r0, r0, #4
            }

            CodeStore.Refusal reason = target ? CodeStore.Refusal.Dependency : CodeStore.Refusal.GuestCode;
            long refused = CodeStore.Refused(reason);
            using var second = new StoredSession(directory);
            (Block block, nint entry, bool again) = second.Compile(CodeBase, false);
            Assert.False(again);
            Assert.Equal(refused + 1, CodeStore.Refused(reason));
            AssertAsInterpreted(second, block, entry);
        });
    }

    /// <summary>The code after the block is rewritten while the block is installed. Before the check, the check sees it;
    /// after the check, the invalidation finds the block by its dependencies, and a dropped block is not published
    /// (<see cref="CodeRewrittenWhilePublishedTests"/>). The order is forced with the store's test points.</summary>
    [Arm64SandboxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void CodeRewrittenWhileAStoredBlockIsInstalledIsSeen(bool beforeTheCheck)
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            WriteWords(StoredTarget, s_storedTarget);
            FirstSession(directory);
            using var second = new StoredSession(directory);
            int rewrites = 0;
            void Rewrite(Block installing)
            {
                var writer = new Thread(() =>
                {
                    GuestMemory.Write(StoredTarget, 0xE1A0_2001u); // mov r2, r1
                    second.Cache.Invalidate(StoredTarget, 4);
                });
                writer.Start();
                writer.Join();
                rewrites++;
            }

            if (beforeTheCheck)
            {
                second.Store.DependenciesRegistered = Rewrite;
            }
            else
            {
                second.Store.GuestCodeChecked = Rewrite;
            }

            (Block block, _, bool installed) = second.Compile(CodeBase, false);
            second.Store.DependenciesRegistered = null;
            second.Store.GuestCodeChecked = null;
            Assert.Equal(1, rewrites);
            Assert.Equal(!beforeTheCheck, installed);
            Assert.True(block.Invalidated);

            (Block fresh, nint entry, bool again) = second.Compile(CodeBase, false);
            Assert.NotSame(block, fresh);
            Assert.False(again);
            AssertAsInterpreted(second, fresh, entry);
        });
    }

    /// <summary>A block whose guest code changed during its translation is not written: its record would have the old code
    /// under the new fingerprint.</summary>
    [Arm64SandboxFact]
    public void ABlockTranslatedWhileGuestCodeChangedIsNotKept()
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            WriteWords(StoredTarget, s_storedTarget);
            using (var first = new StoredSession(directory))
            {
                first.Cache.Get(StoredTarget, false);
                Block block = first.Cache.Get(CodeBase, false);
                block.FirstRan = 1;
                Block? Successor(uint address, bool thumb)
                {
                    Block? found = first.Cache.Successors(address, thumb);
                    GuestMemory.Write(StoredTarget, 0xE1A0_2001u);
                    first.Cache.Invalidate(StoredTarget, 4);
                    return found;
                }

                NativeArm64Compiler.Instance.Compile(block, first.Runner.Stubs, successors: Successor);
                first.Store.Save(final: true);
            }

            using var second = new StoredSession(directory);
            Assert.False(second.Compile(CodeBase, false).Installed);
        });
    }

    [Arm64SandboxFact]
    public void AModuleAtAnotherAddressIsTranslated()
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            FirstSession(directory);
            using var second = new StoredSession(directory, moduleStart: CodeBase - 0x800); // the block is still inside
            Assert.False(second.Compile(CodeBase, false).Installed);
        });
    }

    /// <summary>One byte of the block's record changed on the disk.</summary>
    [Arm64SandboxFact]
    public void ADamagedRecordIsTranslated()
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            WriteWords(StoredTarget, s_storedTarget);
            FirstSession(directory);
            string path = Assert.Single(Directory.GetFiles(directory, "*" + CodeStoreFile.Extension));
            byte[] file = File.ReadAllBytes(path);
            Span<byte> start = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(start, CodeBase); // a record begins with the block's range
            BinaryPrimitives.WriteUInt32LittleEndian(start[4..], CodeBase + 8);
            int record = file.AsSpan().IndexOf(start);
            Assert.True(record > 0);
            file[record + 80] ^= 1;
            File.WriteAllBytes(path, file);

            long damaged = CodeStore.Refused(CodeStore.Refusal.Damaged);
            using var second = new StoredSession(directory);
            (Block block, nint entry, bool installed) = second.Compile(CodeBase, false);
            Assert.False(installed);
            Assert.Equal(damaged + 1, CodeStore.Refused(CodeStore.Refusal.Damaged));
            AssertAsInterpreted(second, block, entry);
        });
    }

    /// <summary>Loading a save state keeps an installed block, as a translated one, while its code is the same.</summary>
    [Arm64SandboxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASaveStateKeepsAnInstalledBlockOnlyWithTheSameCode(bool changed)
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            WriteWords(StoredTarget, s_storedTarget);
            FirstSession(directory);
            using var second = new StoredSession(directory);
            (Block block, _, bool installed) = second.Compile(CodeBase, false);
            Assert.True(installed, CodeStore.Text());
            if (changed)
            {
                GuestMemory.Write(StoredTarget, 0xE1A0_2001u);
            }

            second.Cache.Revalidate();
            Assert.Equal(changed, block.Invalidated);
        });
    }

    /// <summary>Two programs, one after the other in the same process, with different code at the same address: each has its
    /// own file and gets its own code.</summary>
    [Arm64SandboxFact]
    public void TwoProgramsInOneProcessKeepTheirOwnCode()
    {
        WithStore(directory =>
        {
            uint[][] programs = [[0xE280_0001, 0xE12F_FF1E], [0xE280_0002, 0xE12F_FF1E]]; // add r0, r0, #1 or #2; bx lr
            for (int i = 0; i < programs.Length; i++)
            {
                WriteWords(CodeBase, programs[i]);
                FirstSession(directory, image: StoredImage + (ulong)i);
            }

            for (int i = 0; i < programs.Length; i++)
            {
                WriteWords(CodeBase, programs[i]);
                using var session = new StoredSession(directory, image: StoredImage + (ulong)i);
                (Block block, nint entry, bool installed) = session.Compile(CodeBase, false);
                Assert.True(installed, CodeStore.Text());
                AssertAsInterpreted(session, block, entry);
            }
        });
    }

    [Fact]
    public void WithoutTheKeyThereIsNoStoreAndNoText()
    {
        bool enabled = CodeStore.Enabled;
        try
        {
            CodeStore.Enabled = false;
            Assert.Null(CodeStore.Create(Path.GetTempPath(), new BlockCache()));
            Assert.Equal("", CodeStore.Text());
            CodeStore.Enabled = true;
            Assert.Contains("blocks installed", CodeStore.Text());
        }
        finally
        {
            CodeStore.Enabled = enabled;
        }
    }
}
