using System.Text;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>Families of SceCommonDialog dialogs; only one of them can be active per process.</summary>
public enum DialogType
{
    None, Msg, SaveData, Ime, NetCheck, NpMessage, NpTrophySetup, NpFriendList, NpFriendList2, KzUnknown,
    PhotoImport, PhotoReview, CameraImport, VideoImport, CompanionUtil, CrossController, RemoteOsk, StoreCheckout,
    NpProfile, NpSnsFacebook, Tw, TwLogin, PspSaveData,

    /// <summary>libcdlg families only the system software uses, by their family number (no public names).</summary>
    Libcdlg10, Near, Libcdlg1A, Libcdlg1B,
}

/// <summary>SceCommonDialogErrorCode (psp2/common_dialog.h).</summary>
public static class CommonDialogError
{
    public const int BUSY = unchecked((int)0x80020401);
    public const int NULL = unchecked((int)0x80020402);
    public const int INVALID_ARGUMENT = unchecked((int)0x80020403);
    public const int NOT_RUNNING = unchecked((int)0x80020404);
    public const int NOT_SUPPORTED = unchecked((int)0x80020405);
    public const int NOT_AVAILABLE = unchecked((int)0x80020408);
    public const int NOT_FINISHED = unchecked((int)0x80020410);
    public const int NOT_IN_USE = unchecked((int)0x80020411);
    public const int INVALID_LANGUAGE = unchecked((int)0x80020431);
    public const int INVALID_ENTER_BUTTON_ASSIGN = unchecked((int)0x80020432);
}

/// <summary>
/// The process-wide common dialog slot (the hardware model, like Vita3K's DialogState): Init of any family while
/// another dialog has not been terminated returns BUSY; GetStatus of a family that is not the active one is NONE.
/// </summary>
public sealed partial class CommonDialogState
{
    public const int StatusNone = 0, StatusRunning = 1, StatusFinished = 2;
    public const int ResultOk = 0, ResultUserCanceled = 1, ResultAborted = 2;

    public readonly object Lock = new();
    public DialogType Type { get; private set; }
    public int Status { get; private set; }
    public int Result { get; private set; }

    /// <summary>Takes the slot (RUNNING, result OK) or returns BUSY.</summary>
    public int Begin(DialogType t)
    {
        lock (Lock)
        {
            if (Type != DialogType.None) return CommonDialogError.BUSY;
            Type = t; Status = StatusRunning; Result = ResultOk;
            return 0;
        }
    }

    public void Finish(int result) { lock (Lock) { Status = StatusFinished; Result = result; } }

    public int StatusOf(DialogType t) { lock (Lock) return Type == t ? Status : StatusNone; }

    public bool IsRunning { get { lock (Lock) return Type != DialogType.None && Status == StatusRunning; } }

    /// <summary>GetResult precondition: the family is active and FINISHED.</summary>
    public int ResultCheck(DialogType t) { lock (Lock) return Type == t && Status == StatusFinished ? 0 : CommonDialogError.NOT_FINISHED; }

    /// <summary>Term: NOT_IN_USE for another family, NOT_FINISHED while running; frees the slot.</summary>
    public int Term(DialogType t)
    {
        lock (Lock)
        {
            if (Type != t) return CommonDialogError.NOT_IN_USE;
            if (Status != StatusFinished) return CommonDialogError.NOT_FINISHED;
            Type = DialogType.None; Status = StatusNone; Result = ResultOk;
            return 0;
        }
    }

    /// <summary>Abort: FINISHED with ABORTED (an already finished dialog keeps its result).</summary>
    public int Abort(DialogType t)
    {
        lock (Lock)
        {
            if (Type != t) return CommonDialogError.NOT_IN_USE;
            if (Status == StatusRunning) { Status = StatusFinished; Result = ResultAborted; }
            return 0;
        }
    }
}

/// <summary>
/// SceCommonDialog: message, save data, IME, net check, NP and the other system dialogs over one shared state machine.
/// No PSN server is reachable, so online dialogs finish as "user canceled" (the NetCheckDialog PSN modes follow the
/// emulated account, see <see cref="PsnAccount"/>); message dialogs and the save data dialog's messages wait for the
/// user on the front-end's message UI when there is one (<see cref="HostServices.MessageDialog"/>), else they complete
/// at once with the default choice. The IME
/// dialog asks the front-end's text entry when there is one (<see cref="HostServices.ImeDialog"/>), else it answers at
/// once with --ime-text or the initial text.
/// </summary>
public sealed partial class CommonDialog : HleModule
{
    const int StatusNone = CommonDialogState.StatusNone, StatusRunning = CommonDialogState.StatusRunning, StatusFinished = CommonDialogState.StatusFinished;
    const int ResultOk = CommonDialogState.ResultOk, ResultUserCanceled = CommonDialogState.ResultUserCanceled, ResultAborted = CommonDialogState.ResultAborted;

    public CommonDialogState State { get; } = new();

    /// <summary>--ime-text: the answer of every IME dialog and SceIme session, typed and confirmed at once without any
    /// host UI (automated runs); null = ask the host text entry, or keep the initial text when there is none.</summary>
    public static string? ImeDefaultText;

    /// <summary>sceCommonDialogSetConfigParam values (0xFFFFFFFF = use the system setting).</summary>
    public uint ConfigLanguage = 0xFFFFFFFF, ConfigEnterButton = 0xFFFFFFFF;

    // ------------------------------------------------------------------ helpers

    internal static string ReadUtf16(uint addr, int maxChars)
    {
        if (addr == 0) return "";
        int n = 0;
        while (n < maxChars && GuestMemory.Read<ushort>(addr + (uint)n * 2) != 0) n++;
        return Encoding.Unicode.GetString(GuestMemory.Span(addr, n * 2));
    }

    /// <summary>Writes UTF-16LE truncated to <paramref name="maxChars"/> units (never splitting a surrogate pair) plus a NUL.</summary>
    internal static void WriteUtf16(uint addr, string s, int maxChars)
    {
        if (s.Length > maxChars) s = s[..maxChars];
        if (s.Length > 0 && char.IsHighSurrogate(s[^1])) s = s[..^1];
        var bytes = Encoding.Unicode.GetBytes(s);
        bytes.CopyTo(GuestMemory.Span(addr, bytes.Length));
        GuestMemory.Write(addr + (uint)bytes.Length, (ushort)0);
    }

    /// <summary>Minimal "dialog that cannot do anything offline": takes the slot and finishes with <paramref name="result"/>.</summary>
    int SimpleInit(DialogType t, uint param, int result)
    {
        if (param == 0) return CommonDialogError.NULL;
        int r = State.Begin(t);
        if (r < 0) return r;
        State.Finish(result);
        Log.Info($"{t} dialog: finished ({(result == ResultOk ? "ok" : "canceled")})");
        return 0;
    }

    /// <summary>GetResult for families whose result struct is only known to start with SceCommonDialogResult:
    /// zeroes <paramref name="zeroBytes"/> (when known) and writes the result at +0.</summary>
    int SimpleResult(DialogType t, uint result, int zeroBytes = 0)
    {
        if (result == 0) return CommonDialogError.NULL;
        int r = State.ResultCheck(t);
        if (r < 0) return r;
        if (zeroBytes > 0) GuestMemory.Fill(result, 0, (uint)zeroBytes);
        GuestMemory.W32(result, (uint)State.Result);
        return 0;
    }

    // ------------------------------------------------------------------ global functions

    [Hle] bool sceCommonDialogIsRunning() => State.IsRunning;

    [Hle] int sceCommonDialogUpdate(uint updateParam) => updateParam == 0 ? CommonDialogError.NULL : 0; // the dialog is not drawn

    /// <summary>SceCommonDialogConfigParam (0x2C): +0 sdkVersion, +4 language, +8 enterButtonAssign, +0xC reserved.</summary>
    [Hle]
    int sceCommonDialogSetConfigParam(uint configParam)
    {
        if (configParam == 0) return CommonDialogError.NULL;
        uint lang = GuestMemory.R32(configParam + 4), enter = GuestMemory.R32(configParam + 8);
        if (lang != 0xFFFFFFFF && lang > 19) return CommonDialogError.INVALID_LANGUAGE;      // SCE_SYSTEM_PARAM_LANG_* 0..19
        if (enter != 0xFFFFFFFF && enter > 1) return CommonDialogError.INVALID_ENTER_BUTTON_ASSIGN; // CIRCLE 0, CROSS 1
        ConfigLanguage = lang; ConfigEnterButton = enter;
        return 0;
    }

    /// <summary>No worker thread exists here; the caller's own thread is a valid UID for priority/affinity changes.</summary>
    [Hle] int sceCommonDialogGetWorkerThreadId() => Kernel.GuestThread.Current?.Uid ?? 0;

    // ------------------------------------------------------------------ message UI (MsgDialog, SaveDataDialog messages)
    // With a host UI (HostServices.MessageDialog: the desktop overlay) a message with buttons stays RUNNING until the user
    // picks one, and a message without buttons is shown until the application closes it. Without one (headless and
    // scripted runs) every message is answered at once with the automatic choice, as before.

    /// <summary>Test hook: the host message UI (null = <see cref="Emulator"/>'s <c>Host.MessageDialog</c>).</summary>
    internal IMessageDialogBackend? MessageBackendOverride;
    IMessageDialogBackend? MessageBackend => MessageBackendOverride ?? Emu?.Host.MessageDialog;
    /// <summary>The host UI showing the current message (null = none) and its session (bumped on every open / hide, so
    /// a late answer is ignored).</summary>
    IMessageDialogBackend? _ui;
    int _uiSession;

    static MessageDialogButton OkButton => new(Loc.Get("DlgOk"), 1);
    static MessageDialogButton[] YesNoButtons => [new(Loc.Get("DlgYes"), 1), new(Loc.Get("DlgNo"), 2, IsCancel: true)];

    /// <summary>The dialogs' enter button is Circle: the game's sceCommonDialogSetConfigParam, else the system setting.</summary>
    private bool CircleConfirms => ConfigEnterButton != 0xFFFFFFFF
        ? ConfigEnterButton == 0
        : AppUtil.SystemParamInt(2, AppUtil.SystemRegistry(Emu)) == 0;

    /// <summary>Shows <paramref name="request"/> on the host UI; <paramref name="answer"/> gets the chosen button's
    /// index on any thread, inside <see cref="CommonDialogState.Lock"/>, while the session is still current.</summary>
    void ShowUi(IMessageDialogBackend ui, MessageDialogRequest request, Action<int> answer)
    {
        int session;
        request = request with { CircleConfirms = CircleConfirms };
        lock (State.Lock) { session = ++_uiSession; _ui = ui; }
        ui.Open(request, index =>
        {
            lock (State.Lock)
            {
                if (session != _uiSession || index < 0 || index >= request.Buttons.Count) return;
                _ui = null;
                answer(index);
            }
        });
    }

    /// <summary>Hides the message shown on the host UI, if any (the application closed, aborted or replaced it).</summary>
    void HideUi()
    {
        IMessageDialogBackend? ui;
        lock (State.Lock) { ui = _ui; _ui = null; _uiSession++; }
        ui?.Close();
    }

    void UiProgress(int percent, string? message)
    {
        IMessageDialogBackend? ui;
        lock (State.Lock) ui = _ui;
        ui?.SetProgress(percent, message);
    }

    // ------------------------------------------------------------------ MsgDialog

    const int MsgModeUser = 1, MsgModeSystem = 2, MsgModeErrorCode = 3, MsgModeProgressBar = 4;
    const int MsgButtonInvalid = 0, MsgButtonOk = 1, MsgButtonNo = 2; // SCE_MSG_DIALOG_BUTTON_ID_OK/YES 1, NO 2, RETRY 3
    int _msgMode, _msgButton;
    /// <summary>The last NetCheckDialog was canceled (no network / signed out) and no user message has been shown since.</summary>
    bool _netCheckFailed;
    uint _msgBarPercent;

    /// <summary>The system message texts of SceMsgDialogSystemMessageType (psp2/message_dialog.h).</summary>
    static string MsgSystemText(int type, uint value) => type switch
    {
        1 or 5 or 6 => Loc.Get("DlgWait"),                                  // WAIT, WAIT_SMALL, WAIT_CANCEL
        2 => Loc.Get("DlgNoSpace"),                                         // NOSPACE
        3 => Loc.Get("DlgCalibration"),                                     // MAGNETIC_CALIBRATION
        7 or 8 => Loc.Get("DlgNeedMemoryCard"),                             // NEED_MC_CONTINUE, NEED_MC_OPERATION
        9 => Loc.Format("DlgNoSpaceContinuable", Math.Max(1u, value)),      // NOSPACE_CONTINUABLE (value = KiB needed)
        100 => Loc.Get("DlgMicDisabled"),                                   // TRC_MIC_DISABLED
        101 or 102 => Loc.Get("DlgWifiRequired"),                           // TRC_WIFI_REQUIRED_OPERATION / _APPLICATION
        103 => Loc.Get("DlgEmptyStore"),                                    // TRC_EMPTY_STORE
        _ => Loc.Format("DlgSystemMessage", type),
    };

    /// <summary>
    /// SceMsgDialogParam (0x88): +0 sdkVersion, +4 commonParam, +0x50 mode, +0x54 userMsgParam*, +0x58 sysMsgParam*,
    /// +0x5C errorCodeParam*, +0x60 progBarParam*, +0x64 flag. With a host UI (<see cref="HostServices.MessageDialog"/>)
    /// the message is shown with the buttons of its type (Vita3K's table: OK; YES/NO; OK/CANCEL, CANCEL = NO; CANCEL
    /// alone; three custom buttons YES/NO/RETRY) and stays RUNNING until the user picks one; a message without buttons
    /// (NONE, the wait messages, the progress bar) until the application closes it. Without a host UI the automatic
    /// choice is taken at once: OK/YES, except NO for a YES/NO question right after a failed network check.
    /// </summary>
    [Hle]
    int sceMsgDialogInit(uint param)
    {
        if (param == 0) return CommonDialogError.NULL;
        int mode = (int)GuestMemory.R32(param + 0x50);
        if (mode is < MsgModeUser or > MsgModeProgressBar) return CommonDialogError.INVALID_ARGUMENT;
        int r = State.Begin(DialogType.Msg);
        if (r < 0) return r;
        HideUi();
        _msgMode = mode;
        _msgButton = MsgButtonInvalid;
        _msgBarPercent = 0;
        bool stayRunning = false;
        int result = ResultOk;
        string text = "";
        MessageDialogButton[] buttons = [];
        int? progress = null;
        // CANCEL (alone) answers USER_CANCELED; every other button finishes OK with its id
        bool cancelCancels = false;
        switch (mode)
        {
            case MsgModeUser:
            {
                uint up = GuestMemory.R32(param + 0x54);
                int buttonType = up != 0 ? (int)GuestMemory.R32(up) : 0;
                text = up != 0 ? GuestMemory.ReadCString(GuestMemory.R32(up + 4)) : "";
                Log.Info($"MsgDialog: {text} (buttons {buttonType})");
                switch (buttonType)
                {
                    case 1: buttons = YesNoButtons; break;
                    case 2: stayRunning = true; break;                                   // NONE: closed by the application
                    case 3: buttons = [OkButton, new(Loc.Get("DlgCancel"), MsgButtonNo, IsCancel: true)]; break;
                    case 4: buttons = [new(Loc.Get("DlgCancel"), MsgButtonInvalid, IsCancel: true)]; cancelCancels = true; result = ResultUserCanceled; break;
                    case 5:
                    {
                        // SceMsgDialogButtonsParam: msg1*, fontSize1, msg2*, fontSize2, msg3*, fontSize3
                        uint bp = GuestMemory.R32(up + 8);
                        string Label(int i, string fallback) => bp != 0 && GuestMemory.R32(bp + (uint)i * 8) is var p and not 0 ? GuestMemory.ReadCString(p) : fallback;
                        buttons = [new(Label(0, Loc.Get("DlgYes")), 1), new(Label(1, Loc.Get("DlgNo")), 2), new(Label(2, Loc.Get("DlgRetry")), 3)];
                        break;
                    }
                    default: buttons = [OkButton]; break;
                }
                if (!stayRunning && buttonType != 4)
                {
                    // YES/NO right after a failed network check ("connect to PSN... try again?"): the user of a console
                    // without network answers NO; YES would repeat the check forever (99Vidas' Cross-Save prompt)
                    _msgButton = buttonType == 1 && _netCheckFailed ? MsgButtonNo : MsgButtonOk;
                }
                _netCheckFailed = false;
                break;
            }
            case MsgModeSystem:
            {
                uint sp = GuestMemory.R32(param + 0x58);
                int type = sp != 0 ? (int)GuestMemory.R32(sp) : 0;
                uint value = sp != 0 ? GuestMemory.R32(sp + 4) : 0;
                Log.Info($"MsgDialog: system message {type}");
                text = MsgSystemText(type, value);
                if (type is 1 or 5) stayRunning = true;                                   // WAIT, WAIT_SMALL
                else if (type == 6) { stayRunning = true; buttons = [new(Loc.Get("DlgCancel"), MsgButtonNo, IsCancel: true)]; cancelCancels = true; } // WAIT_CANCEL
                else { _msgButton = MsgButtonOk; buttons = [OkButton]; }
                break;
            }
            case MsgModeErrorCode:
            {
                uint ep = GuestMemory.R32(param + 0x5C);
                uint code = ep != 0 ? GuestMemory.R32(ep) : 0;
                Log.Info($"MsgDialog: error code 0x{code:X8}");
                text = Loc.Format("DlgError", $"0x{code:X8}");
                _msgButton = MsgButtonOk;
                buttons = [OkButton];
                break;
            }
            case MsgModeProgressBar:
            {
                uint pp = GuestMemory.R32(param + 0x60);
                uint msgPtr = pp != 0 ? GuestMemory.R32(pp + 0x2C) : 0;
                text = msgPtr != 0 ? GuestMemory.ReadCString(msgPtr) : pp != 0 && GuestMemory.R32(pp + 4) is var t and not 0 ? MsgSystemText((int)t, 0) : Loc.Get("DlgWait");
                if (msgPtr != 0) Log.Info($"MsgDialog: progress bar: {text}");
                progress = 0;
                stayRunning = true;
                break;
            }
        }
        if (MessageBackend is { } ui)
        {
            bool cancelResult = cancelCancels;
            if (buttons.Length > 0) _msgButton = MsgButtonInvalid; // the user answers
            ShowUi(ui, new MessageDialogRequest(text, buttons, progress), i =>
            {
                if (State.StatusOf(DialogType.Msg) != StatusRunning) return;
                var b = buttons[i];
                _msgButton = b.Id;
                State.Finish(b.IsCancel && cancelResult ? ResultUserCanceled : ResultOk);
                Log.Info($"MsgDialog: the user chose \"{b.Label}\" (button {b.Id})");
            });
            return 0;
        }
        if (_msgButton == MsgButtonNo) Log.Info("MsgDialog: answered NO (a YES/NO question after a failed network check)");
        if (!stayRunning) State.Finish(result);
        return 0;
    }

    [Hle] int sceMsgDialogGetStatus() => State.StatusOf(DialogType.Msg);

    [Hle]
    int sceMsgDialogClose()
    {
        lock (State.Lock)
        {
            if (State.StatusOf(DialogType.Msg) != StatusRunning) return CommonDialogError.NOT_RUNNING;
            State.Finish(ResultOk);
        }
        HideUi();
        return 0;
    }

    [Hle] int sceMsgDialogAbort() { int r = State.Abort(DialogType.Msg); if (r == 0) HideUi(); return r; }
    [Hle] int sceMsgDialogTerm() { int r = State.Term(DialogType.Msg); if (r == 0) HideUi(); return r; }

    /// <summary>SceMsgDialogResult (0x2C): +0 mode, +4 result, +8 buttonId.</summary>
    [Hle]
    int sceMsgDialogGetResult(uint result)
    {
        if (result == 0) return CommonDialogError.NULL;
        int r = State.ResultCheck(DialogType.Msg);
        if (r < 0) return r;
        GuestMemory.Fill(result, 0, 0x2C);
        GuestMemory.W32(result, (uint)_msgMode);
        GuestMemory.W32(result + 4, (uint)State.Result);
        GuestMemory.W32(result + 8, State.Result == ResultAborted ? MsgButtonInvalid : (uint)_msgButton);
        return 0;
    }

    int ProgressBarCheck()
    {
        if (State.StatusOf(DialogType.Msg) == StatusNone) return CommonDialogError.NOT_RUNNING;
        return _msgMode == MsgModeProgressBar ? 0 : CommonDialogError.NOT_SUPPORTED;
    }

    [Hle]
    int sceMsgDialogProgressBarInc(int target, uint delta)
    {
        int r = ProgressBarCheck();
        if (r < 0) return r;
        _msgBarPercent = Math.Min(100, _msgBarPercent + delta);
        UiProgress((int)_msgBarPercent, null);
        return 0;
    }

    [Hle]
    int sceMsgDialogProgressBarSetValue(int target, uint rate)
    {
        int r = ProgressBarCheck();
        if (r < 0) return r;
        _msgBarPercent = Math.Min(100, rate);
        UiProgress((int)_msgBarPercent, null);
        return 0;
    }

    [Hle]
    int sceMsgDialogProgressBarSetMsg(int target, uint barMsg)
    {
        int r = ProgressBarCheck();
        if (r < 0) return r;
        if (barMsg == 0) return CommonDialogError.NULL;
        string msg = GuestMemory.ReadCString(barMsg);
        Log.Info($"MsgDialog: progress bar: {msg}");
        UiProgress((int)_msgBarPercent, msg);
        return 0;
    }

    /// <summary>Progress of the running progress-bar message dialog (for tests/UI).</summary>
    public uint MsgBarPercent => _msgBarPercent;

    // ------------------------------------------------------------------ SaveDataDialog
    // The dialog "runs" (status RUNNING) and its work completes at once (substatus FINISHED: the user confirmed / the
    // slot was shown); the application then calls Finish to close it (status FINISHED) and Term. Sub-dialogs without a
    // button (progress bar, "Saving..." message) stay running until the application closes them (SaveSubStatusFor).
    // With a host UI the messages and confirmations (user, system and error code modes, the progress bar) are shown
    // and the substatus stays RUNNING until the user answers (SaveShowUi); the slot modes stay automatic.

    const int SaveModeFixed = 1, SaveModeList = 2, SaveModeUserMsg = 3, SaveModeSystemMsg = 4, SaveModeErrorCode = 5, SaveModeProgressBar = 6;
    const int SaveDispSave = 1, SaveDispLoad = 2, SaveDispDelete = 3;
    int _saveSub = StatusNone, _saveMode, _saveSlot = -1;
    /// <summary>SCE_SAVEDATA_DIALOG_BUTTON_ID of the answer: OK/YES 1 (the automatic answer), NO 2.</summary>
    int _saveButton = 1;
    uint _saveUserData, _saveSlotInfo;

    [Hle]
    int sceSaveDataDialogInit(uint param)
    {
        if (param == 0) return CommonDialogError.NULL;
        int r = State.Begin(DialogType.SaveData);
        if (r < 0) return r;
        // SceSaveDataDialogParam: sdkVersion, SceCommonDialogParam (76 bytes), mode, dispType, fixed, list, userMsg,
        // sysMsg, errorCode, progressBar, slotConf, flag, userdata
        _saveMode = (int)GuestMemory.R32(param + 0x50);
        _saveUserData = GuestMemory.R32(param + 0x78);
        uint sub = _saveMode switch { SaveModeFixed => GuestMemory.R32(param + 0x58), SaveModeList => GuestMemory.R32(param + 0x5C),
            SaveModeUserMsg => GuestMemory.R32(param + 0x60), SaveModeSystemMsg => GuestMemory.R32(param + 0x64), _ => 0 };
        _saveSlot = _saveMode switch
        {
            SaveModeFixed => (int)GuestMemory.R32(sub),                                  // targetSlot.id
            SaveModeList => GuestMemory.R32(sub) != 0 ? (int)GuestMemory.R32(GuestMemory.R32(sub)) : -1, // slotList[0].id
            SaveModeUserMsg or SaveModeSystemMsg => (int)GuestMemory.R32(sub + 8),      // targetSlot.id after type/value
            _ => -1,
        };
        _saveSub = SaveSubStatusFor(param);
        _saveButton = 1;
        Log.Info($"sceSaveDataDialogInit mode {_saveMode} dispType {GuestMemory.R32(param + 0x54)} slot {_saveSlot} sub {sub:X8} subType {(sub != 0 ? GuestMemory.R32(sub) : 0)} value {(sub != 0 ? GuestMemory.R32(sub + 4) : 0)} flag {GuestMemory.R32(param + 0x74)}");
        SaveShowUi(param);
        return 0;
    }

    bool SaveRunning => State.StatusOf(DialogType.SaveData) == StatusRunning;

    const int SaveSysMsgProgress = 5, SaveButtonTypeNone = 2;

    /// <summary>
    /// Sub-dialogs without a button ("Saving..." system message, a user message with SCE_SAVEDATA_DIALOG_BUTTON_TYPE_NONE,
    /// the progress bar) cannot be answered: they stay RUNNING until the application closes them with SubClose (or
    /// Finish), as on the console and in Vita3K. Everything else completes at once (auto-confirmed).
    /// </summary>
    static int SaveSubStatusFor(uint param)
    {
        int mode = (int)GuestMemory.R32(param + 0x50);
        uint user = GuestMemory.R32(param + 0x60), sys = GuestMemory.R32(param + 0x64);
        bool waits = mode switch
        {
            SaveModeProgressBar => true,
            SaveModeSystemMsg => sys != 0 && GuestMemory.R32(sys) == SaveSysMsgProgress,
            SaveModeUserMsg => user != 0 && GuestMemory.R32(user) == SaveButtonTypeNone,
            _ => false,
        };
        return waits ? StatusRunning : StatusFinished;
    }

    /// <summary>The text and buttons of a save data system message (SCE_SAVEDATA_DIALOG_SYSMSG_TYPE_*: NODATA 1,
    /// CONFIRM 2, OVERWRITE 3, NOSPACE 4, PROGRESS 5, FINISHED 6, CONFIRM_CANCEL 7, FILE_CORRUPTED 8,
    /// NOSPACE_CONTINUABLE 9, NODATA_IMPORT 12), as Vita3K shows them; the confirmations are YES/NO.</summary>
    static (string Text, MessageDialogButton[] Buttons) SaveSystemMessage(int type, uint value, int disp)
    {
        string ByDisp(string save, string load, string delete) => Loc.Get(disp switch { SaveDispLoad => load, SaveDispDelete => delete, _ => save });
        return type switch
        {
            1 => (Loc.Get("SaveDlgNoData"), [OkButton]),
            2 => (ByDisp("SaveDlgConfirmSave", "SaveDlgConfirmLoad", "SaveDlgConfirmDelete"), YesNoButtons),
            3 => (Loc.Get("SaveDlgOverwrite"), YesNoButtons),
            4 => (Loc.Format("SaveDlgNoSpace", Math.Max(1u, value)), [OkButton]),
            5 => (ByDisp("SaveDlgProgressSave", "SaveDlgProgressLoad", "SaveDlgProgressDelete"), []),
            6 => (ByDisp("SaveDlgFinishedSave", "SaveDlgFinishedLoad", "SaveDlgFinishedDelete"), [OkButton]),
            7 => (ByDisp("SaveDlgCancelSave", "SaveDlgCancelLoad", "SaveDlgCancelDelete"), YesNoButtons),
            8 => (Loc.Get("SaveDlgCorrupted"), [OkButton]),
            9 => (Loc.Format("SaveDlgNoSpaceContinuable", Math.Max(1u, value)), [OkButton]),
            12 => (Loc.Get("SaveDlgNoDataImport"), [OkButton]),
            _ => (Loc.Format("DlgSystemMessage", type), [OkButton]),
        };
    }

    /// <summary>Shows the message of a user / system / error code / progress bar save data dialog on the host UI, if
    /// there is one: a message with buttons keeps the substatus RUNNING until the user answers (YES/OK = button 1, NO
    /// = 2; the result stays OK, as in Vita3K).</summary>
    void SaveShowUi(uint param)
    {
        HideUi();
        _saveBarPercent = 0;
        if (MessageBackend is not { } ui) return;
        int disp = (int)GuestMemory.R32(param + 0x54);
        string text;
        MessageDialogButton[] buttons;
        int? progress = null;
        switch (_saveMode)
        {
            case SaveModeUserMsg:
            {
                // SceSaveDataDialogUserMessageParam: buttonType (OK 0, YESNO 1, NONE 2), msg*, targetSlot
                uint up = GuestMemory.R32(param + 0x60);
                int buttonType = up != 0 ? (int)GuestMemory.R32(up) : 0;
                text = up != 0 && GuestMemory.R32(up + 4) is var m and not 0 ? GuestMemory.ReadCString(m) : "";
                buttons = buttonType switch { 1 => YesNoButtons, SaveButtonTypeNone => [], _ => [OkButton] };
                break;
            }
            case SaveModeSystemMsg:
            {
                uint sp = GuestMemory.R32(param + 0x64);
                (text, buttons) = SaveSystemMessage(sp != 0 ? (int)GuestMemory.R32(sp) : 0, sp != 0 ? GuestMemory.R32(sp + 4) : 0, disp);
                break;
            }
            case SaveModeErrorCode:
            {
                uint ep = GuestMemory.R32(param + 0x68);
                text = Loc.Format("DlgError", $"0x{(ep != 0 ? GuestMemory.R32(ep) : 0):X8}");
                buttons = [OkButton];
                break;
            }
            case SaveModeProgressBar:
                text = Loc.Get(disp switch { SaveDispLoad => "SaveDlgProgressLoad", SaveDispDelete => "SaveDlgProgressDelete", _ => "SaveDlgProgressSave" });
                buttons = [];
                progress = 0;
                break;
            default: return; // the slot modes stay automatic
        }
        Log.Info($"SaveDataDialog: showing \"{text}\" ({buttons.Length} buttons)");
        if (buttons.Length > 0) { _saveSub = StatusRunning; _saveButton = 0; }
        ShowUi(ui, new MessageDialogRequest(text, buttons, progress), i =>
        {
            if (!SaveRunning) return;
            _saveButton = buttons[i].Id;
            _saveSub = StatusFinished;
            Log.Info($"SaveDataDialog: the user chose \"{buttons[i].Label}\" (button {buttons[i].Id})");
        });
    }

    [Hle]
    int sceSaveDataDialogContinue(uint param)
    {
        if (!SaveRunning) return CommonDialogError.NOT_RUNNING;
        if (param == 0) return CommonDialogError.NULL;
        _saveMode = (int)GuestMemory.R32(param + 0x50);
        _saveSub = SaveSubStatusFor(param);
        _saveButton = 1;
        SaveShowUi(param);
        return 0;
    }
    [Hle] int sceSaveDataDialogGetStatus() => State.StatusOf(DialogType.SaveData);
    [Hle] int sceSaveDataDialogGetSubStatus() => SaveRunning ? _saveSub : StatusNone;
    [Hle] int sceSaveDataDialogFinish(uint param) { if (!SaveRunning) return CommonDialogError.NOT_RUNNING; State.Finish(ResultOk); HideUi(); return 0; }
    [Hle] int sceSaveDataDialogAbort() { if (!SaveRunning) return CommonDialogError.NOT_RUNNING; State.Finish(ResultAborted); HideUi(); return 0; }
    [Hle] int sceSaveDataDialogTerm() { int r = State.Term(DialogType.SaveData); if (r == 0) { _saveSub = StatusNone; HideUi(); } return r; }
    [Hle] int sceSaveDataDialogProgressBarInc(int target, uint delta) { _saveBarPercent = Math.Min(100, _saveBarPercent + delta); UiProgress((int)_saveBarPercent, null); return 0; }
    [Hle] int sceSaveDataDialogProgressBarSetValue(int target, uint rate) { _saveBarPercent = Math.Min(100, rate); UiProgress((int)_saveBarPercent, null); return 0; }
    [Hle] int sceSaveDataDialogSubClose() { _saveSub = StatusFinished; HideUi(); return 0; }
    uint _saveBarPercent;

    [Hle]
    int sceSaveDataDialogGetResult(uint result)
    {
        if (result == 0) return CommonDialogError.NULL;
        if (State.StatusOf(DialogType.SaveData) == StatusNone) return CommonDialogError.NOT_FINISHED;
        // SceSaveDataDialogResult: mode, result, buttonId, slotId, slotInfo*, userdata, reserved[32]
        GuestMemory.Fill(result, 0, 0x38);
        GuestMemory.W32(result, (uint)_saveMode);
        GuestMemory.W32(result + 4, (uint)State.Result);
        GuestMemory.W32(result + 8, State.Result == ResultAborted ? 0u : (uint)_saveButton); // SCE_SAVEDATA_DIALOG_BUTTON_ID_OK / YES 1, NO 2
        GuestMemory.W32(result + 12, (uint)_saveSlot);
        if (_saveSlot >= 0)
        {
            // SceSaveDataDialogSlotInfo { isExist, slotParam*, reserved[32] }
            if (_saveSlotInfo == 0) _saveSlotInfo = Emu.Memory.Alloc(0x100, "savedata dialog slot info");
            var appUtil = Emu.Hle.Modules.OfType<AppUtil>().First();
            bool exists = appUtil.SlotExists((uint)_saveSlot);
            GuestMemory.Fill(_saveSlotInfo, 0, 0x100);
            GuestMemory.W32(_saveSlotInfo, exists ? 1u : 0u);
            if (exists) { appUtil.ReadSlotParam((uint)_saveSlot, _saveSlotInfo + 0x40); GuestMemory.W32(_saveSlotInfo + 4, _saveSlotInfo + 0x40); }
            GuestMemory.W32(result + 16, _saveSlotInfo);
        }
        GuestMemory.W32(result + 20, _saveUserData);
        return 0;
    }

    // ------------------------------------------------------------------ ImeDialog

    const int ImeErrParam = unchecked((int)0x80102001), ImeErrDialogMode = unchecked((int)0x80102003),
        ImeErrTextBoxMode = unchecked((int)0x80102004), ImeErrTitle = unchecked((int)0x80102005);
    const int ImeButtonNone = 0, ImeButtonClose = 1, ImeButtonEnter = 2;
    const uint ImeOptionMultiline = 1;
    int _imeButton;
    /// <summary>Open IME dialog session (bumped by every Init and Abort, so a late host answer is ignored).</summary>
    int _imeSession;
    uint _imeBuffer, _imeMaxLen, _imeOption;
    string _imeTitle = "";
    IImeDialogBackend? _imeBackend;

    /// <summary>Test hook: the host text entry (null = <see cref="Emulator"/>'s <c>Host.ImeDialog</c>).</summary>
    internal IImeDialogBackend? ImeBackendOverride;

    /// <summary>The text as the dialog returns it: CRLF folded to LF, line breaks removed unless the dialog is
    /// multiline, then cut to <paramref name="maxLen"/> UTF-16 units without splitting a surrogate pair.</summary>
    internal static string ImeResultText(string text, uint option, int maxLen)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if ((option & ImeOptionMultiline) == 0) text = text.Replace("\n", "");
        if (text.Length > maxLen) text = text[..maxLen];
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return text;
    }

    /// <summary>
    /// SceImeDialogParam (0xA8): +0x14 type, +0x18 option, +0x20 dialogMode, +0x24 textBoxMode, +0x28 title*,
    /// +0x2C maxTextLength, +0x30 initialText*, +0x34 inputTextBuffer*, +0x38 commonParam.
    /// Answered in one of three ways: with --ime-text (<see cref="ImeDefaultText"/>, automated runs) the text is "typed"
    /// and Enter pressed at once; with a host text entry (<see cref="HostServices.ImeDialog"/>: the desktop overlay, the
    /// Android soft keyboard) the dialog stays RUNNING until the user confirms (Enter: result OK, button ENTER, the text
    /// in inputTextBuffer) or cancels (result USER_CANCELED, button CLOSE, the buffer keeps the initial text); without
    /// either the initial text is confirmed at once.
    /// </summary>
    [Hle]
    int sceImeDialogInit(uint param)
    {
        if (param == 0) return CommonDialogError.NULL;
        uint type = GuestMemory.R32(param + 0x14), option = GuestMemory.R32(param + 0x18);
        uint dialogMode = GuestMemory.R32(param + 0x20), textBoxMode = GuestMemory.R32(param + 0x24);
        uint titlePtr = GuestMemory.R32(param + 0x28), maxLen = GuestMemory.R32(param + 0x2C);
        uint initPtr = GuestMemory.R32(param + 0x30), buffer = GuestMemory.R32(param + 0x34);
        if (maxLen == 0 || maxLen > 2048 || buffer == 0) return ImeErrParam;
        if (dialogMode > 1) return ImeErrDialogMode;
        if (textBoxMode > 2) return ImeErrTextBoxMode;
        string title = ReadUtf16(titlePtr, 129);
        if (title.Length > 128) return ImeErrTitle;
        string initial = ReadUtf16(initPtr, (int)maxLen);
        int r = State.Begin(DialogType.Ime);
        if (r < 0) return r;
        var backend = ImeDefaultText == null ? ImeBackendOverride ?? Emu?.Host.ImeDialog : null;
        int session;
        lock (State.Lock)
        {
            session = ++_imeSession;
            _imeBuffer = buffer; _imeMaxLen = maxLen; _imeOption = option; _imeTitle = title;
            _imeButton = ImeButtonNone;
            _imeBackend = backend;
            WriteUtf16(buffer, ImeResultText(initial, option, (int)maxLen), (int)maxLen);
        }
        if (backend != null)
        {
            Log.Info($"ImeDialog \"{title}\": waiting for the host keyboard (type {type}, max {maxLen}, {initial.Length} characters)"); // never what was typed
            backend.Open(new ImeDialogRequest(title, initial, (int)maxLen, (int)type, (option & ImeOptionMultiline) != 0, (int)textBoxMode) { CircleConfirms = CircleConfirms },
                text => ImeAnswer(session, text));
            return 0;
        }
        // automated runs: the user "types" --ime-text (or keeps the initial text) and presses Enter
        string answer = ImeDefaultText ?? initial;
        if (answer.Length == 0) answer = "Player"; // many games refuse an empty name and reopen the keyboard forever
        ImeAnswer(session, answer);
        return 0;
    }

    /// <summary>The user's answer (any thread): the text, or null for Cancel. Ignored once the session is over.</summary>
    internal void ImeAnswer(int session, string? text)
    {
        lock (State.Lock)
        {
            if (session != _imeSession || State.StatusOf(DialogType.Ime) != StatusRunning) return;
            if (text == null)
            {
                _imeButton = ImeButtonClose;
                State.Finish(ResultUserCanceled);
                _imeBackend = null;
                Log.Info($"ImeDialog \"{_imeTitle}\": canceled");
                return;
            }
            string s = ImeResultText(text, _imeOption, (int)_imeMaxLen);
            WriteUtf16(_imeBuffer, s, (int)_imeMaxLen);
            _imeButton = ImeButtonEnter;
            State.Finish(ResultOk);
            _imeBackend = null;
            Log.Info($"ImeDialog \"{_imeTitle}\": entered {s.Length} characters");
        }
    }

    /// <summary>Current IME dialog session (tests).</summary>
    internal int ImeSession { get { lock (State.Lock) return _imeSession; } }

    [Hle] int sceImeDialogGetStatus() => State.StatusOf(DialogType.Ime);

    /// <summary>SceImeDialogResult (0x24): +0 result, +4 button.</summary>
    [Hle]
    int sceImeDialogGetResult(uint result)
    {
        if (result == 0) return CommonDialogError.NULL;
        int r = State.ResultCheck(DialogType.Ime);
        if (r < 0) return r;
        GuestMemory.Fill(result, 0, 0x24);
        GuestMemory.W32(result, (uint)State.Result);
        GuestMemory.W32(result + 4, State.Result == ResultAborted ? ImeButtonNone : (uint)_imeButton);
        return 0;
    }

    [Hle] int sceImeDialogTerm() => State.Term(DialogType.Ime);

    /// <summary>Closes the host text entry (if it is still open) and finishes ABORTED.</summary>
    [Hle]
    int sceImeDialogAbort()
    {
        IImeDialogBackend? backend;
        int r;
        lock (State.Lock)
        {
            bool running = State.StatusOf(DialogType.Ime) == StatusRunning;
            r = State.Abort(DialogType.Ime);
            backend = running ? _imeBackend : null;
            if (running) { _imeSession++; _imeBackend = null; }
        }
        backend?.Close();
        return r;
    }

    // ------------------------------------------------------------------ NetCheckDialog

    const int NetCheckErrInvalidMode = unchecked((int)0x80100C02), NetCheckErrInvalidPspAdhocParam = unchecked((int)0x80100C07);
    // SceNetCheckDialogMode (psp2/netcheck_dialog.h): ADHOC_CONN 1, PSN 2, PSN_ONLINE 3, PS3_CONNECT 4, PSP_ADHOC_CONN 5,
    // PSP_ADHOC_CREATE 6, PSP_ADHOC_JOIN 7
    internal const int NetCheckModePsn = 2, NetCheckModePsnOnline = 3, NetCheckModePs3Connect = 4,
        NetCheckModePspAdhocConn = 5, NetCheckModePspAdhocCreate = 6, NetCheckModePspAdhocJoin = 7;
    int _netCheckMode;
    bool _netCheckPsnSucceeded;

    /// <summary>
    /// SceNetCheckDialogParam (0xE0): +0x50 mode (1..7), +0x54 npCommunicationId, +0x64 groupName, +0x68 timeoutUs. The
    /// PSN modes (sign in, and sign in + connect) finish OK with psnModeSucceeded when the emulated PSN account is signed
    /// in (<see cref="PsnAccount"/>, as Vita3K does); otherwise the user cancels. A successful PSN_ONLINE check leaves the
    /// console connected, so the NP service state is ONLINE afterwards (<see cref="NpManager.ServiceState"/>). The PSP ad
    /// hoc modes create or join the group on the ad hoc medium (<see cref="NetAdhoc.ConnectGroup"/>): the dialog runs
    /// until the group is made or found (JOIN without a group name is 0x80100C07); with ad hoc off nobody is found and
    /// the user cancels. The Vita's own ad hoc mode (ADHOC_CONN) and PS3_CONNECT have no peers: canceled.
    /// </summary>
    [Hle]
    int sceNetCheckDialogInit(uint param)
    {
        if (param == 0) return CommonDialogError.NULL;
        int mode = (int)GuestMemory.R32(param + 0x50);
        if (mode is < 1 or > 7) return NetCheckErrInvalidMode;
        uint groupName = GuestMemory.R32(param + 0x64);
        if (mode is NetCheckModePspAdhocCreate or NetCheckModePspAdhocJoin && groupName == 0)
        {
            return NetCheckErrInvalidPspAdhocParam;
        }

        int r = State.Begin(DialogType.NetCheck);
        if (r < 0) return r;
        _netCheckMode = mode;
        if (mode >= NetCheckModePspAdhocConn)
        {
            _netCheckPsnSucceeded = false;
            _netCheckFailed = false;
            StartAdhocCheck(mode, groupName == 0 ? new byte[8] : GuestMemory.ReadSpan(groupName, 8).ToArray(),
                GuestMemory.R32(param + 0x68));
            return 0;
        }

        var acct = PsnAccount.Current;
        _netCheckPsnSucceeded = acct.SignedIn && mode is NetCheckModePsn or NetCheckModePsnOnline;
        State.Finish(_netCheckPsnSucceeded ? ResultOk : ResultUserCanceled);
        _netCheckFailed = !_netCheckPsnSucceeded;
        // the PSN_ONLINE check connects the console: NP reports ONLINE from now on
        if (_netCheckPsnSucceeded && mode == NetCheckModePsnOnline)
            Emu?.Hle.Modules.OfType<NpManager>().FirstOrDefault()?.OnPsnOnlineCheckSucceeded();
        Log.Info(_netCheckPsnSucceeded ? $"NetCheckDialog mode {mode}: signed in to PSN as {acct.OnlineId}"
                                       : $"NetCheckDialog mode {mode}: {(acct.SignedIn ? "no peer" : "offline")}, canceled");
        return 0;
    }

    /// <summary>Runs a PSP ad hoc check on its own host thread (finding a group takes beacons) and finishes the dialog
    /// with its result, unless the game aborted it first.</summary>
    void StartAdhocCheck(int mode, byte[] groupName, uint timeoutUs)
    {
        NetAdhoc? adhoc = Emu?.Hle.Modules.OfType<NetAdhoc>().FirstOrDefault();
        long timeout = timeoutUs == 0 ? NetAdhoc.DefaultJoinTimeoutUs : timeoutUs;
        bool Aborted() => State.StatusOf(DialogType.NetCheck) != StatusRunning;
        var thread = new Thread(() =>
        {
            int result = adhoc?.ConnectGroup(mode, groupName, timeout, Aborted) ?? ResultUserCanceled;
            lock (State.Lock)
            {
                if (State.Type == DialogType.NetCheck && State.Status == StatusRunning)
                {
                    State.Finish(result);
                    _netCheckFailed = result != ResultOk;
                }
            }
        })
        {
            IsBackground = true,
            Name = "netcheck-adhoc",
        };
        thread.Start();
    }

    [Hle] int sceNetCheckDialogGetStatus() => State.StatusOf(DialogType.NetCheck);

    /// <summary>SceNetCheckDialogResult (0x84): +0 result, +4 psnModeSucceeded.</summary>
    [Hle]
    int sceNetCheckDialogGetResult(uint result)
    {
        if (result == 0) return CommonDialogError.NULL;
        lock (State.Lock)
        {
            if (State.Type != DialogType.NetCheck) return CommonDialogError.NOT_IN_USE;
            if (State.Status != StatusFinished) return CommonDialogError.NOT_FINISHED;
        }
        GuestMemory.Fill(result, 0, 0x84);
        GuestMemory.W32(result, (uint)State.Result);
        GuestMemory.W32(result + 4, _netCheckPsnSucceeded && State.Result == ResultOk ? 1u : 0u);
        return 0;
    }

    [Hle] int sceNetCheckDialogTerm() => State.Term(DialogType.NetCheck);
    [Hle] int sceNetCheckDialogAbort() => State.Abort(DialogType.NetCheck);

    /// <summary>Only meaningful after a successful PS3_CONNECT check, which never happens offline.</summary>
    [Hle]
    int sceNetCheckDialogGetPS3ConnectInfo(uint info)
    {
        if (info == 0) return CommonDialogError.NULL;
        lock (State.Lock)
        {
            if (State.Type != DialogType.NetCheck) return CommonDialogError.NOT_IN_USE;
            if (State.Status != StatusFinished) return CommonDialogError.NOT_FINISHED;
            if (_netCheckMode != NetCheckModePs3Connect || State.Result != ResultOk) return CommonDialogError.NOT_AVAILABLE;
        }
        return CommonDialogError.NOT_AVAILABLE;
    }

    // ------------------------------------------------------------------ NP dialogs (no PSN server: canceled)

    [Hle] int sceNpMessageDialogInit(uint param) => SimpleInit(DialogType.NpMessage, param, ResultUserCanceled);
    [Hle] int sceNpMessageDialogGetStatus() => State.StatusOf(DialogType.NpMessage);
    [Hle] int sceNpMessageDialogGetResult(uint result) => SimpleResult(DialogType.NpMessage, result);
    [Hle] int sceNpMessageDialogAbort() => State.Abort(DialogType.NpMessage);
    [Hle] int sceNpMessageDialogTerm() => State.Term(DialogType.NpMessage);

    // The first-run "Preparing trophies" dialog: trophies work offline, so it finishes OK at once.
    // SceNpTrophySetupDialogParam: +0x50 context, +0x54 options; result (0x84): +0 result.
    [Hle] int sceNpTrophySetupDialogInit(uint param) => SimpleInit(DialogType.NpTrophySetup, param, ResultOk);
    [Hle] int sceNpTrophySetupDialogGetStatus() => State.StatusOf(DialogType.NpTrophySetup);
    [Hle] int sceNpTrophySetupDialogGetResult(uint result) => SimpleResult(DialogType.NpTrophySetup, result, 0x84);
    [Hle] int sceNpTrophySetupDialogAbort() => State.Abort(DialogType.NpTrophySetup);
    [Hle] int sceNpTrophySetupDialogTerm() => State.Term(DialogType.NpTrophySetup);

    [Hle] int sceNpFriendListDialogInit(uint param) => SimpleInit(DialogType.NpFriendList, param, ResultUserCanceled);
    [Hle] int sceNpFriendListDialogGetStatus() => State.StatusOf(DialogType.NpFriendList);
    [Hle] int sceNpFriendListDialogGetResult(uint result) => SimpleResult(DialogType.NpFriendList, result);
    [Hle] int sceNpFriendListDialogTerm() => State.Term(DialogType.NpFriendList);
    [Hle] int sceNpFriendListDialogAbort() => State.Abort(DialogType.NpFriendList);

    [Hle] int sceNpFriendList2DialogInit(uint param) => SimpleInit(DialogType.NpFriendList2, param, ResultUserCanceled);
    [Hle] int sceNpFriendList2DialogGetStatus() => State.StatusOf(DialogType.NpFriendList2);
    [Hle] int sceNpFriendList2DialogGetResult(uint result) => SimpleResult(DialogType.NpFriendList2, result);
    [Hle] int sceNpFriendList2DialogTerm() => State.Term(DialogType.NpFriendList2);
    [Hle] int sceNpFriendList2DialogAbort() => State.Abort(DialogType.NpFriendList2);

    [Hle] int sceNpProfileDialogInit(uint param) => SimpleInit(DialogType.NpProfile, param, ResultUserCanceled);
    [Hle] int sceNpProfileDialogGetStatus() => State.StatusOf(DialogType.NpProfile);
    [Hle] int sceNpProfileDialogGetResult(uint result) => SimpleResult(DialogType.NpProfile, result);
    [Hle] int sceNpProfileDialogTerm() => State.Term(DialogType.NpProfile);
    [Hle] int sceNpProfileDialogAbort() => State.Abort(DialogType.NpProfile);

    // Unnamed NP dialog family imported by Killzone Mercenary (Init/GetStatus/GetResult/Term/Abort, param with an NP
    // communication id at +0x50). Finishes canceled; GetResult writes only +0 (result) and +4 (0) since the size is unknown.
    [Hle("sceCommonDialog_33626E2C", Nid = 0x33626E2C, Library = "SceCommonDialog")]
    int KzDialogInit(uint param)
    {
        if (param != 0) Log.Info($"sceCommonDialog_33626E2C: commId {Encoding.ASCII.GetString(GuestMemory.Span(param + 0x50, 9))} +0x5C={GuestMemory.R32(param + 0x5C):X8}");
        return SimpleInit(DialogType.KzUnknown, param, ResultUserCanceled);
    }

    [Hle("sceCommonDialog_B7D4C911", Nid = 0xB7D4C911, Library = "SceCommonDialog")]
    int KzDialogGetStatus() => State.StatusOf(DialogType.KzUnknown);

    [Hle("sceCommonDialog_D1858A78", Nid = 0xD1858A78, Library = "SceCommonDialog")]
    int KzDialogGetResult(uint result)
    {
        int r = SimpleResult(DialogType.KzUnknown, result);
        if (r == 0) GuestMemory.W32(result + 4, 0);
        return r;
    }

    [Hle("sceCommonDialog_BEBAEF25", Nid = 0xBEBAEF25, Library = "SceCommonDialog")]
    int KzDialogTerm() => State.Term(DialogType.KzUnknown);

    [Hle("sceCommonDialog_B55CF0E3", Nid = 0xB55CF0E3, Library = "SceCommonDialog")]
    int KzDialogAbort() => State.Abort(DialogType.KzUnknown);

    // ------------------------------------------------------------------ other families (P1): nothing to pick or no device

    /// <summary>ScePhotoImportDialogResult (0x28): +0 result, +4 item count.</summary>
    [Hle] int scePhotoImportDialogInit(uint param) => SimpleInit(DialogType.PhotoImport, param, ResultUserCanceled);
    [Hle] int scePhotoImportDialogGetStatus() => State.StatusOf(DialogType.PhotoImport);
    [Hle] int scePhotoImportDialogGetResult(uint result) => SimpleResult(DialogType.PhotoImport, result, 0x28);
    [Hle] int scePhotoImportDialogTerm() => State.Term(DialogType.PhotoImport);
    [Hle] int scePhotoImportDialogAbort() => State.Abort(DialogType.PhotoImport);

    /// <summary>ScePhotoReviewDialogParam: +0x54 path[0x400]; result (0x24). Just "shows" the photo.</summary>
    [Hle]
    int scePhotoReviewDialogInit(uint param)
    {
        if (param != 0) Log.Info($"PhotoReviewDialog: {GuestMemory.ReadCString(param + 0x54, 0x400)}");
        return SimpleInit(DialogType.PhotoReview, param, ResultOk);
    }
    [Hle] int scePhotoReviewDialogGetStatus() => State.StatusOf(DialogType.PhotoReview);
    [Hle] int scePhotoReviewDialogGetResult(uint result) => SimpleResult(DialogType.PhotoReview, result, 0x24);
    [Hle] int scePhotoReviewDialogTerm() => State.Term(DialogType.PhotoReview);
    [Hle] int scePhotoReviewDialogAbort() => State.Abort(DialogType.PhotoReview);

    [Hle(Cost = HleCost.SchedulerWait)] int sceCameraImportDialogInit(uint param) => SimpleInit(DialogType.CameraImport, param, ResultUserCanceled);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCameraImportDialogGetStatus() => State.StatusOf(DialogType.CameraImport);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCameraImportDialogGetResult(uint result) => SimpleResult(DialogType.CameraImport, result);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCameraImportDialogTerm() => State.Term(DialogType.CameraImport);
    [Hle(Cost = HleCost.SchedulerWait)] int sceCameraImportDialogAbort() => State.Abort(DialogType.CameraImport);

    [Hle] int sceVideoImportDialogInit(uint param) => SimpleInit(DialogType.VideoImport, param, ResultUserCanceled);
    [Hle] int sceVideoImportDialogGetStatus() => State.StatusOf(DialogType.VideoImport);
    [Hle] int sceVideoImportDialogGetResult(uint result) => SimpleResult(DialogType.VideoImport, result);
    [Hle] int sceVideoImportDialogTerm() => State.Term(DialogType.VideoImport);
    [Hle] int sceVideoImportDialogAbort() => State.Abort(DialogType.VideoImport);

    [Hle] int sceCompanionUtilDialogInit(uint param) => SimpleInit(DialogType.CompanionUtil, param, ResultUserCanceled);
    [Hle] int sceCompanionUtilDialogGetStatus() => State.StatusOf(DialogType.CompanionUtil);
    [Hle] int sceCompanionUtilDialogGetResult(uint result) => SimpleResult(DialogType.CompanionUtil, result);
    [Hle] int sceCompanionUtilDialogTerm() => State.Term(DialogType.CompanionUtil);
    [Hle] int sceCompanionUtilDialogAbort() => State.Abort(DialogType.CompanionUtil);

    [Hle] int sceCrossControllerDialogInit(uint param) => SimpleInit(DialogType.CrossController, param, ResultUserCanceled);
    [Hle] int sceCrossControllerDialogGetStatus() => State.StatusOf(DialogType.CrossController);
    [Hle] int sceCrossControllerDialogGetResult(uint result) => SimpleResult(DialogType.CrossController, result);
    [Hle] int sceCrossControllerDialogTerm() => State.Term(DialogType.CrossController);
    [Hle] int sceCrossControllerDialogAbort() => State.Abort(DialogType.CrossController);

    [Hle] int sceRemoteOSKDialogInit(uint param) => SimpleInit(DialogType.RemoteOsk, param, ResultUserCanceled);
    [Hle] int sceRemoteOSKDialogGetStatus() => State.StatusOf(DialogType.RemoteOsk);
    [Hle] int sceRemoteOSKDialogGetResult(uint result) => SimpleResult(DialogType.RemoteOsk, result);
    [Hle] int sceRemoteOSKDialogTerm() => State.Term(DialogType.RemoteOsk);
    [Hle] int sceRemoteOSKDialogAbort() => State.Abort(DialogType.RemoteOsk);

    [Hle] int sceStoreCheckoutDialogInit(uint param) => SimpleInit(DialogType.StoreCheckout, param, ResultUserCanceled);
    [Hle] int sceStoreCheckoutDialogGetStatus() => State.StatusOf(DialogType.StoreCheckout);
    [Hle] int sceStoreCheckoutDialogGetResult(uint result) => SimpleResult(DialogType.StoreCheckout, result);
    [Hle] int sceStoreCheckoutDialogTerm() => State.Term(DialogType.StoreCheckout);
    [Hle] int sceStoreCheckoutDialogAbort() => State.Abort(DialogType.StoreCheckout);

    [Hle] int sceNpSnsFacebookDialogInit(uint param) => SimpleInit(DialogType.NpSnsFacebook, param, ResultUserCanceled);
    [Hle] int sceNpSnsFacebookDialogGetStatus() => State.StatusOf(DialogType.NpSnsFacebook);
    [Hle] int sceNpSnsFacebookDialogGetResult(uint result) => SimpleResult(DialogType.NpSnsFacebook, result);
    [Hle] int sceNpSnsFacebookDialogGetResultLongToken(uint result) => result == 0 ? CommonDialogError.NULL : CommonDialogError.NOT_AVAILABLE; // never logged in
    [Hle] int sceNpSnsFacebookDialogTerm() => State.Term(DialogType.NpSnsFacebook);
    [Hle] int sceNpSnsFacebookDialogAbort() => State.Abort(DialogType.NpSnsFacebook);

    [Hle] int sceTwDialogInit(uint param) => SimpleInit(DialogType.Tw, param, ResultUserCanceled);
    [Hle] int sceTwDialogGetStatus() => State.StatusOf(DialogType.Tw);
    [Hle] int sceTwDialogGetResult(uint result) => SimpleResult(DialogType.Tw, result);
    [Hle] int sceTwDialogTerm() => State.Term(DialogType.Tw);
    [Hle] int sceTwDialogAbort() => State.Abort(DialogType.Tw);

    // PSP save data dialog: a regular common dialog family in libcdlg (Init/Continue/GetResult/Term over the shared slot)
    // that only the PSP emulator process drives. Its param/result layouts are not documented, so a Vita title calling
    // it gets a dialog that is canceled at once and only the leading SceCommonDialog result word is written.
    [Hle] int scePspSaveDataDialogInit(uint param) => SimpleInit(DialogType.PspSaveData, param, ResultUserCanceled);
    [Hle]
    int scePspSaveDataDialogContinue(uint param)
    {
        if (param == 0) return CommonDialogError.NULL;
        return State.StatusOf(DialogType.PspSaveData) == StatusNone ? CommonDialogError.NOT_IN_USE : 0;
    }
    [Hle] int scePspSaveDataDialogGetResult(uint result) => SimpleResult(DialogType.PspSaveData, result);
    [Hle] int scePspSaveDataDialogTerm() => State.Term(DialogType.PspSaveData);

    // the Init NID of TwLoginDialog is unknown, so it is never active
    [Hle] int sceTwLoginDialogGetStatus() => State.StatusOf(DialogType.TwLogin);
    [Hle] int sceTwLoginDialogGetResult(uint result) => SimpleResult(DialogType.TwLogin, result);
    [Hle] int sceTwLoginDialogTerm() => State.Term(DialogType.TwLogin);
    [Hle] int sceTwLoginDialogAbort() => State.Abort(DialogType.TwLogin);
}
