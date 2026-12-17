using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Version-independent shader/pipeline records (programs.pack, pipelines.list v4).</summary>
public class ShaderRecipeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-recipes-" + Guid.NewGuid().ToString("N"));
    private string StorePath => Path.Combine(_dir, "programs.pack");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch { }
    }

    /// <summary>A minimal GXP (all-zero tables) whose flags select vertex or fragment; <paramref name="seed"/> varies its hash.</summary>
    private static GxpProgram Program(bool fragment, byte seed)
    {
        byte[] data = new byte[0xC0];
        data[0x14] = fragment ? (byte)1 : (byte)0;
        data[0xBF] = seed;
        return new GxpProgram(data, 0x81000000);
    }

    private static ShaderHints VertexHints() => new([0x0C000000, 0x80000000, 0x0C000000], [(0u, 4, 1), (3u, 2, 7)], 0);
    private static ShaderHints FragmentHints(bool fetch = false) => new([0x86000000, 0x0C000000], [], 0x80001000, fetch);

    [Fact]
    public void ShaderRecipeRoundTrips()
    {
        foreach (ShaderHints? h in new[] { VertexHints(), FragmentHints(), FragmentHints(fetch: true), FragmentHints() with { OutputRegisterFormat = 1 },
                     FragmentHints(fetch: true) with { OutputRegisterFormat = 5 }, FragmentHints() with { OutputRegisterFormat = 1, TileWord1 = true },
                     FragmentHints(fetch: true) with { OutputRegisterFormat = 1, TileWord1 = true },
                     FragmentHints(fetch: true) with { FetchInputSingleSample = true }, VertexHints() with { VaryingMask = 0x31 },
                     VertexHints() with { ScaledPointSize = true }, VertexHints() with { VaryingMask = 0x31, ScaledPointSize = true },
                     FragmentHints() with { FloatBitsOutput = true }, VertexHints() with { TexcoordRemap = 0x0F00000003 },
                     VertexHints() with { TexcoordRemap = 0x31, VaryingMask = 0x31 }, VertexHints() with { FragmentClip = 0x03 },
                     VertexHints() with { FragmentClip = 0xFF, TexcoordRemap = 0x31, VaryingMask = 0x31 }, FragmentHints(fetch: true) with { FragmentClip = 0x01, OutputRegisterFormat = 1 } })
        {
            var r = new ShaderRecipe(0x1122334455667788, h.Key(), h.Attributes.Length > 0, h);
            var back = ShaderRecipe.Decode(r.Encode());
            Assert.NotNull(back);
            Assert.Equal(r.ProgramHash, back!.ProgramHash);
            Assert.Equal(r.HintKey, back.HintKey);
            Assert.Equal(r.Vertex, back.Vertex);
            Assert.Equal(h.TextureFormats, back.Hints.TextureFormats);
            Assert.Equal(h.Attributes, back.Hints.Attributes);
            Assert.Equal(h.ColorFormat, back.Hints.ColorFormat);
            Assert.Equal(h.FetchInputAttachment, back.Hints.FetchInputAttachment);
            Assert.Equal(h.OutputRegisterFormat, back.Hints.OutputRegisterFormat);
            Assert.Equal(h.TileWord1, back.Hints.TileWord1);
            Assert.Equal(h.FetchInputSingleSample, back.Hints.FetchInputSingleSample);
            Assert.Equal(h.VaryingMask, back.Hints.VaryingMask);
            Assert.Equal(h.ScaledPointSize, back.Hints.ScaledPointSize);
            Assert.Equal(h.FloatBitsOutput, back.Hints.FloatBitsOutput);
            Assert.Equal(h.TexcoordRemap, back.Hints.TexcoordRemap);
            Assert.Equal(h.FragmentClip, back.Hints.FragmentClip);
            Assert.Equal(h.Key(), back.Hints.Key());
        }
    }

    [Fact]
    public void ScaledPointSizeVariantsHaveTheirOwnKey()
    {
        // only point-size programs get the new key: every other program keeps its cached shaders
        ShaderHints plain = VertexHints();
        Assert.NotEqual(plain.Key(), (plain with
        {
            ScaledPointSize = true
        }).Key());
        Assert.Equal(new ShaderHints(plain.TextureFormats, plain.Attributes, 0).Key(), plain.Key());
    }

    [Fact]
    public void SingleSampleFetchVariantsHaveTheirOwnKey()
    {
        ShaderHints ms = FragmentHints(fetch: true);
        ShaderHints single = ms with
        {
            FetchInputSingleSample = true
        };
        Assert.NotEqual(ms.Key(), single.Key());
        // records of the other variants keep their fetch flag byte
        Assert.Equal(1, new ShaderRecipe(1, ms.Key(), false, ms).Encode()[^1]);
        Assert.Equal(5, new ShaderRecipe(1, single.Key(), false, single).Encode()[^1]);
    }

    [Fact]
    public void TileWord1VariantsHaveTheirOwnKeyAndLeaveOthersUnchanged()
    {
        ShaderHints h = FragmentHints() with
        {
            OutputRegisterFormat = 1
        };
        ShaderHints tw = h with
        {
            TileWord1 = true
        };
        Assert.NotEqual(h.Key(), tw.Key());
        Assert.NotEqual((h with
        {
            FetchInputAttachment = true
        }).Key(), (tw with
        {
            FetchInputAttachment = true
        }).Key());
        // records without the flag keep their bytes (fetch flag byte 0/1)
        byte[] plain = new ShaderRecipe(1, h.Key(), false, h).Encode();
        byte[] flagged = new ShaderRecipe(1, tw.Key(), false, tw).Encode();
        Assert.Equal(plain.Length, flagged.Length);
        Assert.Equal(0, plain[^5]);
        Assert.Equal(2, flagged[^5]);
    }

    [Fact]
    public void RecipesWithoutOutputFormatKeepTheirLayout()
    {
        ShaderHints h = FragmentHints();
        byte[] plain = new ShaderRecipe(1, h.Key(), false, h).Encode();
        Assert.Equal(2, plain[0]); // the tag and size older builds read
        byte[] withFormat = new ShaderRecipe(1, (h with
        {
            OutputRegisterFormat = 1
        }).Key(), false, h with
        {
            OutputRegisterFormat = 1
        }).Encode();
        Assert.Equal(3, withFormat[0]);
        Assert.Equal(plain.Length + 4, withFormat.Length);
        Assert.Null(ShaderRecipe.Decode(withFormat.AsSpan(0, withFormat.Length - 1)));
    }

    [Fact]
    public void VaryingMaskVariantsHaveTheirOwnKeyAndLeaveOthersUnchanged()
    {
        ShaderHints h = VertexHints();
        ShaderHints masked = h with
        {
            VaryingMask = 0x31
        };
        Assert.NotEqual(h.Key(), masked.Key());
        Assert.NotEqual(masked.Key(), (h with
        {
            VaryingMask = 0x11
        }).Key());
        byte[] plain = new ShaderRecipe(1, h.Key(), true, h).Encode();
        Assert.Equal(2, plain[0]); // records without a mask keep tag 2
        byte[] withMask = new ShaderRecipe(1, masked.Key(), true, masked).Encode();
        Assert.Equal(4, withMask[0]);
        Assert.Equal(plain.Length + 8, withMask.Length);
        Assert.Null(ShaderRecipe.Decode(withMask.AsSpan(0, withMask.Length - 1)));
    }

    [Fact]
    public void FragmentClipVariantsHaveTheirOwnRecordAndLeaveOthersUnchanged()
    {
        ShaderHints h = VertexHints();
        ShaderHints clipping = h with { FragmentClip = 0x03 };
        byte[] plain = new ShaderRecipe(1, h.Key(), true, h).Encode();
        Assert.Equal(2, plain[0]);
        byte[] withClip = new ShaderRecipe(1, clipping.Key(), true, clipping).Encode();
        Assert.Equal(6, withClip[0]);
        Assert.Equal(plain.Length + 20, withClip.Length);
        Assert.Null(ShaderRecipe.Decode(withClip.AsSpan(0, withClip.Length - 1)));
        // a tag 6 record must carry clip distances
        withClip.AsSpan(withClip.Length - 4).Clear();
        Assert.Null(ShaderRecipe.Decode(withClip));
    }

    [Fact]
    public void TexcoordRemapVariantsHaveTheirOwnKeyAndLeaveOthersUnchanged()
    {
        ShaderHints h = VertexHints();
        ShaderHints remapped = h with
        {
            TexcoordRemap = 0x31
        };
        Assert.NotEqual(h.Key(), remapped.Key());
        Assert.NotEqual(remapped.Key(), (h with
        {
            TexcoordRemap = 0x0F00000000
        }).Key());
        Assert.Equal(h.Key(), ShaderHints.MixTexcoordRemap(h.Key(), 0));
        byte[] plain = new ShaderRecipe(1, h.Key(), true, h).Encode();
        Assert.Equal(2, plain[0]); // records without a remap keep their tag
        byte[] withRemap = new ShaderRecipe(1, remapped.Key(), true, remapped).Encode();
        Assert.Equal(5, withRemap[0]);
        Assert.Equal(plain.Length + 16, withRemap.Length);
        Assert.Null(ShaderRecipe.Decode(withRemap.AsSpan(0, withRemap.Length - 1)));
        // a tag 5 record must carry a remap
        byte[] zero = (byte[])withRemap.Clone();
        zero.AsSpan(zero.Length - 8).Clear();
        Assert.Null(ShaderRecipe.Decode(zero));
    }

    [Fact]
    public void MalformedShaderRecipesAreRejected()
    {
        ShaderHints h = VertexHints();
        byte[] good = new ShaderRecipe(1, h.Key(), true, h).Encode();
        Assert.Null(ShaderRecipe.Decode(good.AsSpan(0, good.Length - 1))); // truncated
        Assert.Null(ShaderRecipe.Decode([.. good, 0])); // trailing byte
        Assert.Null(ShaderRecipe.Decode(new byte[3]));
        byte[] badTag = (byte[])good.Clone();
        badTag[0] = 9;
        Assert.Null(ShaderRecipe.Decode(badTag));
        byte[] badKey = new ShaderRecipe(1, h.Key() ^ 1, true, h).Encode(); // hints no longer produce the key
        Assert.Null(ShaderRecipe.Decode(badKey));
        byte[] badCount = (byte[])good.Clone();
        badCount[18] = 200; // texture count beyond the record
        Assert.Null(ShaderRecipe.Decode(badCount));
    }

    private static PipelineRecipe SamplePipeline() => new(1, 2, 3, 4, 97, true, true, 1, 2, 3, 4, 5, 6, 0xF, 3, 0, 4, false, 16,
        [new GxmVertexAttribute(0, 0, 3, 3, 0), new GxmVertexAttribute(1, 12, 7, 2, 5)], [new GxmVertexStream(24, 0), new GxmVertexStream(8, 2)]);

    [Fact]
    public void PipelineRecipeRoundTrips()
    {
        PipelineRecipe p = SamplePipeline();
        byte[] enc = p.Encode();
        var back = PipelineRecipe.Decode(enc);
        Assert.NotNull(back);
        Assert.Equal(p.Attributes, back!.Attributes);
        Assert.Equal(p.Streams, back.Streams);
        Assert.Equal(p with
        {
            Attributes = back.Attributes,
            Streams = back.Streams
        }, back);
        Assert.Equal(PipelineRecipe.KeyOf(enc), PipelineRecipe.KeyOf(back.Encode()));
        Assert.Null(PipelineRecipe.Decode(enc.AsSpan(0, enc.Length - 2)));
        Assert.Null(PipelineRecipe.Decode(enc.AsSpan(0, 10)));
        byte[] bad = (byte[])enc.Clone();
        bad[36] = 7;
        Assert.Null(PipelineRecipe.Decode(bad));
    }

    /// <summary>Pipelines of one-sample fetch passes and of the tile-word attachment are recorded too: the render pass
    /// they were made for round-trips, and a record without either keeps the bytes (and so the key) it always had.</summary>
    [Fact]
    public void PipelineRecipeKeepsTheFetchPassAndTileWordVariant()
    {
        PipelineRecipe plain = SamplePipeline();
        byte[] plainBytes = plain.Encode();
        Assert.Equal(0, plainBytes[48] >> 3); // the spare flag bits of a plain pipeline stay zero (old lists read the same)
        foreach ((byte tileWord1, bool inputPass) in new[] { ((byte)0, true), ((byte)1, false), ((byte)2, true) })
        {
            PipelineRecipe variant = plain with
            {
                TileWord1 = tileWord1,
                InputPass = inputPass
            };
            byte[] enc = variant.Encode();
            var back = PipelineRecipe.Decode(enc);
            Assert.NotNull(back);
            Assert.Equal(tileWord1, back!.TileWord1);
            Assert.Equal(inputPass, back.InputPass);
            Assert.NotEqual(PipelineRecipe.KeyOf(plainBytes), PipelineRecipe.KeyOf(enc));
        }

        byte[] bad = (byte[])plainBytes.Clone();
        bad[48] |= 3 << 4; // tile-word use 3 does not exist
        Assert.Null(PipelineRecipe.Decode(bad));
        bad[48] = 1 << 6;
        Assert.Null(PipelineRecipe.Decode(bad));
        Assert.Throws<ArgumentOutOfRangeException>(() => (plain with { TileWord1 = 3 }).Encode());
    }

    [Fact]
    public void StoreKeepsFirstUseOrderAndProgramBytes()
    {
        GxpProgram vp = Program(false, 1);
        GxpProgram fp = Program(true, 2);
        Assert.True(vp.IsVertex);
        Assert.True(fp.IsFragment);
        using (ShaderRecipeStore s = ShaderRecipeStore.Open(StorePath)!)
        {
            s.Add(vp, VertexHints().Key(), VertexHints());
            s.Add(fp, FragmentHints().Key(), FragmentHints());
            s.Add(fp, FragmentHints(true).Key(), FragmentHints(true)); // same program, second variant: bytes stored once
            s.Add(vp, VertexHints().Key(), VertexHints()); // duplicate: ignored
            Assert.True(s.Has(fp.Hash, FragmentHints(true).Key()));
        }
        using ShaderRecipeStore q = ShaderRecipeStore.Open(StorePath)!;
        List<ShaderRecipe> list = q.Recipes(out int bad);
        Assert.Equal(0, bad);
        Assert.Equal([(vp.Hash, VertexHints().Key()), (fp.Hash, FragmentHints().Key()), (fp.Hash, FragmentHints(true).Key())],
            list.Select(r => (r.ProgramHash, r.HintKey)));
        Assert.True(list[0].Vertex);
        Assert.False(list[1].Vertex);
        Assert.Equal(vp.Data, q.ProgramBytes(vp.Hash));
        Assert.Equal(fp.Data, q.ProgramBytes(fp.Hash));
        Assert.Null(q.ProgramBytes(12345));
        // the program parses back to the same identity
        Assert.Equal(fp.Hash, new GxpProgram(q.ProgramBytes(fp.Hash)!, 0).Hash);
    }

    [Fact]
    public void CorruptedRecordsAreSkipped()
    {
        GxpProgram vp = Program(false, 3);
        using (ShaderRecipeStore s = ShaderRecipeStore.Open(StorePath)!)
        {
            s.Add(vp, VertexHints().Key(), VertexHints());
        }
        // flip the last byte: the recipe (last record) fails its checksum
        byte[] bytes = File.ReadAllBytes(StorePath);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(StorePath, bytes);
        using (ShaderRecipeStore q = ShaderRecipeStore.Open(StorePath)!)
        {
            Assert.Empty(q.Recipes(out int bad));
            Assert.Equal(1, bad);
            Assert.Equal(vp.Data, q.ProgramBytes(vp.Hash)); // the program record is intact
        }
        // a corrupted program record reads as missing
        string fresh = Path.Combine(_dir, "p2.pack");
        using (ShaderRecipeStore s = ShaderRecipeStore.Open(fresh)!)
        {
            s.Add(vp, VertexHints().Key(), VertexHints());
        }

        bytes = File.ReadAllBytes(fresh);
        bytes[16 + 24 + 10] ^= 0x55; // inside the first payload (file header 16, record header 24, tag + GXP)
        File.WriteAllBytes(fresh, bytes);
        using ShaderRecipeStore r = ShaderRecipeStore.Open(fresh)!;
        Assert.Null(r.ProgramBytes(vp.Hash));
        Assert.Single(r.Recipes(out _));
    }

    [Fact]
    public void TornTailKeepsEarlierRecipes()
    {
        GxpProgram a = Program(false, 4);
        GxpProgram b = Program(true, 5);
        using (ShaderRecipeStore s = ShaderRecipeStore.Open(StorePath)!)
        {
            s.Add(a, VertexHints().Key(), VertexHints());
            s.Add(b, FragmentHints().Key(), FragmentHints());
        }
        long len = new FileInfo(StorePath).Length;
        using (var fs = new FileStream(StorePath, FileMode.Open))
        {
            fs.SetLength(len - 5); // killed while writing b's recipe
        }

        using ShaderRecipeStore q = ShaderRecipeStore.Open(StorePath)!;
        List<ShaderRecipe> list = q.Recipes(out _);
        Assert.Single(list);
        Assert.Equal(a.Hash, list[0].ProgramHash);
    }

    [Fact]
    public void OtherFormatVersionStartsOver()
    {
        // a pack written with another version (e.g. a shaders.pack, or a future programs.pack) is not read as recipes
        using (BlobPack p = BlobPack.Open(StorePath, 0x00030008)!)
        {
            p.Add(1, [2, 1, 2, 3]);
        }

        using ShaderRecipeStore q = ShaderRecipeStore.Open(StorePath)!;
        Assert.Empty(q.Recipes(out int bad));
        Assert.Equal(0, bad);
    }

    [Fact]
    public void SecondSessionGetsReadOnlyView()
    {
        GxpProgram a = Program(false, 6);
        using ShaderRecipeStore first = ShaderRecipeStore.Open(StorePath)!;
        first.Add(a, VertexHints().Key(), VertexHints());
        Assert.False(first.IsReadOnly);
        using ShaderRecipeStore second = ShaderRecipeStore.Open(StorePath)!;
        Assert.True(second.IsReadOnly);
        Assert.Single(second.Recipes(out _));
        second.Add(Program(true, 7), FragmentHints().Key(), FragmentHints()); // no-op, must not corrupt the writer's file
        first.Add(Program(true, 8), FragmentHints().Key(), FragmentHints());
        first.Dispose();
        second.Dispose();
        using ShaderRecipeStore third = ShaderRecipeStore.Open(StorePath)!;
        Assert.Equal(2, third.Recipes(out int bad).Count);
        Assert.Equal(0, bad);
    }

    [Fact]
    public void PeekVersionDoesNotModify()
    {
        using (BlobPack p = BlobPack.Open(StorePath, 0x00030008)!)
        {
            p.Add(1, [1]);
        }

        long len = new FileInfo(StorePath).Length;
        Assert.Equal(0x00030008u, BlobPack.PeekVersion(StorePath));
        Assert.Equal(len, new FileInfo(StorePath).Length);
        Assert.Null(BlobPack.PeekVersion(Path.Combine(_dir, "missing.pack")));
    }

    [Fact]
    public void ReadOnlyViewOfOtherVersionIsEmptyAndUntouched()
    {
        using BlobPack writer = BlobPack.Open(StorePath, 5)!;
        writer.Add(1, [1, 2]);
        using BlobPack reader = BlobPack.Open(StorePath, 6)!; // another build with another format
        Assert.True(reader.IsReadOnly);
        Assert.Equal(0, reader.Count);
        writer.Add(2, [3]);
        Assert.Equal([3], writer.TryRead(2));
    }
}
