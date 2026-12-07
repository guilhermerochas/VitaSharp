using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// The Vulkan device a game renders with (Core/Gpu/GpuDeviceChoice.cs): the automatic order (dedicated, integrated, the
/// rest; Vulkan 1.3 first within a kind; the first one on a tie; never below Vulkan 1.1), a request by index or by
/// name (exact, else a part of it), VITASHARP_GPU_DEVICE winning over the launcher's "GPU" option (--gpu=), a device no
/// longer there falling back to the next source, the log/F8 lines, and the launcher's option saved globally and per
/// game and passed as --gpu=. Synthetic device lists: no GPU needed.
/// </summary>
public sealed class GpuDeviceChoiceTests
{
    private const string Game = "PCSB00001";
    private const uint Vulkan10 = 1u << 22;
    private const uint Vulkan12 = (1u << 22) | (2u << 12);

    /// <summary>A laptop with a hybrid GPU setup: the integrated GPU enumerated first, as some loaders do.</summary>
    private static readonly GpuDeviceSummary[] s_laptop =
    [
        new("Intel(R) Iris(R) Xe Graphics", GpuDeviceKind.Integrated, GpuDeviceSummary.Vulkan13),
        new("NVIDIA GeForce GTX 1650", GpuDeviceKind.Discrete, GpuDeviceSummary.Vulkan13),
        new("llvmpipe (LLVM 17.0.6, 256 bits)", GpuDeviceKind.Cpu, GpuDeviceSummary.Vulkan13),
    ];

    [Fact]
    public void Automatic_prefers_the_dedicated_gpu_then_the_integrated_one_then_the_rest()
    {
        Assert.Equal(1, GpuDeviceChoice.AutomaticIndex(s_laptop));
        Assert.Equal(1, GpuDeviceChoice.AutomaticIndex([s_laptop[2], s_laptop[0]]));
        Assert.Equal(0, GpuDeviceChoice.AutomaticIndex([s_laptop[2]]));
        GpuDeviceSelection selection = GpuDeviceChoice.Select(s_laptop, null, null);
        Assert.Equal(1, selection.Index);
        Assert.Equal(GpuDeviceSource.Automatic, selection.Source);
        Assert.Empty(selection.NotFound);
        GpuDeviceSelection blank = GpuDeviceChoice.Select(s_laptop, "", "  ");
        Assert.Equal((1, GpuDeviceSource.Automatic), (blank.Index, blank.Source));
        Assert.Empty(blank.NotFound);
    }

    [Fact]
    public void Automatic_prefers_vulkan_1_3_within_a_kind_takes_the_first_on_a_tie_and_skips_devices_below_1_1()
    {
        GpuDeviceSummary old = new("Old discrete", GpuDeviceKind.Discrete, Vulkan12);
        GpuDeviceSummary newer = new("New discrete", GpuDeviceKind.Discrete, GpuDeviceSummary.Vulkan13);
        Assert.Equal(1, GpuDeviceChoice.AutomaticIndex([old, newer]));
        Assert.Equal(0, GpuDeviceChoice.AutomaticIndex([newer, newer with { Name = "Twin" }]));
        GpuDeviceSummary tooOld = new("Vulkan 1.0 discrete", GpuDeviceKind.Discrete, Vulkan10);
        Assert.False(tooOld.Usable);
        Assert.Equal(1, GpuDeviceChoice.AutomaticIndex([tooOld, s_laptop[0]]));
        Assert.Equal(-1, GpuDeviceChoice.AutomaticIndex([tooOld]));
        Assert.Equal(-1, GpuDeviceChoice.Select([], null, "anything").Index);
    }

    [Fact]
    public void A_request_picks_by_index_exact_name_or_name_part()
    {
        Assert.Equal(0, GpuDeviceChoice.Match(s_laptop, "0"));
        Assert.Equal(2, GpuDeviceChoice.Match(s_laptop, " 2 "));
        Assert.Equal(-1, GpuDeviceChoice.Match(s_laptop, "3"));
        Assert.Equal(0, GpuDeviceChoice.Match(s_laptop, "intel(r) iris(r) xe graphics"));
        Assert.Equal(1, GpuDeviceChoice.Match(s_laptop, "GeForce"));
        Assert.Equal(-1, GpuDeviceChoice.Match(s_laptop, ""));

        // an exact name wins over a longer name that contains it; among partial matches the automatic order decides
        GpuDeviceSummary[] similar = [new("GPU X Pro", GpuDeviceKind.Discrete, GpuDeviceSummary.Vulkan13), new("GPU X", GpuDeviceKind.Integrated, GpuDeviceSummary.Vulkan13)];
        Assert.Equal(1, GpuDeviceChoice.Match(similar, "GPU X"));
        Assert.Equal(0, GpuDeviceChoice.Match(similar, "gpu"));

        // a device below Vulkan 1.1 is never picked, by index or by name
        GpuDeviceSummary[] withOld = [new("Old one", GpuDeviceKind.Discrete, Vulkan10), s_laptop[0]];
        Assert.Equal(-1, GpuDeviceChoice.Match(withOld, "0"));
        Assert.Equal(-1, GpuDeviceChoice.Match(withOld, "Old one"));
    }

    [Fact]
    public void The_option_picks_the_device_and_the_environment_variable_wins_over_it()
    {
        GpuDeviceSelection option = GpuDeviceChoice.Select(s_laptop, null, "Intel(R) Iris(R) Xe Graphics");
        Assert.Equal((0, GpuDeviceSource.Option), (option.Index, option.Source));

        GpuDeviceSelection environment = GpuDeviceChoice.Select(s_laptop, "llvmpipe", "Intel(R) Iris(R) Xe Graphics");
        Assert.Equal((2, GpuDeviceSource.EnvironmentVariable), (environment.Index, environment.Source));
        Assert.Empty(environment.NotFound);
    }

    [Fact]
    public void A_device_no_longer_there_falls_back_to_the_next_source_and_says_so()
    {
        GpuDeviceSelection gone = GpuDeviceChoice.Select(s_laptop, null, "AMD Radeon RX 580");
        Assert.Equal((1, GpuDeviceSource.Automatic), (gone.Index, gone.Source));
        Assert.Equal(["--gpu=AMD Radeon RX 580"], gone.NotFound);

        // a variable that matches nothing leaves the decision to the option, then to the automatic order
        GpuDeviceSelection toOption = GpuDeviceChoice.Select(s_laptop, "Radeon", "Iris");
        Assert.Equal((0, GpuDeviceSource.Option), (toOption.Index, toOption.Source));
        Assert.Equal([$"{EnvVars.GpuDevice}=Radeon"], toOption.NotFound);
        GpuDeviceSelection toAutomatic = GpuDeviceChoice.Select(s_laptop, "Radeon", "9");
        Assert.Equal((1, GpuDeviceSource.Automatic), (toAutomatic.Index, toAutomatic.Source));
        Assert.Equal(2, toAutomatic.NotFound.Count);
    }

    [Fact]
    public void The_log_and_f8_lines_name_the_device_how_it_was_chosen_and_every_device()
    {
        string automatic = GpuDeviceChoice.DescribeChoice(s_laptop, GpuDeviceChoice.Select(s_laptop, null, "Gone GPU"));
        Assert.Equal("GPU choice: automatic: #1 NVIDIA GeForce GTX 1650; not found, fell back: --gpu=Gone GPU", automatic);
        Assert.Equal("GPU choice: option (--gpu=): #0 Intel(R) Iris(R) Xe Graphics",
            GpuDeviceChoice.DescribeChoice(s_laptop, GpuDeviceChoice.Select(s_laptop, null, "Iris")));
        Assert.Equal($"GPU choice: {EnvVars.GpuDevice}: #2 llvmpipe (LLVM 17.0.6, 256 bits)",
            GpuDeviceChoice.DescribeChoice(s_laptop, GpuDeviceChoice.Select(s_laptop, "2", "Iris")));
        Assert.Equal("GPU choice: automatic: no usable device", GpuDeviceChoice.DescribeChoice([], GpuDeviceChoice.Select([], null, null)));

        Assert.Equal("GPU devices: #0 Intel(R) Iris(R) Xe Graphics (integrated, Vulkan 1.3), #1 NVIDIA GeForce GTX 1650 (discrete, Vulkan 1.3, in use), "
            + "#2 llvmpipe (LLVM 17.0.6, 256 bits) (cpu, Vulkan 1.3)", GpuDeviceChoice.DescribeDevices(s_laptop, 1));
        Assert.Equal("GPU devices: #0 Old (discrete, Vulkan 1.0, below Vulkan 1.1: not usable)",
            GpuDeviceChoice.DescribeDevices([new("Old", GpuDeviceKind.Discrete, Vulkan10)], -1));
        Assert.Equal("GPU devices: none", GpuDeviceChoice.DescribeDevices([], -1));
    }

    private static string? GpuOption(LauncherSettings settings, string? titleId) =>
        settings.RunOptions(titleId).SingleOrDefault(o => o.StartsWith(GpuDeviceChoice.Option + "=", StringComparison.Ordinal));

    [Fact]
    public void Launcher_automatic_by_default_passes_no_option()
    {
        Assert.Null(GpuOption(new LauncherSettings(), Game));
        Assert.Equal("", new LauncherSettings().EffectiveGpuDevice(Game));
        Assert.True(new GameOptions().IsDefault);
        Assert.False(new GameOptions { GpuDevice = "" }.IsDefault);
    }

    [Fact]
    public void Launcher_the_global_choice_and_a_games_own_choice_reach_the_game_as_the_gpu_option()
    {
        var settings = new LauncherSettings { GpuDevice = "NVIDIA GeForce GTX 1650" };
        Assert.Equal("--gpu=NVIDIA GeForce GTX 1650", GpuOption(settings, Game));
        Assert.Equal("--gpu=NVIDIA GeForce GTX 1650", GpuOption(settings, null));

        settings.Games[Game] = new GameOptions { GpuDevice = "Intel(R) Iris(R) Xe Graphics" };
        Assert.Equal("--gpu=Intel(R) Iris(R) Xe Graphics", GpuOption(settings, Game));
        Assert.Equal("--gpu=NVIDIA GeForce GTX 1650", GpuOption(settings, "PCSB00002"));

        // the game's own "Automatico" wins over a global device: no option, the automatic order
        settings.Games[Game].GpuDevice = "";
        Assert.Null(GpuOption(settings, Game));
    }

    [Fact]
    public void Launcher_the_choices_survive_saving_and_loading()
    {
        var settings = new LauncherSettings { GpuDevice = "NVIDIA GeForce GTX 1650" };
        settings.Games[Game] = new GameOptions { GpuDevice = "Intel(R) Iris(R) Xe Graphics" };
        settings.Games["PCSB00002"] = new GameOptions { GpuDevice = "" };
        settings.Games["PCSB00003"] = new GameOptions { FrameRate = "30" };
        string json = System.Text.Json.JsonSerializer.Serialize(settings, LauncherJson.Default.LauncherSettings);

        LauncherSettings loaded = LauncherSettings.FromJson(json)!;
        Assert.Equal("NVIDIA GeForce GTX 1650", loaded.GpuDevice);
        Assert.Equal("Intel(R) Iris(R) Xe Graphics", loaded.Games[Game].GpuDevice);
        Assert.Equal("", loaded.Games["PCSB00002"].GpuDevice);
        Assert.Null(loaded.Games["PCSB00003"].GpuDevice);
        Assert.Equal("--gpu=NVIDIA GeForce GTX 1650", GpuOption(loaded, "PCSB00003"));

        // a file from before the option: automatic everywhere
        LauncherSettings old = LauncherSettings.FromJson("{ \"CheckUpdates\": false, \"Games\": { \"PCSB00001\": { \"FrameRate\": \"60\" } } }")!;
        Assert.Equal("", old.GpuDevice);
        Assert.Null(old.Games[Game].GpuDevice);
        Assert.Null(GpuOption(old, Game));
    }

    [Fact]
    public void Launcher_the_dropdowns_list_automatic_each_usable_device_and_a_missing_saved_one()
    {
        GpuDeviceSummary[] devices = [.. s_laptop, new("Old one", GpuDeviceKind.Discrete, Vulkan10)];
        (string Value, string Label)[] global = LauncherSettings.GpuDeviceChoices(devices, "");
        Assert.Equal(["", "Intel(R) Iris(R) Xe Graphics", "NVIDIA GeForce GTX 1650", "llvmpipe (LLVM 17.0.6, 256 bits)"], global.Select(c => c.Value));
        Assert.All(global.Skip(1), c => Assert.StartsWith(c.Value + " (", c.Label, StringComparison.Ordinal));

        // the saved device is gone: it stays in the list (marked), the game starts with the automatic choice
        (string Value, string Label)[] missing = LauncherSettings.GpuDeviceChoices(s_laptop, "AMD Radeon RX 580");
        Assert.Equal("AMD Radeon RX 580", missing[^1].Value);
        Assert.Contains("AMD Radeon RX 580", missing[^1].Label, StringComparison.Ordinal);

        // per game: "Default (the global one)" first, then automatic and the devices
        (string? Value, string Label)[] perGame = GameOptions.GpuDevicesWithDefault(s_laptop, "NVIDIA GeForce GTX 1650", null);
        Assert.Null(perGame[0].Value);
        Assert.Contains("NVIDIA GeForce GTX 1650", perGame[0].Label, StringComparison.Ordinal);
        Assert.Equal("", perGame[1].Value);
        Assert.Equal(5, perGame.Length);
    }
}
