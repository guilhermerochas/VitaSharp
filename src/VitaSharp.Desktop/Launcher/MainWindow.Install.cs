using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher.Ui;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Desktop.Launcher;

public enum JobState
{
    Waiting, Running, Done, Failed, Cancelled
}

/// <summary>One item of the install queue: a VPK/zip, a PKG with its license or a game folder.</summary>
public sealed class InstallJob
{
    public required string Name { get; init; }
    public required Func<InstallJob, CancellationToken, Task<string?>> Work { get; init; }
    public JobState State { get; set; }
    public double Progress { get; set; }
    public string Detail { get; set; } = "";
    /// <summary>The title installed (to open its page or play it).</summary>
    public string? TitleId { get; set; }
    public DateTime Finished { get; set; }
    public CancellationTokenSource? Cts { get; set; }
}

/// <summary>Instalar pkg / vpk: drop zone, the pickers and the install queue (one install at a time, in order).</summary>
public sealed partial class MainWindow
{
    readonly List<InstallJob> _jobs = new();
    bool _queueRunning;

    void Enqueue(InstallJob job)
    {
        _jobs.Add(job);
        JobsChanged();
        if (!_queueRunning)
        {
            _ = RunQueue();
        }
    }

    async Task RunQueue()
    {
        _queueRunning = true;
        try
        {
            while (_jobs.FirstOrDefault(j => j.State == JobState.Waiting) is { } job)
            {
                job.State = JobState.Running;
                job.Cts = new CancellationTokenSource();
                JobsChanged();
                AppendLog($"> {S.Installing} {job.Name}");
                try
                {
                    job.TitleId = await job.Work(job, job.Cts.Token);
                    job.State = JobState.Done;
                    job.Progress = 1;
                }
                catch (OperationCanceledException)
                {
                    job.State = JobState.Cancelled;
                    job.Detail = S.InstallCancelled;
                    AppendLog(S.InstallCancelled);
                }
                catch (Exception e)
                {
                    job.State = JobState.Failed;
                    job.Detail = e.Message;
                    AppendLog(S.InstallFailed(e.Message));
                }
                finally
                {
                    job.Finished = DateTime.Now;
                    job.Cts.Dispose();
                    job.Cts = null;
                }
                Refresh(rebuild: false);
                SetStatus(job.State switch
                {
                    JobState.Done => job.Detail,
                    JobState.Cancelled => S.InstallCancelledOf(job.Name),
                    _ => S.InstallFailedOf(job.Name),
                });
                JobsChanged();
                if (job.State == JobState.Failed && _page != PageInstall)
                {
                    Navigate(PageInstall);
                }
            }
        }
        finally
        {
            _queueRunning = false;
        }
    }

    bool _jobsDirty;

    /// <summary>Redraws the sidebar card and the install page, at most a few times per second.</summary>
    void JobsChanged()
    {
        if (_jobsDirty)
        {
            return;
        }

        _jobsDirty = true;
        DispatcherTimer.RunOnce(() =>
        {
            _jobsDirty = false;
            RebuildSidebar();
            if (_page == PageInstall)
            {
                ShowPage();
            }
            else if (_page == PageLibrary && _all.Count > 0 && _contentHost.Child is ScrollViewer)
            {
                ShowPage(); // the first-run page becomes the library
            }
        }, TimeSpan.FromMilliseconds(200));
    }

    void Report(InstallJob job, InstallProgress p)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (job.State != JobState.Running)
            {
                return; // a late report after the install finished
            }

            job.Progress = p.Fraction;
            job.Detail = p.Describe();
            SetStatus($"{S.Installing} {job.Name}\u2026 {job.Detail}");
            JobsChanged();
        });
    }

    Control? InstallCard()
    {
        var job = _jobs.FirstOrDefault(j => j.State == JobState.Running);
        if (job == null)
        {
            return null;
        }

        int waiting = _jobs.Count(j => j.State == JobState.Waiting);
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        head.Children.Add(new Border { Margin = new Thickness(0, 0, 8, 0), Child = _k.Icon("download", 16, static p => p.Accent) });
        head.Children.Add(Kit.At(_k.Text(waiting > 0 ? S.InstallingMore(waiting) : S.Installing, 12.5, FontWeight.SemiBold, static p => p.Accent), col: 1));
        head.Children.Add(Kit.At(_k.Text($"{job.Progress * 100:F0}%", 12.5, FontWeight.SemiBold, static p => p.TextSoft), col: 2));
        var body = _k.VStack(8, head, _k.Text(job.Name, 13.5, FontWeight.Medium), _k.Bar(job.Progress, 5), _k.Text(job.Detail, 11.5, color: static p => p.Muted));
        return Kit.Click(new Border
        {
            Background = Kit.B(static p => p.Surface),
            BorderBrush = Kit.B(static p => p.Border),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(14, 12),
            Child = body,
        }, () => Navigate(PageInstall));
    }

    // ------------------------------------------------------------------ page

    Control InstallPage()
    {
        var page = new StackPanel { Margin = new Thickness(36, 28, 36, 32) };
        page.Children.Add(_k.VStack(2, _k.Heading(S.InstallTitle, 30), _k.Wrap(S.InstallSubtitle, 13.5)).Also(h => h.Margin = new Thickness(0, 0, 0, 22)));
        var drop = _k.VStack(10,
            _k.IconChip("download", 52).Also(c => c.HorizontalAlignment = HorizontalAlignment.Center),
            _k.Text(S.DropHere, 15, FontWeight.SemiBold).Also(t => t.HorizontalAlignment = HorizontalAlignment.Center),
            _k.Text(S.DropHint, 12.5, color: static p => p.Muted).Also(t => t.HorizontalAlignment = HorizontalAlignment.Center),
            _k.Flow(10,
                _k.Primary(S.ChooseVpk, "folder", () => _ = InstallVpk(), 42, 0),
                _k.Secondary(S.ChoosePkg, "key", () => _ = InstallPkg(), 42),
                _k.Secondary(S.ChooseFolder, null, () => _ = AddFolder(), 42),
                _k.Secondary(S.ChooseThemeLink, null, () => _ = InstallThemeLink(), 42)).Also(b => { b.HorizontalAlignment = HorizontalAlignment.Center; b.Margin = new Thickness(0, 6, 0, 0); }));
        page.Children.Add(_k.Dashed(drop, 230));

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 26, 0, 12) };
        head.Children.Add(_k.Text(S.Queue, 17, FontWeight.SemiBold));
        if (_jobs.Any(j => j.State is JobState.Done or JobState.Failed or JobState.Cancelled))
        {
            head.Children.Add(Kit.At(Kit.Click(_k.Text(S.ClearFinished, 13, FontWeight.SemiBold, static p => p.Accent), () =>
            {
                _jobs.RemoveAll(j => j.State is JobState.Done or JobState.Failed or JobState.Cancelled);
                JobsChanged();
            }), col: 1));
        }

        page.Children.Add(head);
        if (_jobs.Count == 0)
        {
            page.Children.Add(_k.Card(_k.Wrap(S.QueueEmpty, 13.5), 18, new Thickness(20)));
        }
        else
        {
            var rows = new StackPanel();
            foreach (var j in _jobs.AsEnumerable().Reverse())
            {
                if (rows.Children.Count > 0)
                {
                    rows.Children.Add(_k.Divider(16));
                }

                rows.Children.Add(JobRow(j));
            }
            page.Children.Add(_k.Card(rows, 18, new Thickness(0, 4)));
        }
        // built again at every change of the queue (a click, each progress step): it stays where it was scrolled
        return PageScroll(new ScrollViewer { Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
    }

    Control JobRow(InstallJob j)
    {
        var game = j.TitleId != null ? _all.FirstOrDefault(g => g.TitleId == j.TitleId) : null;
        (string Icon, Func<Palette, Color> Color) look = j.State switch
        {
            JobState.Running => ("download", static p => p.Accent),
            JobState.Waiting => ("clock", static p => p.Muted),
            JobState.Done => ("check", static p => p.Ok),
            _ => ("x", static p => p.Danger),
        };
        var r = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(16, 12) };
        r.Children.Add(game != null && j.State == JobState.Done ? _k.Picture(game.IconPath, 44, 44, 11, game.Initials, 128)
            : _k.IconChip(look.Icon, 44, p => Kit.WithAlpha(look.Color(p), 40), look.Color));
        string detail = j.State switch
        {
            JobState.Waiting => S.Waiting,
            JobState.Running => $"{S.Installing} \u00B7 {j.Detail}",
            JobState.Done => S.InstalledAt(j.Detail, j.Finished),
            JobState.Cancelled => S.InstallCancelled,
            _ => S.FailedBecause(j.Detail),
        };
        var t = _k.VStack(5, _k.HStack(8, _k.Text(game?.Title ?? j.Name, 14, FontWeight.SemiBold), j.State == JobState.Done ? _k.Icon("check", 15, static p => p.Ok, 2.4) : null),
            _k.Wrap(detail, 12.5, p => j.State == JobState.Failed ? p.Danger : p.Muted));
        if (j.State == JobState.Running)
        {
            t.Children.Add(new Border { Width = 520, HorizontalAlignment = HorizontalAlignment.Left, Child = _k.Bar(j.Progress, 5) });
        }

        t.Margin = new Thickness(14, 0, 16, 0);
        t.VerticalAlignment = VerticalAlignment.Center;
        r.Children.Add(Kit.At(t, col: 1));
        Control action = j.State switch
        {
            JobState.Running => _k.Secondary(S.Cancel, null, () => j.Cts?.Cancel(), 36),
            JobState.Waiting => _k.Secondary("", "x", () => { _jobs.Remove(j); JobsChanged(); }, 36, tip: S.RemoveFromQueue),
            JobState.Done when game != null => _k.HStack(8, _k.Secondary(S.OpenPage, null, () => Navigate(PageGame, game), 36), PlayButton(game, 36, 0)),
            _ => _k.Secondary("", "x", () => { _jobs.Remove(j); JobsChanged(); }, 36, tip: S.RemoveFromQueue),
        };
        action.VerticalAlignment = VerticalAlignment.Center;
        r.Children.Add(Kit.At(action, col: 2));
        return r;
    }

    // ------------------------------------------------------------------ pickers and drop

    async Task InstallVpk()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = S.PickVpkTitle,
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(S.VpkFileType) { Patterns = ["*.vpk", "*.zip", .. GameCardImage.FilePatterns] }, FilePickerFileTypes.All],
        });
        foreach (var f in files)
        {
            if (f.TryGetLocalPath() is not { } path)
            {
                continue;
            }

            if (GameCardImage.IsCardImage(path))
            {
                EnqueueVci(path);
            }
            else
            {
                EnqueueVpk(path);
            }
        }
    }

    async Task InstallPkg()
    {
        var pkgs = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = S.PickPkgTitle,
            FileTypeFilter = [new FilePickerFileType(S.PkgFileType) { Patterns = ["*.pkg"] }],
        });
        var pkg = pkgs.FirstOrDefault()?.TryGetLocalPath();
        if (pkg != null)
        {
            await AskLicenseAndQueue(pkg);
        }
    }

    async Task AddFolder()
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = S.PickFolderTitle });
        var dir = dirs.FirstOrDefault()?.TryGetLocalPath();
        if (dir != null)
        {
            await EnqueueFolder(dir);
        }
    }

    /// <summary>Asks for a theme's link and queues its download and install.</summary>
    async Task InstallThemeLink()
    {
        Uri? link = null;
        Window? dlg = null;
        var address = new TextBox { Watermark = "https://", AcceptsReturn = false, CornerRadius = new CornerRadius(12) };
        var error = _k.Wrap("", 12.5, static p => p.Danger).Also(t => t.IsVisible = false);
        void Submit()
        {
            try
            {
                link = ThemeLink.Parse(address.Text);
                dlg?.Close();
            }
            catch (InvalidDataException e)
            {
                error.Text = e.Message;
                error.IsVisible = true;
            }
        }

        var buttons = _k.HStack(8, _k.Secondary(S.Cancel, null, () => dlg?.Close(), 40), _k.Primary(S.Install, null, Submit, 40, 100));
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = _k.VStack(12, _k.Heading(S.ThemeLinkTitle, 18), _k.Wrap(S.ThemeLinkText, 13.5, static p => p.TextSoft), address, error, buttons);
        panel.Margin = new Thickness(24);
        dlg = Dialog(panel, 500);
        await dlg.ShowDialog(this);
        if (link != null)
        {
            EnqueueThemeLink(link);
        }
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        var items = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p != null).Cast<string>().ToList() ?? [];
        var pkg = items.FirstOrDefault(p => p.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase));
        var lic = items.FirstOrDefault(p => p.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".rif", StringComparison.OrdinalIgnoreCase));
        var archives = items.Where(p => File.Exists(p) && (p.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))).ToList();
        // game card images, told by their header
        var cards = items.Where(p => File.Exists(p) && GameCardImage.IsCardImage(p)).ToList();
        foreach (var card in cards)
        {
            EnqueueVci(card);
        }

        if (cards.Count > 0 && archives.Count == 0 && pkg == null)
        {
            return;
        }

        if (archives.Count > 0)
        {
            foreach (var a in archives)
            {
                EnqueueVpk(a);
            }
        }
        else if (pkg != null)
        {
            await QueuePkg(pkg, lic, items.FirstOrDefault(p => Path.GetFileName(p).Equals("act.dat", StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            foreach (var dir in items.Where(Directory.Exists))
            {
                await EnqueueFolder(dir);
            }
        }
    }

    // ------------------------------------------------------------------ the installers

    internal void EnqueueVpk(string archive) => Enqueue(new InstallJob
    {
        Name = Path.GetFileName(archive),
        Work = async (job, ct) =>
        {
            int lastPermille = -1;
            var results = await Task.Run(() => VpkInstaller.Install(archive, Program.Ux0, new VpkInstallOptions
            {
                Log = msg => Dispatcher.UIThread.Post(() => AppendLog(msg)),
                Progress = p =>
                {
                    int permille = (int)(p.Fraction * 1000);
                    if (permille == lastPermille)
                    {
                        return;
                    }

                    lastPermille = permille;
                    Report(job, p);
                },
                // runs on the install thread: show the dialog on the UI thread and wait for the answer
                ConfirmOverwrite = c => Dispatcher.UIThread.InvokeAsync(() => Confirm(c.Kind switch
                {
                    VpkContentKind.Patch => S.ReplacePatch(c.TitleId, c.Version),
                    VpkContentKind.AddCont => S.ReplaceAddOn(c.TitleId),
                    _ => S.ReplaceGame(c.Title, c.TitleId),
                })).GetAwaiter().GetResult(),
            }, ct), ct);
            foreach (var r in results)
            {
                AppendLog(r.Installed ? $"Installed {r.TitleId} \"{r.Content.Title}\" ({r.Content.Kind}) -> {r.InstallPath}"
                                      : $"Skipped {r.TitleId} ({r.Content.Kind}): already installed" + (r.SameVersion ? " (same version, same files)" : ""));
            }

            var installed = results.Where(r => r.Installed).ToList();
            if (installed.Count == 0)
            {
                job.Detail = S.NothingInstalled(job.Name);
                return null;
            }
            var app = installed.FirstOrDefault(r => r.Content.Kind == VpkContentKind.App) ?? installed[0];
            job.Detail = string.Join("  ", installed.Select(r => r.Content.Kind switch
            {
                VpkContentKind.Patch => S.InstalledPatch(r.TitleId, r.Content.Version),
                VpkContentKind.AddCont => S.InstalledAddOn(r.TitleId),
                _ => r.Replaced ? S.Reinstalled(r.Content.Title) : S.Installed(r.Content.Title),
            }));
            foreach (var r in installed.Where(r => r.Content.Kind == VpkContentKind.App))
            {
                WarnIfLicenseMissing(job, r.InstallPath, r.TitleId);
            }

            return app.TitleId;
        },
    });

    /// <summary>A game card image (.vci, .psv): its application goes to ux0:app with the license derived from the card.</summary>
    internal void EnqueueVci(string vci) => Enqueue(new InstallJob
    {
        Name = Path.GetFileName(vci),
        Work = async (job, ct) =>
        {
            var t = await Task.Run(() => VciInstaller.Install(vci, Program.Ux0,
                msg => Dispatcher.UIThread.Post(() => AppendLog(msg)), p => Report(job, p), ct), ct);
            AppendLog($"Installed {t.TitleId} \"{t.Title}\" (game card image) -> {t.Path}");
            job.Detail = S.Installed(t.Title);
            WarnIfLicenseMissing(job, t.Path, t.TitleId);
            return t.TitleId;
        },
    });

    internal void EnqueuePkg(string pkg, string lic) => EnqueuePkg(pkg, () => PkgInstaller.ReadLicense(lic), null);

    /// <summary>A PS Vita package: installed with the licence <paramref name="license"/> reads (on the queue's thread)
    /// and, for a developer package, SceNpDrm's key from <paramref name="developerKey"/>.</summary>
    void EnqueuePkg(string pkg, Func<byte[]> license, Func<byte[]?>? developerKey) => Enqueue(new InstallJob
    {
        Name = Path.GetFileName(pkg),
        Work = async (job, ct) =>
        {
            var t = await Task.Run(() => PkgInstaller.Install(pkg, license(), Program.Ux0,
                msg => Dispatcher.UIThread.Post(() => AppendLog(msg)), p => Report(job, p), ct, developerKey), ct);
            AppendLog($"Installed {t.TitleId} \"{t.Title}\"");
            if (t.Kind == PkgKind.VitaTheme)
            {
                job.Detail = ThemeInstalledText(t.Title, t.Path); // not an application: the Vita System applies it
                return t.TitleId;
            }

            job.Detail = S.Installed(t.Title);
            WarnIfLicenseMissing(job, t.Path, t.TitleId);
            return t.TitleId;
        },
    });

    /// <summary>A PSP or PSone Classic package: no license to ask for, it goes to ux0:pspemu.</summary>
    void EnqueuePspPkg(string pkg, PkgInfo info, string? rif = null, string? act = null) => Enqueue(new InstallJob
    {
        Name = Path.GetFileName(pkg),
        Work = async (job, ct) =>
        {
            var t = await Task.Run(() => PkgInstaller.InstallWithoutLicense(pkg, Program.Ux0,
                new PspInstallOptions { License = rif != null ? File.ReadAllBytes(rif) : null, ActDat = act != null ? File.ReadAllBytes(act) : null },
                msg => Dispatcher.UIThread.Post(() => AppendLog(msg)), p => Report(job, p), ct), ct);
            AppendLog($"Installed {t.TitleId} \"{t.Title}\" ({info.Description}) -> {t.Path}");
            job.Detail = S.InstalledPspEmu(t.Title, info.Kind);
            return t.TitleId;
        },
    });

    /// <summary>A .pkg picked or dropped (with the license dropped next to it, if any): reads what it is, installs a
    /// PSP/PSone package right away (with the user's own .rif and act.dat dropped with it) and asks for the license of a PS Vita one. False when nothing was queued.</summary>
    async Task<bool> QueuePkg(string pkg, string? lic, string? act = null)
    {
        PkgInfo info;
        try
        {
            // a developer package (a community theme made with the SDK's tools) opens with SceNpDrm's key, as by link
            Func<byte[]?> developerKey = DeveloperPackageKey;
            info = await Task.Run(() => PkgInstaller.Inspect(pkg, developerKey));
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            SetStatus(S.PkgUnreadable(e.Message));
            AppendLog(S.PkgUnreadable(e.Message));
            return false;
        }
        if (!info.NeedsLicense)
        {
            SetStatus(S.PkgNoLicense(info));
            AppendLog(S.PkgNoLicense(info));
            EnqueuePspPkg(pkg, info, lic, act); // the user's own license and act.dat, when dropped with the package
            return true;
        }
        if (info.AsksForLicense)
        {
            lic ??= await AskPkgLicense(pkg, info);
            if (lic == null)
            {
                return false;
            }
        }
        else
        {
            AppendLog($"pkg: debug package {info.ContentId}: installed with the licence it carries, none asked");
        }

        EnqueuePkg(pkg, () => PkgInstaller.LicenseFor(info, lic), info.IsDeveloperPackage ? DeveloperPackageKey : null);
        return true;
    }

    internal async Task EnqueueFolder(string dir)
    {
        if (CustomTheme.IsThemeFolder(dir))
        {
            await EnqueueTheme(dir);
            return;
        }

        var entry = GameLibrary.Read(dir);
        if (entry == null)
        {
            SetStatus(S.NotAGameFolder);
            return;
        }
        string dest = VitaSharp.Core.Io.FirmwareLayout.Applications.Host(Program.FsRoot, entry.TitleId);
        if (Path.GetFullPath(dir).TrimEnd('\\', '/').Equals(Path.GetFullPath(dest).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            Refresh();
            return;
        }
        if (Directory.Exists(dest) && !await Confirm(S.ReplaceFolder(entry.TitleId)))
        {
            return;
        }

        Enqueue(new InstallJob
        {
            Name = entry.Title,
            Work = async (job, ct) =>
            {
                job.Detail = S.Copying;
                await Task.Run(() => VitaSharp.Core.Package.AppFolderInstaller.Copy(dir, dest, Path.GetDirectoryName(Path.GetDirectoryName(dest))!, ct), ct);
                job.Detail = S.Added(entry.Title);
                WarnIfLicenseMissing(job, dest, entry.TitleId);
                return entry.TitleId;
            },
        });
    }

    /// <summary>A custom theme's folder (theme.xml, images, sounds): copied to where the Vita System reads it.</summary>
    async Task EnqueueTheme(string dir)
    {
        CustomTheme theme;
        try
        {
            theme = CustomTheme.Read(dir);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            SetStatus(e.Message);
            AppendLog(e.Message);
            return;
        }

        if (Directory.Exists(CustomTheme.Destination(dir, Program.FsRoot)) && !await Confirm(S.ReplaceTheme(theme.Title)))
        {
            return;
        }

        Enqueue(new InstallJob
        {
            Name = theme.Title,
            Work = async (job, ct) =>
            {
                job.Detail = S.Copying;
                await Task.Run(() => CustomTheme.Install(dir, Program.FsRoot, ct), ct);
                job.Detail = ThemeInstalledText(theme.Title, CustomTheme.Destination(dir, Program.FsRoot));
                Warn(job, ThemeImage.InstallWarning(dir));
                return null;
            },
        });
    }

    /// <summary>What the user reads after a theme's installation: apply it, or first start the Vita System again when its
    /// list does not have the theme yet.</summary>
    static string ThemeInstalledText(string title, string folder) =>
        CustomTheme.IsListed(Program.FsRoot, folder) ? S.InstalledTheme(title) : S.InstalledThemeRestart(title);

    /// <summary>A theme's link: downloaded to a temporary folder and installed as a .pkg or a theme's folder is.</summary>
    internal void EnqueueThemeLink(Uri link) => Enqueue(new InstallJob
    {
        Name = ThemeLink.Name(link),
        Work = async (job, ct) =>
        {
            job.Detail = S.ThemeLinkDownloading;
            string? warning = null;
            string folder = "";
            bool kept = false;
            var questions = new ThemeLinkQuestions
            {
                License = (_, info) => Dispatcher.UIThread.InvokeAsync(() => AskPkgLicense(info.ContentId + ".pkg", info)),
                Replace = title => Dispatcher.UIThread.InvokeAsync(() => Confirm(S.ReplaceTheme(title))),
                // the same version is installed: asked before anything is downloaded
                AlreadyInstalled = async title =>
                {
                    bool again = await Dispatcher.UIThread.InvokeAsync(() => Confirm(S.ThemeLinkAlreadyInstalled(title)));
                    kept = !again;
                    return again;
                },
                Warn = text => warning = text,
                Installed = path => folder = path,
            };
            using HttpClient http = ThemeLink.CreateClient();
            string installed = await Task.Run(() => ThemeLink.InstallAsync(http, link, Program.FsRoot, questions,
                msg => Dispatcher.UIThread.Post(() => AppendLog(msg)), p => Report(job, p), ct), ct);
            job.Detail = kept ? S.ThemeLinkKept(installed) : ThemeInstalledText(installed, folder);
            Warn(job, warning);
            return null;
        },
    });

    /// <summary>An application just installed that is encrypted and has no license: the warning goes to the job and
    /// the log at once (the installation stays; the library marks the game until its license is installed).</summary>
    void WarnIfLicenseMissing(InstallJob job, string appDir, string titleId) =>
        Warn(job, VitaSharp.Core.Package.TitleLicense.InstallWarning(Program.FsRoot, appDir, titleId));

    /// <summary>A warning about what was just installed, null for none: next to the job's result, in the log and in the
    /// status line.</summary>
    void Warn(InstallJob job, string? warning)
    {
        if (warning == null)
        {
            return;
        }

        job.Detail = $"{job.Detail}  {warning}";
        AppendLog(warning);
        SetStatus(warning);
    }

    Task<string?> AskPkgLicense(string pkg, PkgInfo? info = null) => PkgLicenseDialog.Ask(this, _k, pkg, info, LicenseDialogForTests);

    /// <summary>ui-render's install check: called when the license dialog opens with the dialog, its zRIF field and
    /// the "Instalar" action.</summary>
    internal Action<Window, TextBox, Action>? LicenseDialogForTests;

    /// <summary>The "Escolher pkg" flow after the file picker: asks for the license and queues the install; false when
    /// the dialog was cancelled.</summary>
    internal Task<bool> AskLicenseAndQueue(string pkg) => QueuePkg(pkg, null);

    /// <summary>Where the key of a developer package (a community theme made with the SDK's tools) comes from: the
    /// installed firmware's SceNpDrm, as for "Theme by link"; tests give their own.</summary>
    internal Func<byte[]?> DeveloperPackageKey { get; set; } = PkgDeveloperKey.FromFirmware(Program.FsRoot);

    internal IReadOnlyList<InstallJob> JobsForTests => _jobs;

    async Task Uninstall(GameEntry g)
    {
        if (!await Confirm(S.ConfirmUninstall(g.Title, g.TitleId), S.Uninstall, danger: true))
        {
            return;
        }

        // the library comes back where it was, with the focus on the game that followed this one
        string? next = ListPosition.NextAfterRemoval(VisibleGames().Select(game => game.TitleId).ToList(), [g.TitleId]);
        try
        {
            await Task.Run(() => Directory.Delete(g.Path, true));
            Kit.ForgetImages(g.Path);
            SetStatus(S.Uninstalled(g.Title));
        }
        catch (Exception e)
        {
            SetStatus(S.UninstallFailed(e.Message));
        }
        if (_page == PageGame)
        {
            KeepLibraryReturn(PageGame, PageLibrary, null);
            _page = PageLibrary;
            _keptFocus = next;
        }
        else if (_page == PageLibrary)
        {
            KeepListPosition(next);
        }

        Refresh();
    }
}
