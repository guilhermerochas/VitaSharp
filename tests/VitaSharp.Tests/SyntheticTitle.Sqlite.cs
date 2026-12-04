using System.Buffers.Binary;
using System.Text;

namespace VitaSharp.Tests;

/// <summary>The variant that uses the console's SQLite (SceSqlite): it makes a table in a database in memory, writes a row
/// and shows <see cref="Idle"/> when every call worked, else <see cref="Missing"/>.</summary>
public static partial class SyntheticTitle
{
    /// <summary><see cref="Install"/> with the variant that uses SQLite.</summary>
    public static string InstallSqlite(string fsRoot)
    {
        string app = Install(fsRoot);
        File.WriteAllBytes(Path.Combine(app, "eboot.bin"), SqliteElf());
        return app;
    }

    private static byte[] SqliteElf()
    {
        const uint CodeOff = 0x300, DataOff = 0x500, SegmentSize = 0x700;
        const uint Frame = Base + DataOff, Database = Frame + 0x20, FilePath = Frame + 0x30, Statements = Frame + 0x40;
        const uint Pixels = 0x1000;
        byte[] seg = new byte[SegmentSize];
        Dictionary<string, uint> stubOf = ModuleInfo(seg, new()
        {
            ["sqlite3_open"] = ("SceSqlite", 0, 0x8E506859),
            ["sqlite3_exec"] = ("SceSqlite", 0, 0x2371E86A),
            ["sceDisplaySetFrameBuf"] = s_gxmImports["sceDisplaySetFrameBuf"],
            ["sceDisplayWaitVblankStart"] = s_gxmImports["sceDisplayWaitVblankStart"],
        }, CodeOff);
        uint[] frame = [0x18, Base + Pixels, Width, 0, Width, Height]; // SceDisplayFrameBuf
        for (int i = 0; i < frame.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(seg.AsSpan((int)DataOff + i * 4), frame[i]);
        }

        Encoding.ASCII.GetBytes(":memory:").CopyTo(seg, (int)(FilePath - Base));
        Encoding.ASCII.GetBytes("CREATE TABLE save(name TEXT); INSERT INTO save VALUES('one');").CopyTo(seg, (int)(Statements - Base));

        var a = new ArmCode(Base + CodeOff);
        a.Emit(0xE24DD008);                 // sub sp, sp, #8
        a.Emit(0xE3A00000);                 // mov r0, #0
        a.Emit(0xE58D0000);                 // str r0, [sp]        sqlite3_exec's fifth argument
        a.LdrLiteral(0, FilePath);
        a.LdrLiteral(1, Database);
        a.Bl(stubOf["sqlite3_open"]);
        a.Emit(0xE1A04000);                 // mov r4, r0
        a.LdrLiteral(0, Database);
        a.Emit(0xE5900000);                 // ldr r0, [r0]
        a.LdrLiteral(1, Statements);
        a.Emit(0xE3A02000);                 // mov r2, #0          no callback
        a.Emit(0xE3A03000);                 // mov r3, #0
        a.Bl(stubOf["sqlite3_exec"]);
        a.Emit(0xE1944000);                 // orrs r4, r4, r0     0: both returned SQLITE_OK
        a.LdrLiteral(3, Abgr(Idle));
        a.LdrLiteral(3, Abgr(Missing), cond: 0x1);
        a.LdrLiteral(2, Base + Pixels);
        a.LdrLiteral(4, Width * Height);
        a.Label("fill");
        a.Emit(0xE4823004);                 // str r3, [r2], #4
        a.Emit(0xE2544001);                 // subs r4, r4, #1
        a.Branch("fill", 0x1);              // bne fill
        a.Label("loop");
        a.LdrLiteral(0, Frame);
        a.Emit(0xE3A01001);                 // mov r1, #1
        a.Bl(stubOf["sceDisplaySetFrameBuf"]);
        a.Bl(stubOf["sceDisplayWaitVblankStart"]);
        a.Branch("loop", 0xE);
        a.Assemble().CopyTo(seg, (int)CodeOff);
        return WriteElf(seg, Pixels + Width * Height * 4);
    }
}
