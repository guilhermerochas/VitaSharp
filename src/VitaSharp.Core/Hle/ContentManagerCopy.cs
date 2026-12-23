using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Core.Hle;

/// <summary>
/// What kind of content the Content Manager copies and which way (an application, its save, a photo...), followed from
/// the operations on its connection: the PC's folder the console works in, the format a file is described with, and, in
/// an application, the folder its save is kept in. For the F8 capture: a kind, never a name.
/// </summary>
internal sealed class ContentManagerCopy
{
    /// <summary>The folder of an application's save in the Content Manager's layout (beside "app" and "license").</summary>
    private const string SaveFolder = "savedata";

    /// <summary>The numbers the console calls the PC's folders by.</summary>
    private static readonly Dictionary<uint, string> s_folders = new()
    {
        [1] = "music",
        [2] = "photo",
        [3] = "video",
        [5] = "package",
        [6] = "system backup",
        [0xA] = Application,
        [0xD] = "PSP application",
        [0xE] = "PSP save",
        [0x10] = "PS one application",
        [0x12] = "PSM application",
    };

    private const string Application = "application";

    private readonly HashSet<uint> _saveHandles = [];
    private string? _folder;
    private string? _copy;
    private bool _copying;

    /// <summary>The last part of a file asked for or sent (its object's number, where and how much), or null.</summary>
    private string? _part;

    /// <summary>A part's description: the object's number (u32), then where (u64) and how much (u64).</summary>
    private const int PartDescriptionSize = 20;

    // the operation in progress and what it told so far
    private ushort _operation;
    private uint _firstParameter, _secondParameter, _thirdParameter;
    private bool _dataSeen, _isSave;
    private ushort _format;

    public void Reset()
    {
        _saveHandles.Clear();
        _folder = null;
        _copy = null;
        _copying = false;
        _part = null;
        _operation = 0;
        _format = 0;
        _isSave = false;
    }

    /// <summary>The end of the capture's line: what is being copied, or what the last copy was; "" before the first.</summary>
    public string Describe()
    {
        if (_copy == null)
        {
            return "";
        }

        return _part + (_copying ? "; copying " : "; last copy: ") + _copy;
    }

    /// <summary>The console asked the PC for something; a list's count and the free space name the folder.</summary>
    public void Event(ushort code, uint value)
    {
        if (code is MtpInitiator.EventCount or MtpInitiator.EventStorageSize)
        {
            EnterFolder(value);
        }
    }

    public void Request(ushort operation, uint first, uint second, uint third)
    {
        _operation = operation;
        _firstParameter = first;
        _secondParameter = second;
        _thirdParameter = third;
        _dataSeen = false;
        switch (operation)
        {
            case MtpInitiator.SendObject:
                Start("to the console", _isSave);
                break;
            case MtpInitiator.GetObject:
                Start("from the console", _saveHandles.Contains(first));
                break;
            case MtpInitiator.SendPartOfObject:
                StartPart("to the console");
                break;
            case MtpInitiator.GetPartOfObject:
                StartPart("from the console");
                break;
        }
    }

    /// <summary>The start of a block of the operation's data; only the first block has what is read here.</summary>
    public void Data(ReadOnlySpan<byte> data)
    {
        if (_dataSeen)
        {
            return;
        }

        _dataSeen = true;
        switch (_operation)
        {
            case MtpInitiator.GetBrowseInfo or MtpInitiator.GetTreatObject when data.Length >= 4:
                EnterFolder(BinaryPrimitives.ReadUInt32LittleEndian(data));
                break;
            case MtpInitiator.OperateObject when data.Length >= 8:
                // the operation, then the folder a backup's own folder is made in
                EnterFolder(BinaryPrimitives.ReadUInt32LittleEndian(data[4..]));
                break;
            case MtpInitiator.SendObjectInfo when data.Length > MtpObject.NameOffset:
                _format = MtpObject.FormatOf(data);
                _isSave = _saveHandles.Contains(_secondParameter) || IsSaveFolder(data[MtpObject.NameOffset..]);
                break;
            case MtpInitiator.SendPartOfObjectInfo or MtpInitiator.GetPartOfObject when data.Length >= PartDescriptionSize:
                // the part the console asks for, or the one it sends: a backup stopped in the middle says where
                _part = $"; last part: object 0x{BinaryPrimitives.ReadUInt32LittleEndian(data):X}, "
                        + $"0x{BinaryPrimitives.ReadUInt64LittleEndian(data[12..]):X} bytes at 0x{BinaryPrimitives.ReadUInt64LittleEndian(data[4..]):X}";
                break;
            case MtpInitiator.GetObjectInfo when data.Length > MtpObject.NameOffset:
                _format = MtpObject.FormatOf(data);
                break;
            case MtpInitiator.GetObjectPropertyValue when _secondParameter == MtpInitiator.FormatProperty && data.Length >= 2:
                _format = BinaryPrimitives.ReadUInt16LittleEndian(data);
                break;
            case MtpInitiator.GetObjectPropertyValue when _secondParameter == MtpInitiator.NameProperty && IsSaveFolder(data):
                _saveHandles.Add(_firstParameter);
                break;
            case MtpInitiator.GetObjectHandles when _saveHandles.Contains(_thirdParameter):
                // how many, then each one: what is in a save's folder is the save
                for (int offset = 4; offset + 4 <= data.Length; offset += 4)
                {
                    _saveHandles.Add(BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]));
                }

                break;
        }
    }

    /// <param name="third">The response's third parameter: the handle of an object the PC described.</param>
    public void Response(uint third)
    {
        if (_operation == MtpInitiator.SendObjectInfo && _isSave)
        {
            _saveHandles.Add(third);
        }

        _copying = false;
    }

    private void EnterFolder(uint number)
    {
        // a number the PC gave one of its own objects is somewhere inside the folder already known
        if (s_folders.TryGetValue(number, out string? folder))
        {
            _folder = folder;
        }
    }

    private void Start(string direction, bool save)
    {
        _copy = $"{Kind(save)} {direction}";
        _copying = true;
        _part = null;
    }

    /// <summary>A part of a file of the PC, written or read, as the system backup is made and restored: nothing describes
    /// the file, so the PC's folder tells the kind.</summary>
    private void StartPart(string direction)
    {
        _copy = $"{_folder ?? "file"} {direction}";
        _copying = true;
    }

    private string Kind(bool save)
    {
        if (save)
        {
            return "application save";
        }

        return _format switch
        {
            >= 0x3800 and < 0x3900 => "photo",
            0x3008 or 0x3009 or (>= 0xB900 and < 0xB980) => "music",
            >= 0xB980 and < 0xBA00 => "video",
            0xB00A => "PSP save",
            _ => _folder ?? "file",
        };
    }

    /// <summary>Whether an MTP string (its length in characters, its end included, then UTF-16) is the save folder's name.</summary>
    private static bool IsSaveFolder(ReadOnlySpan<byte> name) =>
        name.Length > SaveFolder.Length * 2 && name[0] == SaveFolder.Length + 1 && Encoding.Unicode.GetString(name.Slice(1, SaveFolder.Length * 2)) == SaveFolder;
}
