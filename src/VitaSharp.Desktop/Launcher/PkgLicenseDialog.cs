using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using VitaSharp.Core.Package;
using VitaSharp.Desktop.Launcher.Ui;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Desktop.Launcher;

/// <summary>Asks for the license of a package (the launcher and the RetroArch installer).</summary>
static class PkgLicenseDialog
{
    /// <summary>The license of a package: a work.bin/.rif file chosen with the picker, or a zRIF pasted in the text
    /// field (the text NoNpDrm and pkg2zip lists give). Returns the file path or the zRIF text; null when cancelled.</summary>
    public static async Task<string?> Ask(Window owner, Kit kit, string pkg, PkgInfo? info, Action<Window, TextBox, Action>? opened = null)
    {
        string? result = null;
        Window? dlg = null;
        var zrif = new TextBox { Watermark = S.ZrifWatermark, AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MinHeight = 60, CornerRadius = new CornerRadius(12) };
        var error = kit.Wrap("", 12.5, static p => p.Danger).Also(t => t.IsVisible = false);
        void Fail(string message)
        {
            error.Text = message;
            error.IsVisible = true;
        }
        void Submit()
        {
            string text = new((zrif.Text ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (text.Length == 0)
            {
                Fail(S.ZrifEmpty);
                return;
            }
            if (!Zrif.LooksLikeZrif(text))
            {
                Fail(S.ZrifNot);
                return;
            }
            try
            {
                Zrif.Decode(text);
            }
            catch (Exception e)
            {
                Fail(S.ZrifUnreadable(e.Message));
                return;
            }
            result = text;
            dlg?.Close();
        }
        var install = kit.Primary(S.Install, null, Submit, 40, 100);
        var file = kit.Secondary(S.ChooseLicenseFile, "key", async () =>
        {
            var lics = await dlg!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = S.PickLicenseTitle,
                FileTypeFilter = [new FilePickerFileType(S.LicenseFileType) { Patterns = ["*.bin", "*.rif"] }, FilePickerFileTypes.All],
            });
            if (lics.FirstOrDefault()?.TryGetLocalPath() is { } path)
            {
                result = path;
                dlg.Close();
            }
        }, 40);
        var cancel = kit.Secondary(S.Cancel, null, () => dlg?.Close(), 40);
        var buttons = kit.HStack(8, cancel, install);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = kit.VStack(12, kit.Heading(S.LicenseFor(Path.GetFileName(pkg)), 18),
            info != null ? kit.Text(S.PkgNeedsLicense(info), 13, FontWeight.SemiBold, static p => p.Accent) : null,
            kit.Wrap(S.LicenseText, 13.5, static p => p.TextSoft), zrif, file.Also(f => f.HorizontalAlignment = HorizontalAlignment.Left), error, buttons);
        panel.Margin = new Thickness(24);
        dlg = MainWindow.Dialog(panel, 500);
        if (opened != null)
        {
            dlg.Opened += (_, _) => opened(dlg, zrif, Submit);
        }

        await dlg.ShowDialog(owner);
        return result;
    }
}
