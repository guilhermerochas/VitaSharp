using System.Reflection;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// What the code cache keeps on the managed heap per translated block, and what translating a block stores into it. A
/// large game's code cache holds 150-200k blocks (Devious Dungeon on the phone: 193k, ~100k of them translated ahead
/// and not reached): every object per block is marked by each full GC, and every new object stored into an old block
/// is a dirty card the next young GC scans. One object per block (the block itself, its compiled code record in its
/// own fields, its cache slot in one shared array), and no new object stored into a block when it is translated.
/// </summary>
[Collection("guest")]
public sealed class BlockHeapObjectsTests(GuestMemoryFixture fixture)
{
    /// <summary>Writes <paramref name="count"/> two-instruction ARM blocks (add r0, r0, #1; bx lr), 8 bytes apart.</summary>
    private uint WriteBlocks(int count)
    {
        uint code = fixture.Memory.Alloc((uint)(count * 8 + 0x1000), "block heap objects");
        for (int i = 0; i < count; i++)
        {
            GuestMemory.W32(code + (uint)(8 * i), 0xE2800001);
            GuestMemory.W32(code + (uint)(8 * i) + 4, 0xE12FFF1E);
        }

        return code;
    }

    private static bool NativeBackend() => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    /// <summary>Translates <paramref name="count"/> blocks ahead into a new cache and counts the objects reachable
    /// from it.</summary>
    private int ObjectsOfACacheWith(uint code, int count)
    {
        var cache = new BlockCache();
        for (int i = 0; i < count; i++)
        {
            Block block = cache.Get(code + (uint)(8 * i), false);
            Assert.True(Jit.CompileAheadOne(block, 1, speculative: false));
            Assert.Equal(Jit.AheadPending, block.JitState);
        }

        int objects = ObjectGraph.Count(cache);
        cache.Clear(); // gives the code back
        return objects;
    }

    [Fact]
    public void ABlockTranslatedAheadIsOneObjectOnTheManagedHeap()
    {
        if (!NativeBackend())
        {
            return;
        }

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            Jit.StaticExits = [];
            const int Small = 500;
            const int Large = 1500;
            uint code = WriteBlocks(Large);
            int small = ObjectsOfACacheWith(code, Small);
            int large = ObjectsOfACacheWith(code, Large);
            double perBlock = (large - small) / (double)(Large - Small);

            // before: the block, its cache node and its compiled code record (3.0)
            Assert.InRange(perBlock, 0.99, 1.1);
        }
        finally
        {
            Jit.StaticExits = null;
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void TranslatingAndPublishingABlockStoresNoNewObjectIntoIt()
    {
        if (!NativeBackend())
        {
            return;
        }

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            Jit.StaticExits = [];
            uint code = WriteBlocks(1);
            var cache = new BlockCache();
            Block block = cache.Get(code, false);
            _ = block.Insts;
            HashSet<object> before = ObjectGraph.ReferencesOf(block);

            Assert.True(Jit.CompileAheadOne(block, 1, speculative: false));
            Assert.Subset(before, ObjectGraph.ReferencesOf(block));
            Assert.True(block.HasCode);
            Assert.NotEqual(0, block.CodeEntry);
            Assert.True(block.NativeInfo is { Size: > 0 });

            Jit.ActivateAhead(block);
            Assert.Equal(2, block.JitState);
            Assert.Equal(block.CodeEntry, block.NativeEntry);
            HashSet<object> published = ObjectGraph.ReferencesOf(block);
            published.Remove(block.Insts); // read again once it runs (AheadBlockInstructionsTests)
            Assert.Subset(before, published);
            cache.Clear();
        }
        finally
        {
            Jit.StaticExits = null;
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void AnEvictedBlockForgetsItsCode()
    {
        if (!NativeBackend())
        {
            return;
        }

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            Jit.StaticExits = [];
            uint code = WriteBlocks(1);
            var cache = new BlockCache();
            Block block = cache.Get(code, false);
            Assert.True(Jit.CompileAheadOne(block, 1, speculative: true));
            Assert.True(Jit.EvictAhead(block));
            Assert.False(block.HasCode);
            Assert.Equal(0, block.CodeEntry);
            Assert.Null(block.NativeInfo);
            Assert.False(cache.TryGet(code, false, out _));
            Assert.NotSame(block, cache.Get(code, false));
        }
        finally
        {
            Jit.StaticExits = null;
            Jit.Select(oldMode);
        }
    }

    /// <summary>Counts objects by walking instance fields (reference and struct fields, array elements).</summary>
    private static class ObjectGraph
    {
        public static int Count(object root)
        {
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<object>();
            pending.Push(root);
            seen.Add(root);
            while (pending.Count > 0)
            {
                object current = pending.Pop();
                if (current is Delegate or MemberInfo or string || current.GetType().IsPointer)
                {
                    continue;
                }

                VisitChildren(current, child =>
                {
                    if (seen.Add(child))
                    {
                        pending.Push(child);
                    }
                });
            }

            return seen.Count;
        }

        /// <summary>The objects <paramref name="block"/>'s own fields refer to (not followed further).</summary>
        public static HashSet<object> ReferencesOf(Block block)
        {
            var found = new HashSet<object>(ReferenceEqualityComparer.Instance);
            VisitChildren(block, child => found.Add(child));
            return found;
        }

        private static void VisitChildren(object current, Action<object> visit)
        {
            if (current is Array array)
            {
                Type element = array.GetType().GetElementType()!;
                if (element.IsPrimitive || element.IsPointer || element.IsEnum)
                {
                    return;
                }

                foreach (object? item in array)
                {
                    VisitValue(item, element.IsValueType, visit);
                }

                return;
            }

            VisitFields(current, visit);
        }

        private static void VisitFields(object current, Action<object> visit)
        {
            for (Type? type = current.GetType(); type != null; type = type.BaseType)
            {
                foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    Type fieldType = field.FieldType;
                    if (fieldType.IsPrimitive || fieldType.IsPointer || fieldType.IsEnum || fieldType.IsByRefLike)
                    {
                        continue;
                    }

                    VisitValue(field.GetValue(current), fieldType.IsValueType, visit);
                }
            }
        }

        private static void VisitValue(object? value, bool inline, Action<object> visit)
        {
            if (value == null)
            {
                return;
            }

            if (inline || value.GetType().IsValueType)
            {
                if (!value.GetType().IsPrimitive && !value.GetType().IsEnum)
                {
                    VisitFields(value, visit); // a struct: its fields belong to the object that holds it
                }

                return;
            }

            visit(value);
        }
    }
}
