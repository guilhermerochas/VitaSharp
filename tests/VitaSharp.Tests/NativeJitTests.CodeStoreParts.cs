using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// How a session's translated code goes to the disk and what is compared before it is used again
/// (<see cref="CodeStore"/>). No ARM64 code is made or run: the records hold bytes of the test, so these run on every host.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>A file kept with the other setting of <see cref="Arm64Emitter.GroupFaultMarks"/> gives no block: the code is
    /// translated again and the file written then serves the next session.</summary>
    [Arm64SandboxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreOfTheOtherPageMarkSettingIsWrittenAgain(bool grouped)
    {
        bool was = Arm64Emitter.GroupFaultMarks;
        try
        {
            WithStore(directory =>
            {
                WriteWords(CodeBase, [0xE580_1000, 0xE580_3004, 0xE580_2008, 0xE12F_FF1E]); // three stores through r0; bx lr
                Arm64Emitter.GroupFaultMarks = !grouped;
                FirstSession(directory);
                Arm64Emitter.GroupFaultMarks = grouped;
                foreach (bool kept in new[] { false, true })
                {
                    using var session = new StoredSession(directory);
                    (Block block, nint entry, bool installed) = session.Compile(CodeBase, false);
                    Assert.True(kept == installed, CodeStore.Text());
                    AssertAsInterpreted(session, block, entry);
                    session.Store.Save(final: true);
                }
            });
        }
        finally
        {
            Arm64Emitter.GroupFaultMarks = was;
        }
    }

    private static readonly CodeStoreKey s_partsKey = new(0x1111, 0x2222, 0x3333);

    private sealed class PartsSession : IDisposable
    {
        public BlockCache Cache { get; } = new();
        public CodeStore Store { get; }
        public LoadedModule Module { get; } = new()
        {
            Name = "parts",
            ImageHash = StoredImage,
            Segments = { [0] = new SegmentInfo(CodeBase, 0x8100_0000, 0x1000) },
        };

        public PartsSession(string directory, CodeStore? store = null)
        {
            Store = store ?? new CodeStore(directory, Cache, s_partsKey);
            Store.Open(Module);
        }

        /// <summary>When the next blocks kept first ran.</summary>
        public long Order { get; set; } = 1;

        /// <summary>The length of the next blocks' code.</summary>
        public int CodeBytes { get; set; } = 64;

        /// <summary>Keeps a record for the block at <paramref name="address"/>, which counts as one that ran.</summary>
        public void Keep(uint address, params CodeDependency[] dependencies)
        {
            Block block = Cache.Get(address, false);
            block.FirstRan = Order;
            var code = new StoredCode
            {
                Start = block.Start,
                End = block.End,
                Mode = CodeStore.ModeOf(Cache),
                Instructions = block._instructionCount,
                Fingerprint = block._encodingFingerprint,
                InstructionBytes = 48,
            };
            byte[] bytes = new byte[CodeBytes];
            BitConverter.TryWriteBytes(bytes, address);
            code.SetCode(bytes);
            code.Dependencies.AddRange(dependencies);
            Store.Keep(block, code, Cache.Invalidations);
        }

        public bool Has(uint address) => Store.TryRead(Cache.Get(address, false), new StoredCode());

        public void Dispose() => Store.Dispose();
    }

    private static string[] StoreFiles(string directory) =>
        Directory.Exists(directory) ? Directory.GetFiles(directory, "*" + CodeStoreFile.Extension) : [];

    private static void WriteReturns(uint count)
    {
        for (uint i = 0; i < count; i++)
        {
            GuestMemory.Write(CodeBase + (i * 4), 0xE12F_FF1Eu); // bx lr: a block of one instruction
        }
    }

    /// <summary>While the game runs a save writes the new blocks only: the file that is there is neither copied nor
    /// replaced, and the blocks in it stay available during the write.</summary>
    [Fact]
    public void ASaveWhileTheGameRunsDoesNotWriteTheOldBlocksAgain()
    {
        WithStore(directory =>
        {
            const uint Half = 300;
            WriteReturns(2 * Half);
            using (var first = new PartsSession(directory))
            {
                for (uint i = 0; i < Half; i++)
                {
                    first.Keep(CodeBase + (i * 4));
                }

                first.Store.Save(final: false);
                string before = Assert.Single(StoreFiles(directory));
                long length = new FileInfo(before).Length;
                for (uint i = Half; i < 2 * Half; i++)
                {
                    first.Keep(CodeBase + (i * 4));
                }

                first.Store.Save(final: false);
                string added = Assert.Single(StoreFiles(directory), path => path != before);
                Assert.Equal(length, new FileInfo(before).Length);
                Assert.Equal(length, new FileInfo(added).Length);
            }

            using var second = new PartsSession(directory);
            for (uint i = 0; i < 2 * Half; i++)
            {
                Assert.True(second.Has(CodeBase + (i * 4)), $"block {i}: {CodeStore.Text()}");
            }
        });
    }

    private const int LargeCode = 64 * 1024;

    /// <summary>The phone ends the app without the process's end: what ran until the last save while the game ran is there,
    /// however much it is.</summary>
    [Fact]
    public void ASessionThatIsKilledLeavesAllTheBlocksOfItsLastSave()
    {
        WithStore(directory =>
        {
            const uint Count = 300; // ~19 MB: three files of 8 MB at most
            WriteReturns(Count);
            using var killed = new PartsSession(directory) { CodeBytes = LargeCode };
            for (uint i = 0; i < Count; i++)
            {
                killed.Order = Count - i;
                killed.Keep(CodeBase + (i * 4));
            }

            killed.Store.Save(final: false);
            Assert.All(StoreFiles(directory), path => Assert.InRange(new FileInfo(path).Length, 1, 8 << 20));
            using var second = new PartsSession(directory); // the first one did not end
            for (uint i = 0; i < Count; i++)
            {
                Assert.True(second.Has(CodeBase + (i * 4)), $"block {i}: {CodeStore.Text()}");
            }
        });
    }

    /// <summary>With less room than blocks, the ones that ran first stay: in a save while the game runs, at the end of the
    /// process, and at an end that joins the files, where an old file has the blocks that ran first.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WithLittleRoomTheBlocksThatRanFirstStay(bool final, bool oldFile)
    {
        WithStore(directory =>
        {
            const uint Count = 300;
            const uint InOldFile = 60;
            const long Room = 10 << 20;
            WriteReturns(Count);
            if (oldFile)
            {
                using var earlier = new PartsSession(directory) { CodeBytes = LargeCode };
                for (uint i = Count - InOldFile; i < Count; i++)
                {
                    earlier.Keep(CodeBase + (i * 4));
                }

                earlier.Store.Save(final: true);
            }

            using (var session = new PartsSession(directory) { CodeBytes = LargeCode })
            {
                session.Store.MaxModuleBytes = Room;
                for (uint i = 0; i < Count; i++)
                {
                    session.Order = Count - i; // the last address ran first
                    if (oldFile && i >= Count - InOldFile)
                    {
                        session.Cache.Get(CodeBase + (i * 4), false).FirstRan = session.Order; // installed from the old file
                    }
                    else
                    {
                        session.Keep(CodeBase + (i * 4));
                    }
                }

                session.Store.Save(final);
            }

            Assert.InRange(StoreFiles(directory).Sum(static path => new FileInfo(path).Length), Room - (2 * LargeCode), Room);
            using var last = new PartsSession(directory);
            uint kept = 0;
            while (kept < Count && last.Has(CodeBase + ((Count - 1 - kept) * 4)))
            {
                kept++;
            }

            Assert.InRange(kept, (uint)(Room / LargeCode) - 3, (uint)(Room / LargeCode));
            for (uint i = kept; i < Count; i++)
            {
                Assert.False(last.Has(CodeBase + ((Count - 1 - i) * 4)), $"block {i} in the order of use is there, {kept} is not");
            }
        });
    }

    /// <summary>A guest thread unloads the module while a save writes file after file: it does not wait for the last one, and
    /// each block is in one file.</summary>
    [Fact]
    public void AModuleIsUnloadedBetweenTheFilesOfASave()
    {
        WithStore(directory =>
        {
            const uint Count = 300;
            WriteReturns(Count);
            int files = 0;
            using (var first = new PartsSession(directory) { CodeBytes = LargeCode })
            {
                for (uint i = 0; i < Count; i++)
                {
                    first.Keep(CodeBase + (i * 4));
                }

                first.Store.FileWritten = () =>
                {
                    if (++files == 1)
                    {
                        first.Store.FileWritten = null;
                        var guest = new Thread(() => first.Store.Close(first.Module)) { IsBackground = true };
                        guest.Start();
                        Assert.True(guest.Join(TimeSpan.FromMinutes(2)), "the unload waits for the whole save");
                    }
                };
                first.Store.Save(final: false);
            }

            Assert.Equal(1, files);
            Assert.Equal(2, StoreFiles(directory).Length);
            Assert.InRange(StoreFiles(directory).Sum(static path => new FileInfo(path).Length), Count * LargeCode, (Count + 4) * LargeCode);
            using var second = new PartsSession(directory);
            for (uint i = 0; i < Count; i++)
            {
                Assert.True(second.Has(CodeBase + (i * 4)), $"block {i}: {CodeStore.Text()}");
            }
        });
    }

    /// <summary>The files are read whole in the background when the module is loaded; ending meanwhile waits for no more than
    /// one read, and the files can be deleted.</summary>
    [Fact]
    public void AModulesFilesAreReadAheadWhenItIsLoaded()
    {
        WithStore(directory =>
        {
            const uint Count = 300;
            WriteReturns(Count);
            using (var first = new PartsSession(directory) { CodeBytes = LargeCode })
            {
                for (uint i = 0; i < Count; i++)
                {
                    first.Keep(CodeBase + (i * 4));
                }

                first.Store.Save(final: false);
            }

            long bytes = StoreFiles(directory).Sum(static path => new FileInfo(path).Length);
            long before = CodeStore.ReadAheadBytes;
            using (var second = new PartsSession(directory))
            {
                Assert.True(SpinWait.SpinUntil(() => CodeStore.ReadAheadBytes - before >= bytes, TimeSpan.FromMinutes(2)), CodeStore.Text());
                Assert.Equal(bytes, CodeStore.ReadAheadBytes - before);
                Assert.Contains("files read ahead: ", CodeStore.Text()); // the log's and the F8 report's line
            }

            new PartsSession(directory).Dispose();
            foreach (string path in StoreFiles(directory))
            {
                File.Delete(path);
            }

            Assert.Empty(StoreFiles(directory));
        });
    }

    /// <summary>The end of a session joins the files when there are many, and nothing is lost.</summary>
    [Fact]
    public void ManySessionsLeaveFewFilesWithAllTheBlocks()
    {
        WithStore(directory =>
        {
            const uint Sessions = 20;
            WriteReturns(Sessions);
            for (uint i = 0; i < Sessions; i++)
            {
                using var session = new PartsSession(directory);
                session.Keep(CodeBase + (i * 4));
                session.Store.Save(final: true);
            }

            Assert.InRange(StoreFiles(directory).Length, 1, 8);
            using var last = new PartsSession(directory);
            for (uint i = 0; i < Sessions; i++)
            {
                Assert.True(last.Has(CodeBase + (i * 4)), $"block {i}: {CodeStore.Text()}");
            }
        });
    }

    [Fact]
    public void AnUnloadedModulesBlocksAreWritten()
    {
        WithStore(directory =>
        {
            WriteReturns(1);
            using (var first = new PartsSession(directory))
            {
                first.Keep(CodeBase);
                first.Store.Close(first.Module);
                Assert.Single(StoreFiles(directory));
                Assert.False(first.Has(CodeBase));
            }

            using var second = new PartsSession(directory);
            Assert.True(second.Has(CodeBase), CodeStore.Text());
        });
    }

    /// <summary>
    /// A save state load replaces the memory while a block is being installed: the check reads the code from before it, the
    /// cache gets the following block as it is after it. <see cref="BlockCache.Revalidate"/> then finds that block unchanged
    /// and would keep the installed code, made from the other one. Installed only when the cache's block is the same too.
    /// </summary>
    [Fact]
    public void AStoredBlockIsNotUsedWhenTheCacheHasAnotherBlockAfterIt()
    {
        WithStore(directory =>
        {
            WriteWords(CodeBase, s_branchToTarget);
            WriteWords(StoredTarget, s_storedTarget);
            using (var first = new PartsSession(directory))
            {
                Block target = first.Cache.Get(StoredTarget, false);
                first.Keep(CodeBase, new CodeDependency(target.Start, target.End, false, target._encodingFingerprint));
                first.Store.Save(final: true);
            }

            using (var same = new PartsSession(directory))
            {
                Assert.True(same.Has(CodeBase), CodeStore.Text());
            }

            using var second = new PartsSession(directory);
            GuestMemory.Write(StoredTarget, 0xE1A0_2001u); // mov r2, r1: the code after the load
            second.Cache.Get(StoredTarget, false);
            GuestMemory.Write(StoredTarget, s_storedTarget[0]); // what the check reads
            Assert.False(second.Has(CodeBase));
        });
    }

    /// <summary>A file of another build, processor or format can never be used again: it goes when its module is loaded, not
    /// when the module has a new file (the app may be killed before). Other options may come back and a damaged file may be
    /// a read that failed: those stay.</summary>
    [Theory]
    [InlineData(CodeStoreFileState.Build, true)]
    [InlineData(CodeStoreFileState.Processor, true)]
    [InlineData(CodeStoreFileState.Format, true)]
    [InlineData(CodeStoreFileState.Options, false)]
    [InlineData(CodeStoreFileState.Damaged, false)]
    [InlineData(CodeStoreFileState.Valid, false)]
    public void AFileThatCanNeverBeUsedAgainGoesWhenItsModuleIsLoaded(CodeStoreFileState state, bool goes)
    {
        WithStore(directory =>
        {
            WriteReturns(1);
            using (var first = new PartsSession(directory))
            {
                first.Keep(CodeBase);
                first.Store.Save(final: true);
            }

            string path = Assert.Single(StoreFiles(directory));
            if (state is CodeStoreFileState.Format or CodeStoreFileState.Damaged)
            {
                byte[] bytes = File.ReadAllBytes(path);
                bytes[state == CodeStoreFileState.Format ? 4 : 50] ^= 0x10; // the version; a byte under the header's hash
                File.WriteAllBytes(path, bytes);
            }

            CodeStoreKey key = state switch
            {
                CodeStoreFileState.Build => s_partsKey with { Build = 1 },
                CodeStoreFileState.Processor => s_partsKey with { Processor = 1 },
                CodeStoreFileState.Options => s_partsKey with { Options = 1 },
                _ => s_partsKey,
            };
            var cache = new BlockCache();
            using var store = new CodeStore(directory, cache, key);
            using var session = new PartsSession(directory, store);
            Assert.Equal(!goes, File.Exists(path));
            Assert.Contains("; folder: ", CodeStore.Text());
            Assert.Contains($"{(goes ? 0 : 1)} files, ", CodeStore.Text());
        });
    }

    /// <summary>A save holds the folder to the store's own limit, the files used longest ago first.</summary>
    [Fact]
    public void ASaveHoldsTheFolderToTheLimitAskedFor()
    {
        WithStore(directory =>
        {
            WriteReturns(1);
            Directory.CreateDirectory(directory);
            string old = Path.Combine(directory, "other" + CodeStoreFile.Extension);
            File.WriteAllBytes(old, new byte[1000]);
            File.SetLastWriteTimeUtc(old, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            using (var roomy = new PartsSession(directory))
            {
                roomy.Keep(CodeBase);
                roomy.Store.Save(final: true);
                Assert.True(File.Exists(old)); // 1000 bytes are far below the default
            }

            foreach (string path in StoreFiles(directory).Where(path => path != old))
            {
                File.Delete(path);
            }

            using var tight = new PartsSession(directory);
            tight.Store.AskedFolderBytes = 500;
            tight.Keep(CodeBase);
            tight.Store.Save(final: true);
            Assert.False(File.Exists(old));
            Assert.Single(StoreFiles(directory)); // never the module that is being written
        });
    }

    [Theory]
    [InlineData(null, true, 1024)]
    [InlineData(null, false, 256)]
    [InlineData("", true, 1024)]
    [InlineData("x", true, 1024)]
    [InlineData("0", false, 256)]
    [InlineData("-5", false, 256)]
    [InlineData("512", true, 512)]
    [InlineData("100", true, 100)]
    [InlineData("2048", false, 2048)]
    public void TheFoldersLimitIsLargerOnThePhone(string? value, bool phone, long megabytes) =>
        Assert.Equal(megabytes << 20, CodeStore.FolderLimitFrom(value, phone));

    /// <summary>Past 256 MB the folder grows only while 2 GB stay free.</summary>
    [Theory]
    [InlineData(1024, 200, 100_000, 1024)]
    [InlineData(1024, 200, 2048, 256)]
    [InlineData(1024, 200, 0, 256)]
    [InlineData(1024, 300, 2548, 800)]
    [InlineData(1024, 900, 1948, 800)]
    [InlineData(256, 200, 0, 256)]
    [InlineData(100, 200, 0, 100)]
    public void TheFolderDoesNotGrowOnAFullStorage(long asked, long folder, long free, long limit) =>
        Assert.Equal(limit << 20, CodeStore.FolderLimit(asked << 20, folder << 20, free << 20));

    /// <summary>Every switch that changes the generated code, or which backend ends up with a block, changes the files' key.</summary>
    [Fact]
    public void EachOptionOfTheTranslatorChangesTheKey()
    {
        Arm64Emitter.Runtime stubs = RelocationRuntime(0x7100_0000_0000);
        CodeStoreKey key = CodeStore.KeyOf(stubs);
        Assert.Equal(key, CodeStore.KeyOf(RelocationRuntime(0x7222_3333_0000))); // the addresses are not in it

        Arm64Emitter.A64Opt opts = Arm64Emitter.Opts;
        bool wide = NativeArm64Compiler.WideVfp;
        bool vmsr = ArmFrontend.InlineVmsr;
        bool tierUp = NativeX64Compiler.TierUp;
        bool grouped = Arm64Emitter.GroupFaultMarks;
        try
        {
            Arm64Emitter.Opts = opts ^ Arm64Emitter.A64Opt.Superblocks;
            Assert.NotEqual(key, CodeStore.KeyOf(stubs));
            Arm64Emitter.Opts = opts;
            NativeArm64Compiler.WideVfp = !wide;
            Assert.NotEqual(key, CodeStore.KeyOf(stubs));
            NativeArm64Compiler.WideVfp = wide;
            ArmFrontend.InlineVmsr = !vmsr;
            Assert.NotEqual(key, CodeStore.KeyOf(stubs));
            ArmFrontend.InlineVmsr = vmsr;
            NativeX64Compiler.TierUp = !tierUp;
            Assert.NotEqual(key, CodeStore.KeyOf(stubs));
            NativeX64Compiler.TierUp = tierUp;
            Arm64Emitter.GroupFaultMarks = !grouped;
            Assert.NotEqual(key, CodeStore.KeyOf(stubs));
        }
        finally
        {
            Arm64Emitter.Opts = opts;
            NativeArm64Compiler.WideVfp = wide;
            ArmFrontend.InlineVmsr = vmsr;
            NativeX64Compiler.TierUp = tierUp;
            Arm64Emitter.GroupFaultMarks = grouped;
        }

        stubs.StaticRegs = !stubs.StaticRegs;
        Assert.NotEqual(key, CodeStore.KeyOf(stubs));
        stubs.StaticRegs = !stubs.StaticRegs;
        stubs.NativeFlags = !stubs.NativeFlags;
        Assert.NotEqual(key, CodeStore.KeyOf(stubs));
    }
}
