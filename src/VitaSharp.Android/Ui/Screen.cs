using VitaSharp.Core.Localization;
using MauiReactor;
using MauiReactor.Shapes;
using VitaSharp.Android.Game;
using VitaSharp.Android.Services;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Android.Ui;

/// <summary>Props of a screen about one game.</summary>
public sealed class GameProps
{
    public string TitleId { get; set; } = "";
}

/// <summary>No props.</summary>
public sealed class NoProps;

/// <summary>
/// Base of every screen: the building blocks of the mockups (header with back button, cards, setting rows, chips,
/// progress bars, buttons) and the pickers, so the pages read as a description of the screen.
/// </summary>
public abstract class Screen<TState, TProps> : Component<TState, TProps>
    where TState : class, new()
    where TProps : class, new()
{
    // ------------------------------------------------------------------ page frame

    /// <summary>A full page: optional header (title, back arrow) and a scrolling body; <paramref name="overlay"/> (already
    /// placed in grid row 1) floats over the body.</summary>
    protected VisualNode Page(string title, VisualNode body, bool back = true, string? kicker = null, VisualNode? overlay = null) =>
        ContentPage(PageBody(title, body, back, kicker, overlay)).HasNavigationBar(false).BackgroundColor(Palette.Background);

    /// <summary>The content of <see cref="Page"/> without the page (the tabs of the root page).</summary>
    protected VisualNode PageBody(string title, VisualNode body, bool back = false, string? kicker = null, VisualNode? overlay = null) =>
        Grid("Auto,*", "*",
            Header(title, back, kicker),
            VScrollView(VStack(body, BoxView().HeightRequest(24).Color(Colors.Transparent))).GridRow(1),
            overlay);

    protected MauiReactor.HStack Header(string title, bool back, string? kicker = null) =>
        HStack(
            back ? IconButton("\u2039", () => Navigation?.PopAsync()) : null,
            VStack(
                kicker != null ? Label(kicker.ToUpperInvariant()).FontSize(12).TextColor(Palette.Muted).CharacterSpacing(1) : null,
                // a long title wraps on a narrow screen instead of ending in an ellipsis
                Label(title).FontFamily(Fonts.SoraBold).FontSize(back ? 22 : 28).LineBreakMode(LineBreakMode.WordWrap)
            ).Spacing(2).VCenter()
        ).Spacing(14).Padding(20, 20, 20, 8);

    protected MauiReactor.Border IconButton(string glyph, Action onTap, double size = 44) =>
        Border(Label(glyph).FontSize(22).TextColor(Palette.Text).Center())
            .StrokeShape(new RoundRectangle().CornerRadius(14)).Stroke(Palette.BorderStrong).StrokeThickness(1)
            .BackgroundColor(Palette.Surface).WidthRequest(size).HeightRequest(size)
            .OnTapped(onTap);

    // ------------------------------------------------------------------ blocks

    protected MauiReactor.Grid SectionTitle(string text, string? right = null) =>
        Grid("Auto", "*,Auto",
            Label(text).FontFamily(Fonts.SoraSemiBold).FontSize(16),
            right != null ? Label(right).FontSize(12).TextColor(Palette.Muted).GridColumn(1).VEnd() : null
        ).Margin(20, 18, 20, 8);

    protected MauiReactor.Border Card(params VisualNode?[] children) =>
        Border(VStack(children).Spacing(0))
            .StrokeShape(new RoundRectangle().CornerRadius(20)).Stroke(Palette.Border).StrokeThickness(1)
            .BackgroundColor(Palette.Surface).Margin(20, 0, 20, 12);

    protected MauiReactor.BoxView Divider() => BoxView().HeightRequest(1).Color(Palette.Border).Margin(16, 0);

    /// <summary>The screen's width in dp (the narrow-screen layout of <see cref="Row"/>).</summary>
    protected static double ScreenWidthDp =>
        DeviceDisplay.MainDisplayInfo is { Density: > 0 } display ? display.Width / display.Density : 0;

    /// <summary>A setting row: label (and detail), value and a chevron when it opens something. The value wraps; on a
    /// narrow screen, a value that would squeeze the label goes below it (<see cref="NarrowLayout"/>).</summary>
    protected MauiReactor.Grid Row(string label, string? value = null, Action? onTap = null, string? detail = null, Color? valueColor = null)
    {
        bool below = NarrowLayout.ValueBelow(ScreenWidthDp, value);
        var row = Grid("Auto", "*,Auto,Auto",
            VStack(
                Label(label).FontFamily(Fonts.InterMedium).FontSize(15),
                detail != null ? Label(detail).FontSize(12).TextColor(Palette.Muted) : null,
                below ? Label(value).FontSize(14).TextColor(valueColor ?? Palette.Muted).LineBreakMode(LineBreakMode.WordWrap).Margin(0, 2, 0, 0) : null
            ).Spacing(2).VCenter(),
            value != null && !below ? Label(value).FontSize(14).TextColor(valueColor ?? Palette.Muted).VCenter().HEnd()
                .HorizontalTextAlignment(TextAlignment.End).LineBreakMode(LineBreakMode.WordWrap)
                .MaximumWidthRequest(NarrowLayout.MaxValueWidthDp).GridColumn(1).Margin(8, 0, 0, 0) : null,
            onTap != null ? Label("\u203A").FontSize(20).TextColor(Palette.Faint).VCenter().GridColumn(2).Margin(10, 0, 0, 0) : null
        ).Padding(16, 14).MinimumHeightRequest(56);
        return onTap != null ? row.OnTapped(onTap) : row;
    }

    /// <summary>A row of chips that wraps to the next line on a narrow screen instead of running off it.</summary>
    protected MauiReactor.FlexLayout ChipRow(params MauiReactor.Border[] chips) =>
        FlexLayout(chips.Select(chip => (VisualNode)chip.Margin(0, 0, 8, 8)).ToArray())
            .Wrap(Microsoft.Maui.Layouts.FlexWrap.Wrap).Direction(Microsoft.Maui.Layouts.FlexDirection.Row);

    protected MauiReactor.Grid ToggleRow(string label, bool value, Action<bool> onChange, string? detail = null, bool enabled = true) =>
        Grid("Auto", "*,Auto",
            VStack(
                Label(label).FontFamily(Fonts.InterMedium).FontSize(15).TextColor(enabled ? Palette.Text : Palette.Faint),
                detail != null ? Label(detail).FontSize(12).TextColor(Palette.Muted) : null
            ).Spacing(2).VCenter(),
            Switch().IsToggled(value).IsEnabled(enabled).OnToggled((s, e) => onChange(e.Value)).GridColumn(1).VCenter()
        ).Padding(16, 10).MinimumHeightRequest(56);

    protected MauiReactor.Border Chip(string text, bool selected, Action onTap) =>
        Border(Label(text).FontFamily(selected ? Fonts.InterSemiBold : Fonts.InterMedium).FontSize(13)
                .TextColor(selected ? Palette.OnAccent : Palette.TextSoft).Center())
            .StrokeShape(new RoundRectangle().CornerRadius(999)).Stroke(selected ? Palette.Accent : Palette.BorderStrong).StrokeThickness(1)
            .BackgroundColor(selected ? Palette.Accent : Colors.Transparent).Padding(14, 0).HeightRequest(34)
            .OnTapped(onTap);

    /// <summary>A thin progress bar (trophy progress).</summary>
    protected MauiReactor.Grid Bar(double fraction, Color? track = null) =>
        Grid("4", $"{Math.Clamp(fraction, 0, 1) * 1000:F0}*,{(1 - Math.Clamp(fraction, 0, 1)) * 1000:F0}*",
            BoxView().Color(Palette.Accent).CornerRadius(2),
            BoxView().Color(track ?? Palette.Track).CornerRadius(2).GridColumn(1)
        ).ColumnSpacing(0).VCenter();

    protected MauiReactor.Button PrimaryButton(string text, Action onTap, bool enabled = true) =>
        Button(text).OnClicked(onTap).IsEnabled(enabled).HeightRequest(54)
            .BackgroundColor(enabled ? Palette.Accent : Palette.BorderStrong);

    protected MauiReactor.Border SecondaryButton(string text, Action onTap, bool enabled = true) =>
        Border(Label(text).FontFamily(Fonts.InterSemiBold).FontSize(15).TextColor(enabled ? Palette.Text : Palette.Faint).Center())
            .StrokeShape(new RoundRectangle().CornerRadius(16)).Stroke(Palette.BorderStrong).StrokeThickness(1)
            .BackgroundColor(Palette.Surface).HeightRequest(48)
            .OnTapped(() => { if (enabled) onTap(); });

    protected MauiReactor.Label Note(string text) =>
        Label(text).FontSize(12).TextColor(Palette.Muted).Margin(24, 0, 24, 12);

    /// <summary>The coloured tile with the game's initials, or its icon0.png.</summary>
    protected MauiReactor.Border Cover(string titleId, string initials, string? iconPath, double size, double corner, double fontSize) =>
        Border(
            iconPath != null
                ? Image().Source(iconPath).Aspect(Aspect.AspectFill)
                : Label(initials).FontFamily(Fonts.SoraBold).FontSize(fontSize).TextColor(Color.FromArgb("#DCE5F7")).Center())
            .StrokeShape(new RoundRectangle().CornerRadius(corner)).StrokeThickness(0)
            .BackgroundColor(Color.FromArgb(Mobile.Core.Library.GameLibrary.CoverColor(titleId)))
            .WidthRequest(size).HeightRequest(size);

    // ------------------------------------------------------------------ dialogs

    /// <summary>A choice from a list (action sheet); null when cancelled.</summary>
    protected async Task<string?> Choose(string title, IReadOnlyList<Choice> choices)
    {
        if (ContainerPage is not { } page)
            return null;
        var labels = choices.Select(c => c.Label).ToArray();
        var picked = await page.DisplayActionSheetAsync(title, Loc.Get("MCancel"), null, labels);
        return choices.FirstOrDefault(c => c.Label == picked)?.Value;
    }

    protected async Task<bool> Confirm(string title, string message, string? accept = null, string? cancel = null) =>
        ContainerPage is { } page && await page.DisplayAlertAsync(title, message, accept, cancel);

    protected async Task Alert(string title, string message)
    {
        if (ContainerPage is { } page)
            await page.DisplayAlertAsync(title, message, Loc.Get("MOk"));
    }

    protected async Task<string?> Prompt(string title, string message, string initial = "", bool password = false)
    {
        if (ContainerPage is not { } page)
            return null;
        return await page.DisplayPromptAsync(title, message, Loc.Get("MOk"), Loc.Get("MCancel"), initialValue: initial,
            keyboard: password ? Keyboard.Default : Keyboard.Text);
    }

    // ------------------------------------------------------------------ starting a game

    /// <summary>Starts a game (or the Vita's system) from a page, after the battery saver notice when it is due
    /// (<see cref="PowerSavingNotice"/>). A phone that does not tell, or a notice that fails, never holds the start
    /// back.</summary>
    protected async void StartGame(string titleId, int loadSlot = 0)
    {
        if (MainActivity.Current is not { } activity || activity.PowerSaving.Asking)
        {
            return;
        }

        bool? saving = PhonePower.IsPowerSaving(activity);
        bool batteryMode = PhonePower.IsBatteryGameMode(activity);
        bool answered = AppServices.Prefs.PowerSavingAnswered;
        bool ask = PowerSavingNotice.ShouldAsk(saving, batteryMode, AppServices.Prefs);
        if (answered != AppServices.Prefs.PowerSavingAnswered)
        {
            AppServices.SavePrefs();
        }

        string told = saving == true || batteryMode ? "battery saver notice not shown" : "";
        if (ask && ContainerPage != null)
        {
            switch (await AskPowerSaving(activity.PowerSaving, saving == true))
            {
                case PowerSavingAnswer.OpenSettings:
                    if (saving != true)
                    {
                        await Alert(Loc.Get("MPowerSavingNotice"), Loc.Get("MGameModeManual"));
                    }
                    else if (!PhonePower.OpenSettings(activity))
                    {
                        await Alert(Loc.Get("MPowerSavingNotice"), Loc.Get("MPowerSavingManual"));
                    }

                    return;
                case PowerSavingAnswer.Cancel:
                    return;
                default:
                    told = "battery saver notice shown";
                    break;
            }
        }

        GameActivity.Launch(activity, titleId, loadSlot: loadSlot, told: told);
    }

    /// <summary>The notice: a list, so touch and a controller both pick an answer, which is saved.</summary>
    async Task<PowerSavingAnswer> AskPowerSaving(PowerSavingNotice notice, bool saver)
    {
        notice.Begin();
        string? choice;
        try
        {
            choice = await Choose(PowerSavingNotice.Title(saver), PowerSavingNotice.Choices(saver));
        }
        catch (Exception e)
        {
            Log.Warn($"Battery saver notice: {e}");
            notice.End(null, AppServices.Prefs);
            return PowerSavingAnswer.Play;
        }

        PowerSavingAnswer answer = notice.End(choice, AppServices.Prefs);
        Log.Info($"Battery saver notice shown: {choice ?? "closed"}");
        if (choice != null)
        {
            AppServices.SavePrefs();
        }

        return answer;
    }

    /// <summary>Runs work off the UI thread and reports failures in a dialog (and the log).</summary>
    protected async Task Run(string what, Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception e)
        {
            Log.Warn($"{what}: {e}");
            await Alert(what, e.Message);
        }
    }
}

public abstract class Screen<TState> : Screen<TState, NoProps> where TState : class, new();
