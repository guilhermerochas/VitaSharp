using VitaSharp.Core.Gpu;
using VitaSharp.Core.Localization;
using VitaSharp.Mobile.Core.Storage;

namespace VitaSharp.Mobile.Core.Gpu;

/// <summary>One row of the "Driver da GPU" list: the system driver (<see cref="Id"/> "") or an installed package.</summary>
public sealed record GpuDriverOption(string Id, string Title, string Detail, bool Selected, bool Removable);

/// <summary>
/// The model behind the "Driver da GPU" screen (docs/android/mockups/driver-gpu.html; platform-neutral, so it is
/// unit-tested on the desktop): list the system driver and the installed custom driver packages, pick one, install a
/// package the user chose with the Storage Access Framework, remove one, and the libadrenotools options. The choice is
/// stored in &lt;data&gt;/gpu_driver.json and read by AdrenoToolsDriverLoader.Create (src/VitaSharp.Android) before
/// the renderer starts; the packages live in internal storage (&lt;internal&gt;/gpu_drivers, DataLayout), where the
/// linker may load them.
/// <para>
/// A process can load one Vulkan driver safely, so a change only applies to the next emulation session:
/// <see cref="Select"/> returns true when the choice changed, and <see cref="RestartNeeded"/> tells whether the running
/// game (<see cref="GameProcessMarker"/>) loaded another configuration and must be restarted to use the new one.
/// </para>
/// </summary>
public sealed class GpuDriverScreen
{
    private readonly string _settingsPath;

    public CustomDriverStore Store { get; }
    public GpuDriverSettings Settings { get; }

    /// <summary>True on Qualcomm GPUs (stock or Turnip, <see cref="GpuQuirk.CustomDriverCapable"/>): only there does
    /// the screen offer custom drivers; elsewhere it shows the system driver and the GPU information only.</summary>
    public bool CustomDriversSupported { get; }

    public GpuDriverScreen(DataLayout data, GpuCapabilities? caps)
    {
        _settingsPath = data.GpuDriverSettingsFile;
        Store = new CustomDriverStore(data.GpuDrivers);
        Settings = GpuDriverSettings.Load(_settingsPath);
        // before the first renderer start there are no capabilities yet: offer the list, the loader checks again
        CustomDriversSupported = caps == null || caps.Has(GpuQuirk.CustomDriverCapable);
    }

    public IReadOnlyList<GpuDriverOption> Options()
    {
        IReadOnlyList<InstalledGpuDriver> installed = Store.List();
        bool systemSelected = Settings.Driver.Length == 0 || installed.All(d => d.Id != Settings.Driver);
        var list = new List<GpuDriverOption> { new("", Loc.Get("MSystemDriver"),
            // libadrenotools only opens it on Adreno GPUs; elsewhere the system's Vulkan loader does
            CustomDriversSupported ? Loc.Get("MSystemDriverAdreno") : Loc.Get("MSystemDriverDetail"), systemSelected, false) };
        foreach (InstalledGpuDriver installedGpuDriver in installed)
        {
            list.Add(new(installedGpuDriver.Id, installedGpuDriver.Meta.Name, Detail(installedGpuDriver.Meta), !systemSelected && installedGpuDriver.Id == Settings.Driver, true));
        }

        return list;
    }

    private static string Detail(CustomDriverMeta customDriverMeta)
    {
        var parts = new List<string>();
        if (customDriverMeta.Vendor.Length > 0)
        {
            parts.Add(customDriverMeta.Vendor);
        }

        if (customDriverMeta.DriverVersion.Length > 0)
        {
            parts.Add(customDriverMeta.DriverVersion);
        }

        parts.Add(customDriverMeta.LibraryName);
        if (customDriverMeta.MinApi > 0)
        {
            parts.Add($"API {customDriverMeta.MinApi}+");
        }

        return string.Join(" \u00B7 ", parts);
    }

    /// <summary>Selects a driver ("" = the system driver). True when the choice changed (applies on the next start).</summary>
    public bool Select(string id)
    {
        if (id.Length > 0 && Store.Find(id) == null)
        {
            throw new ArgumentException($"GPU driver '{id}' is not installed", nameof(id));
        }

        if (id == Settings.Driver)
        {
            return false;
        }

        Settings.Driver = id;
        Settings.Save(_settingsPath);
        return true;
    }

    /// <summary>
    /// Installs a driver package from the stream of the file the user picked (ContentResolver.OpenInputStream of the
    /// ACTION_OPEN_DOCUMENT result). The zip is copied next to the store first because the package reader needs a
    /// seekable file. Throws InvalidDataException with the reason (shown in the UI) when the package is not usable.
    /// </summary>
    public InstalledGpuDriver Install(Stream package, int deviceApiLevel)
    {
        Directory.CreateDirectory(Store.Root);
        string tmp = Path.Combine(Store.Root, ".download.zip");
        try
        {
            using (FileStream f = File.Create(tmp))
            {
                package.CopyTo(f);
            }

            return Store.Install(tmp, deviceApiLevel);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>Removes an installed package; removing the selected one goes back to the system driver.</summary>
    public bool Remove(string id)
    {
        if (!Store.Remove(id))
        {
            return false;
        }

        if (Settings.Driver == id)
        {
            Settings.Driver = "";
            Settings.Save(_settingsPath);
        }
        return true;
    }

    /// <summary>The three switches of the screen ("Habilitar texturas BCn", "Modo turbo da GPU", "Redirecionar
    /// arquivos do driver"); null leaves a value unchanged.</summary>
    public void SetOptions(bool? patchBcn = null, bool? turbo = null, bool? fileRedirect = null)
    {
        if (patchBcn is { } b)
        {
            Settings.PatchBcn = b;
        }

        if (turbo is { } t)
        {
            Settings.Turbo = t;
        }

        if (fileRedirect is { } r)
        {
            Settings.FileRedirect = r;
        }

        Settings.Save(_settingsPath);
    }

    /// <summary>
    /// The GPU configuration a game process loads (driver id plus the libadrenotools options), recorded in its
    /// <see cref="GameProcessMarker"/>. A driver that is no longer installed counts as the system driver, as
    /// AdrenoToolsDriverLoader falls back to it.
    /// </summary>
    public static string ConfigOf(GpuDriverSettings gpuDriverSettings, CustomDriverStore store)
    {
        string driver = gpuDriverSettings.Driver.Length > 0 && store.Find(gpuDriverSettings.Driver) != null ? gpuDriverSettings.Driver : "";
        return $"{driver}|bcn={(gpuDriverSettings.PatchBcn ? 1 : 0)}|turbo={(gpuDriverSettings.Turbo ? 1 : 0)}|redirect={(gpuDriverSettings.FileRedirect ? 1 : 0)}";
    }

    public string Config => ConfigOf(Settings, Store);

    /// <summary>True when <paramref name="running"/> loaded a configuration other than the current one: the change only
    /// takes effect when that game restarts.</summary>
    public bool RestartNeeded(GameProcessInfo? running) => running is { Leaving: false } && running.GpuConfig != Config;
}

/// <summary>A labelled value, feature or quirk line of the "Informacoes da GPU" view.</summary>
public sealed record GpuInfoRow(string Label, string Value);
public sealed record GpuFeatureChip(string Name, bool Present, string? Note = null);
public sealed record GpuQuirkLine(GpuQuirk Quirk, string Description, bool Workaround);

/// <summary>
/// The "Informacoes da GPU" view (docs/android/mockups/gpu-info.html): what <see cref="GpuCapabilities"/> found at
/// device creation, in Portuguese. The share button sends <see cref="GpuCapabilities.Describe"/> (the same block the
/// startup log and info.txt carry), so bug reports stay in the format docs/notes/mobile-gpu.md uses.
/// </summary>
public static class GpuInfoView
{
    public static IReadOnlyList<GpuInfoRow> Rows(GpuCapabilities caps, string? customDriver = null)
    {
        GpuDeviceInfo gpuDeviceInfo = caps.Device;
        string driver = customDriver ?? $"{DriverName(caps.Driver)} {GpuCapabilities.FormatDriverVersion(caps.Vendor, caps.Driver, caps.DriverVersion)}";
        var arch = new List<string>();
        if (caps.Has(GpuQuirk.TileBased))
        {
            arch.Add("tile-based");
        }

        if (gpuDeviceInfo.UnifiedMemory)
        {
            arch.Add(Loc.Get("MUnifiedMemory"));
        }

        return
        [
            new("GPU", gpuDeviceInfo.DeviceName),
            new("Driver", driver),
            new("Vulkan", $"{gpuDeviceInfo.ApiVersion >> 22}.{(gpuDeviceInfo.ApiVersion >> 12) & 0x3FF}.{gpuDeviceInfo.ApiVersion & 0xFFF}"),
            new(Loc.Get("MArchitecture"), arch.Count > 0 ? string.Join(" \u00B7 ", arch) : Loc.Get("MImmediate")),
            new(Loc.Get("MMemoryBudget"), caps.Has(GpuFeature.MemoryBudget) ? "VK_EXT_memory_budget" : Loc.Format("MOfTheHeap", caps.FallbackBudgetFraction)),
        ];
    }

    private static string DriverName(GpuDriver gpuDriver) => gpuDriver switch
    {
        GpuDriver.QualcommProprietary => Loc.Get("MQualcommProprietary"),
        GpuDriver.Turnip => "Mesa Turnip",
        GpuDriver.ArmProprietary => Loc.Get("MArmProprietary"),
        GpuDriver.Panvk => "Mesa PanVK",
        GpuDriver.ImaginationProprietary => Loc.Get("MImaginationProprietary"),
        GpuDriver.SamsungProprietary => Loc.Get("MSamsungProprietary"),
        _ => gpuDriver.ToString(),
    };

    /// <summary>The features the renderer uses (the "Recursos" chips). <paramref name="bcnPatched"/>: BCn sampled
    /// through libadrenotools' BCeNabler although the driver does not report it.</summary>
    public static IReadOnlyList<GpuFeatureChip> Features(GpuCapabilities caps, bool bcnPatched = false) =>
    [
        bcnPatched && !caps.Has(GpuFeature.TextureCompressionBC) ? new("BCn", true, "via BCeNabler") : new("BCn", caps.Has(GpuFeature.TextureCompressionBC)),
        new("sampleRateShading", caps.Has(GpuFeature.SampleRateShading)),
        new("MSAA 2x/4x", caps.MsaaSamples(2) != 0 && caps.MsaaSamples(4) != 0),
        new("depthClamp", caps.Has(GpuFeature.DepthClamp)),
        new("timestamps", caps.Has(GpuFeature.Timestamps)),
        new("rasterization order", caps.Has(GpuFeature.RasterizationOrderColor)),
        new("wideLines", caps.Has(GpuFeature.WideLines)),
    ];

    /// <summary>The active quirks: real workarounds first ("Contornos ativos"), then the ones that change nothing
    /// ("Observados, sem contorno").</summary>
    public static IReadOnlyList<GpuQuirkLine> Quirks(GpuCapabilities caps) =>
        Enum.GetValues<GpuQuirk>().Where(q => q != GpuQuirk.None && caps.Has(q))
            .Select(q => new GpuQuirkLine(q, Describe(q), IsWorkaround(q)))
            .OrderBy(l => l.Workaround ? 0 : 1).ToArray();

    private static bool IsWorkaround(GpuQuirk gpuQuirk) => gpuQuirk is GpuQuirk.TileBased or GpuQuirk.DynamicIndexLowering or GpuQuirk.StaticExtendedDynamicState
        or GpuQuirk.StaticDepthBiasEnable or GpuQuirk.PipelineCachePerDriverBuild or GpuQuirk.Msaa2xAs4x or GpuQuirk.ConservativeMemoryBudget;

    private static string Describe(GpuQuirk gpuQuirk) => gpuQuirk switch
    {
        GpuQuirk.TileBased => Loc.Get("MQuirkTileBased"),
        GpuQuirk.DynamicIndexLowering => Loc.Get("MQuirkDynamicIndex"),
        GpuQuirk.StaticExtendedDynamicState => Loc.Get("MQuirkStaticEds"),
        GpuQuirk.StaticDepthBiasEnable => Loc.Get("MQuirkDepthBias"),
        GpuQuirk.PipelineCachePerDriverBuild => Loc.Get("MQuirkPipelineCache"),
        GpuQuirk.Msaa2xAs4x => Loc.Get("MQuirkMsaa2x"),
        GpuQuirk.ConservativeMemoryBudget => Loc.Get("MQuirkBudget"),
        GpuQuirk.DynamicRenderingSuspect => Loc.Get("MQuirkRecorded"),
        GpuQuirk.TurnipDriver => Loc.Get("MQuirkTurnip"),
        GpuQuirk.CustomDriverCapable => Loc.Get("MQuirkCustomDriver"),
        GpuQuirk.AvoidPushDescriptors => Loc.Get("MQuirkPushDescriptors"),
        GpuQuirk.AvoidClearAttachments => Loc.Get("MQuirkClearAttachments"),
        _ => gpuQuirk.ToString(),
    };
}
