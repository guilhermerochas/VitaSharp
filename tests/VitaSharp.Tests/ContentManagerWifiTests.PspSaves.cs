using System.Buffers.Binary;
using System.Text;
using System.Xml.Linq;

namespace VitaSharp.Tests;

/// <summary>
/// What the scripted PC tells the console about PSP and PlayStation saves and games, as QCMA 0.4.1 does: the formats
/// it announces when the session opens (the capability libmtp 3.74 reads, FUN_81018bfa and FUN_810188f4: elements
/// "function" with a "type", "format" with a "contentType", "option" with a "type"), and a PSP save folder described as
/// a "saveData" element with the keys of its PARAM.SFO (VitaMTP's metadata of a save, which the console's
/// gamedata_plugin reads), not as a plain folder.
/// </summary>
public sealed partial class ContentManagerWifiTests
{
    /// <summary>QCMA announces the game formats (Vita, PSP and PlayStation games, PSP saves, PSM) and the system backup;
    /// libmtp keeps each one it knows (vitaApp 0xE, PSPGame 0x10, PSPSaveData 0x11, PSGame 0x12, PSMApp 0x13). QCMA's
    /// "systemUpdate" function comes with the PC's answers to the console's update requests, not here.</summary>
    [Fact]
    public void ThePcAnnouncesTheGameFormatsOfQcma()
    {
        XElement capability = XDocument.Parse(ScriptedContentManagerPc.Capability).Root!;
        Assert.Equal("capabilityInfo", capability.Name.LocalName);
        XElement[] functions = [.. capability.Elements("function")];
        Assert.Equal(["game", "backup"], functions.Select(function => (string?)function.Attribute("type")));
        Assert.Equal(["vitaApp", "PSPGame", "PSPSaveData", "PSGame", "PSMApp"],
            functions[0].Elements("format").Select(format => (string?)format.Attribute("contentType")));
        Assert.Equal(["systemBackup"], functions[1].Elements("option").Select(option => (string?)option.Attribute("type")));
    }

    /// <summary>A folder in the PSP saves is a "saveData" element: its folder name (dirName), the TITLE, SAVEDATA_TITLE
    /// and SAVEDATA_DETAIL of its PARAM.SFO, the time it changed and a regular status; an application's folder and a
    /// photo stay a folder and a file.</summary>
    [Fact]
    public void APspSaveFolderIsDescribedAsSaveData()
    {
        string root = Directory.CreateTempSubdirectory("vitasharp-cm-saves-").FullName;
        try
        {
            string save = Path.Combine(root, "PSAVEDATA", "ULUS10041DATA00");
            Directory.CreateDirectory(save);
            File.WriteAllBytes(Path.Combine(save, "PARAM.SFO"), SfoWriter.Build(new Dictionary<string, object>
            {
                ["CATEGORY"] = "MS",
                ["TITLE"] = "A Game",
                ["SAVEDATA_DIRECTORY"] = "ULUS10041DATA00",
                ["SAVEDATA_TITLE"] = "Slot 1",
                ["SAVEDATA_DETAIL"] = "Chapter 3",
            }));
            File.WriteAllBytes(Path.Combine(save, "DATA.BIN"), new byte[100]);
            string application = Path.Combine(root, "APP", "PCSE00001");
            Directory.CreateDirectory(application);
            string photo = Path.Combine(root, "PHOTO", "a.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(photo)!);
            File.WriteAllBytes(photo, new byte[10]);

            var library = new ContentManagerLibrary(root);
            XElement entry = Assert.Single(Elements(library.Describe([save])));
            Assert.Equal("saveData", entry.Name.LocalName);
            Assert.Equal("ULUS10041DATA00", (string?)entry.Attribute("dirName"));
            Assert.Equal("A Game", (string?)entry.Attribute("title"));
            Assert.Equal("Slot 1", (string?)entry.Attribute("savedataTitle"));
            Assert.Equal("Chapter 3", (string?)entry.Attribute("detail"));
            Assert.Equal("1", (string?)entry.Attribute("statusType"));
            Assert.NotNull(entry.Attribute("dateTimeUpdated"));
            Assert.Equal(ContentManagerLibrary.PspSaves.ToString(), (string?)entry.Attribute("ohfiParent"));
            Assert.Equal(ContentManagerLibrary.SizeOf(save).ToString(), (string?)entry.Attribute("size"));

            Assert.Equal("folder", Assert.Single(Elements(library.Describe([application]))).Name.LocalName);
            Assert.Equal("file", Assert.Single(Elements(library.Describe([photo]))).Name.LocalName);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>The objects of a list the console reads (its length, then the XML with its final zero).</summary>
    private static XElement[] Elements(byte[] list)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(list);
        string text = Encoding.UTF8.GetString(list, 4, length).TrimEnd('\0');
        return [.. XDocument.Parse(text).Root!.Elements()];
    }
}
