using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;

namespace VitaSharp.Tests;

/// <summary>
/// The Vita keeps the time zone as an id of its own list (/CONFIG/DATE/time_zone, a standard offset) and summer time
/// as a separate flag (/CONFIG/DATE/summer_time, one hour more); a fresh system takes both from the host. Summer time
/// is the host's offset now past its standard offset, and where the platform gives its own clock
/// (<see cref="SystemTimeZone.Platform"/>: Android's java.util.TimeZone) both come from it, not from the .NET runtime's
/// copy of the zone rules: on a phone whose runtime still had the rules of before 2019 São Paulo was in summer time
/// in November and the Vita clock showed an hour more than the phone (03:26 against 02:26).
/// </summary>
[Collection("guest")]
public sealed class SystemTimeZoneSummerTimeTests : IDisposable
{
    private const int SaoPaulo = 22, NewYork = 12;

    public void Dispose() => SystemTimeZone.Platform = null;

    [Fact]
    public void AZoneWithoutSummerTimeHasNone()
    {
        Assert.Equal(SaoPaulo, SystemTimeZone.FromZone("America/Sao_Paulo", -180));
        Assert.Equal(0, SystemTimeZone.SummerTime(-180, -180));
    }

    [Fact]
    public void AZoneInSummerTimeHasIt()
    {
        Assert.Equal(NewYork, SystemTimeZone.FromZone("America/New_York", -300));
        Assert.Equal(1, SystemTimeZone.SummerTime(-240, -300)); // July
        Assert.Equal(0, SystemTimeZone.SummerTime(-300, -300)); // January
    }

    [Fact]
    public void ThePlatformsClockDecidesForAZoneWithoutSummerTime()
    {
        // São Paulo today: UTC-3 all year
        SystemTimeZone.Platform = ("America/Sao_Paulo", _ => -180);

        Assert.Equal(SaoPaulo, SystemTimeZone.Host);
        Assert.Equal(0, SystemTimeZone.HostSummerTime);
        Assert.Equal(-180, AppUtil.SystemParamInt(6));
        Assert.Equal(0, AppUtil.SystemParamInt(7));
    }

    [Fact]
    public void ThePlatformsClockDecidesForAZoneInSummerTime()
    {
        // New York now in summer time (UTC-4), UTC-5 half a year before and after
        DateTime now = DateTime.UtcNow;
        SystemTimeZone.Platform = ("America/New_York", utc => Math.Abs((utc - now).TotalDays) < 30 ? -240 : -300);

        Assert.Equal(NewYork, SystemTimeZone.Host);
        Assert.Equal(1, SystemTimeZone.HostSummerTime);
        Assert.Equal(-300, AppUtil.SystemParamInt(6));
        Assert.Equal(1, AppUtil.SystemParamInt(7));
    }

    // ---- automatic summer time (/CONFIG/DATE/auto_summer_time = 1, the template's default): the shell's SceRtcUtil
    // decides summer time from the firmware's table of 2016 and writes /CONFIG/DATE/summer_time; the emulated unit
    // follows the host's current rules for the registry's zone instead

    private const int London = 29;

    private static readonly DateTime s_july = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_january = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>New York's rules: UTC-4 from March to October, UTC-5 the rest of the year (enough for the test dates).</summary>
    private static int NewYorkOffset(DateTime utc) => utc.Month is >= 4 and <= 10 ? -240 : -300;

    /// <summary>A registry with the /CONFIG/DATE keys of the FW 3.74 template (auto_summer_time 1, summer_time 0).</summary>
    private static (Registry Registry, string Root) DateRegistry()
    {
        string root = Path.Combine(Path.GetTempPath(), "vs-summer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Registry registry = Registry.Open(root);
        registry.Define(SystemTimeZone.TimeZoneKey, Registry.KeyType.Int, 4, def: BitConverter.GetBytes(NewYork));
        registry.Define(SystemTimeZone.AutoSummerTimeKey, Registry.KeyType.Int, 4, def: BitConverter.GetBytes(1));
        registry.Define(SystemTimeZone.SummerTimeKey, Registry.KeyType.Int, 4);
        return (registry, root);
    }

    private static int Read(Registry registry, string path)
    {
        Assert.True(registry.TryGetInt(path, out int value));
        return value;
    }

    [Fact]
    public void AutomaticSummerTimeFollowsTheHostsRulesNotTheFirmwaresTable()
    {
        // the phone in São Paulo; the shell, by the firmware's rules of 2016, writes summer time 1 in November
        SystemTimeZone.Platform = ("America/Sao_Paulo", _ => -180);
        (Registry registry, string root) = DateRegistry();
        try
        {
            Assert.True(registry.SetInt("/CONFIG/DATE/", "time_zone", SaoPaulo));
            Assert.True(registry.SetInt("/CONFIG/DATE/", "summer_time", 1));

            Assert.Equal(0, Read(registry, SystemTimeZone.SummerTimeKey));
            Assert.True(registry.TryGetWrittenInt(SystemTimeZone.SummerTimeKey, out int stored));
            Assert.Equal(0, stored);
            Assert.Equal(0, AppUtil.SystemParamInt(7, registry));
            Assert.Equal(-180, AppUtil.SystemParamInt(6, registry));
            Assert.Contains("summer time 0 (automatic", SystemTimeZone.ClockLine(registry));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ManualSummerTimeKeepsTheUsersChoice()
    {
        SystemTimeZone.Platform = ("America/Sao_Paulo", _ => -180);
        (Registry registry, string root) = DateRegistry();
        try
        {
            Assert.True(registry.SetInt("/CONFIG/DATE/", "time_zone", SaoPaulo));
            Assert.True(registry.SetInt("/CONFIG/DATE/", "auto_summer_time", 0));
            Assert.True(registry.SetInt("/CONFIG/DATE/", "summer_time", 1));

            Assert.Equal(1, Read(registry, SystemTimeZone.SummerTimeKey));
            Assert.Equal(1, AppUtil.SystemParamInt(7, registry));
            Assert.Null(SystemTimeZone.AutomaticSummerTime(registry, s_july));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void TheHostsZoneInSummerAndInWinter()
    {
        SystemTimeZone.Platform = ("America/New_York", NewYorkOffset);

        Assert.Equal(1, SystemTimeZone.SummerTimeAt(NewYork, s_july));
        Assert.Equal(0, SystemTimeZone.SummerTimeAt(NewYork, s_january));

        (Registry registry, string root) = DateRegistry();
        try
        {
            Assert.True(registry.SetInt("/CONFIG/DATE/", "time_zone", NewYork));
            Assert.Equal(1, SystemTimeZone.AutomaticSummerTime(registry, s_july));
            Assert.Equal(0, SystemTimeZone.AutomaticSummerTime(registry, s_january));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void UtcHasNoSummerTime()
    {
        SystemTimeZone.Platform = ("Etc/UTC", _ => 0);
        int zone = SystemTimeZone.Host;

        Assert.Equal(0, SystemTimeZone.OffsetMinutes(zone));
        Assert.Equal(0, SystemTimeZone.SummerTimeAt(zone, s_july));
        Assert.Equal(0, SystemTimeZone.SummerTimeAt(zone, s_january));
    }

    [Fact]
    public void AZoneOtherThanTheHostsFollowsTheHostsRulesForItsCity()
    {
        // the host in São Paulo, the Vita set to London in the system settings
        SystemTimeZone.Platform = ("America/Sao_Paulo", _ => -180);
        (Registry registry, string root) = DateRegistry();
        try
        {
            Assert.True(registry.SetInt("/CONFIG/DATE/", "time_zone", London));

            Assert.Equal(1, SystemTimeZone.AutomaticSummerTime(registry, s_july));
            Assert.Equal(0, SystemTimeZone.AutomaticSummerTime(registry, s_january));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void AnUnknownZoneKeepsTheFirmwaresValue()
    {
        SystemTimeZone.Platform = ("America/Sao_Paulo", _ => -180);

        Assert.Null(SystemTimeZone.SummerTimeAt(999, s_july));
    }
}
