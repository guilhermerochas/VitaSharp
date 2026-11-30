using Silk.NET.Core;
using Silk.NET.Vulkan;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Settings;
using VitaSharp.Renderer.Vulkan;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The tables that replaced reflection at start-up give what the reflection gave: the Vulkan feature report
/// (<c>Bool32ReportGenerator</c>, was <c>typeof(T).GetFields()</c> + <c>FieldInfo.GetValue</c>) and the Mono check
/// (<see cref="HostRuntime"/>, was a <c>Type.GetType</c> in each class that asked). The reflection runs here, in the
/// test, as the reference.
/// </summary>
public sealed class ReflectionFreeTablesTests
{
    /// <summary>The names the old reflection report gave: every public Bool32 field, in metadata order, first letter
    /// in lower case, split by value.</summary>
    private static (List<string> Missing, List<string> Have) ByReflection<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] T>(T features)
        where T : struct
    {
        var missing = new List<string>();
        var have = new List<string>();
        object boxed = features;
        foreach (FieldInfo fieldInfo in typeof(T).GetFields())
        {
            if (fieldInfo.FieldType != typeof(Bool32))
            {
                continue;
            }

            string name = char.ToLowerInvariant(fieldInfo.Name[0]) + fieldInfo.Name[1..];
            if (((Bool32)fieldInfo.GetValue(boxed)!).Value != 0)
            {
                have.Add(name);
            }
            else
            {
                missing.Add(name);
            }
        }

        return (missing, have);
    }

    /// <summary>A struct with its Bool32 fields set by <paramref name="pattern"/> (by field index), so every field is
    /// seen both on and off across the patterns.</summary>
    private static T WithPattern<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] T>(Func<int, bool> pattern)
        where T : struct
    {
        object boxed = default(T);
        int index = 0;
        foreach (FieldInfo fieldInfo in typeof(T).GetFields())
        {
            if (fieldInfo.FieldType == typeof(Bool32))
            {
                fieldInfo.SetValue(boxed, new Bool32(pattern(index)));
                index++;
            }
        }

        return (T)boxed;
    }

    private static readonly Func<int, bool>[] s_patterns =
    [
        _ => false,
        _ => true,
        i => i % 2 == 0,
        i => i % 3 == 1,
    ];

    [Fact]
    public void TheVulkan10FeatureReportNamesTheFieldsTheReflectionNamed()
    {
        foreach (Func<int, bool> pattern in s_patterns)
        {
            PhysicalDeviceFeatures features = WithPattern<PhysicalDeviceFeatures>(pattern);
            var have = new List<string>();
            List<string> missing = VulkanCapabilityReport.Missing(features, have);
            (List<string> expectedMissing, List<string> expectedHave) = ByReflection(features);
            Assert.Equal(expectedMissing, missing);
            Assert.Equal(expectedHave, have);
        }
    }

    [Fact]
    public void TheVulkan11FeatureReportNamesTheFieldsTheReflectionNamed()
    {
        foreach (Func<int, bool> pattern in s_patterns)
        {
            PhysicalDeviceVulkan11Features features = WithPattern<PhysicalDeviceVulkan11Features>(pattern);
            var have = new List<string>();
            List<string> missing = VulkanCapabilityReport.Missing(features, have);
            (List<string> expectedMissing, List<string> expectedHave) = ByReflection(features);
            Assert.Equal(expectedMissing, missing);
            Assert.Equal(expectedHave, have);
        }
    }

    [Fact]
    public void TheVulkan12FeatureReportNamesTheFieldsTheReflectionNamed()
    {
        foreach (Func<int, bool> pattern in s_patterns)
        {
            PhysicalDeviceVulkan12Features features = WithPattern<PhysicalDeviceVulkan12Features>(pattern);
            var have = new List<string>();
            List<string> missing = VulkanCapabilityReport.Missing(features, have);
            (List<string> expectedMissing, List<string> expectedHave) = ByReflection(features);
            Assert.Equal(expectedMissing, missing);
            Assert.Equal(expectedHave, have);
        }
    }

    [Fact]
    public void TheVulkan13FeatureReportNamesTheFieldsTheReflectionNamed()
    {
        foreach (Func<int, bool> pattern in s_patterns)
        {
            PhysicalDeviceVulkan13Features features = WithPattern<PhysicalDeviceVulkan13Features>(pattern);
            var have = new List<string>();
            List<string> missing = VulkanCapabilityReport.Missing(features, have);
            (List<string> expectedMissing, List<string> expectedHave) = ByReflection(features);
            Assert.Equal(expectedMissing, missing);
            Assert.Equal(expectedHave, have);
        }
    }

    /// <summary>The log lines keep their text: the "features missing" lines the F8 capture and the log carry are
    /// the same names, in the same order, as before (Vulkan 1.0 to 1.3, with no have list).</summary>
    [Fact]
    public void TheMissingFeatureLogLinesKeepTheirNamesAndOrder()
    {
        PhysicalDeviceFeatures features = WithPattern<PhysicalDeviceFeatures>(i => i % 2 == 0);
        List<string> missing = VulkanCapabilityReport.Missing(features);
        Assert.Equal(ByReflection(features).Missing, missing);
        Assert.Equal("robustBufferAccess", VulkanCapabilityReport.Missing(WithPattern<PhysicalDeviceFeatures>(_ => false))[0]);
    }

    [Fact]
    public void TheMonoCheckIsTheRuntimeTypeLookupAskedOnce()
    {
        bool byLookup = Type.GetType("Mono.RuntimeStructs") != null;
        Assert.Equal(byLookup, HostRuntime.IsMono);
        Assert.Equal(byLookup, RuntimeReport.IsMono);
        // the suite runs on CoreCLR: not Mono, and the runtime kind the Android performance page shows follows
        Assert.False(HostRuntime.IsMono);
        Assert.Equal(System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "CoreCLR" : "NativeAOT", RuntimeReport.Kind);
    }
}
