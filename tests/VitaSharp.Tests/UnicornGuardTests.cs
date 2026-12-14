using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using UnicornEngine;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// Every test that creates a Unicorn engine (directly, through <see cref="CortexA9Reference"/> or any helper of this
/// assembly) carries a skip that knows Unicorn's native library may be missing (<see cref="UnicornFactAttribute"/>,
/// <see cref="UnicornTheoryAttribute"/>, the native JIT's own attributes built on <see cref="UnicornAvailability"/>, or
/// a check of <see cref="UnicornAvailability.SkipReason"/> on the way, as Arm64Runner.SkipReason does):
/// the package has no osx-arm64 native, so a plain [Fact]/[Theory] fails on GitHub's macos-latest runners with
/// DllNotFoundException instead of being skipped (CI run of b8c78b727: VmsrFpscrMaskTests). The check reads the IL of
/// the test methods and follows the calls into this assembly's methods, so it holds on every OS, with or without the
/// native library.
/// </summary>
public sealed class UnicornGuardTests
{
    private static readonly Dictionary<short, OpCode> s_opCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    [Fact]
    public void EveryTestThatCreatesAUnicornEngineIsSkippedWhereUnicornCannotLoad()
    {
        Module module = typeof(UnicornGuardTests).Module;
        MethodInfo skipReason = typeof(UnicornAvailability).GetProperty(nameof(UnicornAvailability.SkipReason))!.GetMethod!;
        var creates = new Dictionary<MethodBase, bool>();
        var checks = new Dictionary<MethodBase, bool>();
        var unguarded = new List<string>();
        foreach (Type type in module.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                bool plainTest = method.GetCustomAttributes(inherit: false).Any(a => a.GetType() == typeof(FactAttribute) || a.GetType() == typeof(TheoryAttribute));
                if (plainTest && Reaches(method, module, UsesUnicorn, creates, new HashSet<MethodBase>())
                    && !Reaches(method, module, m => m == skipReason, checks, new HashSet<MethodBase>()))
                {
                    unguarded.Add($"{type.Name}.{method.Name}");
                }
            }
        }

        Assert.True(unguarded.Count == 0, "plain [Fact]/[Theory] that create a Unicorn engine (use [UnicornFact]/[UnicornTheory]): " + string.Join(", ", unguarded));
    }

    /// <summary>The guard's own check finds a test that creates the engine through a helper of another class (the
    /// pattern of the failing case: a private helper that creates a <see cref="CortexA9Reference"/>).</summary>
    [Fact]
    public void TheCheckFollowsHelpersIntoOtherClasses()
    {
        Module module = typeof(UnicornGuardTests).Module;
        MethodInfo viaHelper = typeof(UnicornGuardTests).GetMethod(nameof(CreatesThroughAHelper), BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo none = typeof(UnicornGuardTests).GetMethod(nameof(CreatesNothing), BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.True(Reaches(viaHelper, module, UsesUnicorn, new Dictionary<MethodBase, bool>(), new HashSet<MethodBase>()));
        Assert.False(Reaches(none, module, UsesUnicorn, new Dictionary<MethodBase, bool>(), new HashSet<MethodBase>()));

        // a runtime check of the skip reason, even through another class's property (Arm64Runner.SkipReason), counts
        MethodInfo skipReason = typeof(UnicornAvailability).GetProperty(nameof(UnicornAvailability.SkipReason))!.GetMethod!;
        MethodInfo checkedFirst = typeof(UnicornGuardTests).GetMethod(nameof(ChecksTheSkipReasonFirst), BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.True(Reaches(checkedFirst, module, m => m == skipReason, new Dictionary<MethodBase, bool>(), new HashSet<MethodBase>()));
        Assert.False(Reaches(viaHelper, module, m => m == skipReason, new Dictionary<MethodBase, bool>(), new HashSet<MethodBase>()));
    }

    // never run: only their IL is read
    private static void CreatesThroughAHelper()
    {
        using var reference = new CortexA9Reference();
    }

    private static void ChecksTheSkipReasonFirst()
    {
        if (Arm64Runner.SkipReason == null)
        {
            using var reference = new CortexA9Reference();
        }
    }

    private static int CreatesNothing()
    {
        return Environment.ProcessorCount;
    }

    /// <summary>Whether the method, or a method of <paramref name="module"/> it calls (transitively), calls a method that
    /// matches <paramref name="target"/>.</summary>
    private static bool Reaches(MethodBase method, Module module, Func<MethodBase, bool> target, Dictionary<MethodBase, bool> known, HashSet<MethodBase> visiting)
    {
        if (known.TryGetValue(method, out bool cached))
        {
            return cached;
        }

        if (!visiting.Add(method))
        {
            return false;
        }

        bool result = false;
        foreach (MethodBase callee in Calls(method))
        {
            if (target(callee))
            {
                result = true;
                break;
            }

            if (callee.Module == module && Reaches(callee, module, target, known, visiting))
            {
                result = true;
                break;
            }
        }

        visiting.Remove(method);
        known[method] = result;
        return result;
    }

    /// <summary>A method of the package's <see cref="Unicorn"/> engine, or a P/Invoke into Unicorn's native library.</summary>
    private static bool UsesUnicorn(MethodBase method)
    {
        return method.DeclaringType == typeof(Unicorn) || IsUnicornImport(method);
    }

    /// <summary>A P/Invoke into Unicorn's native library ([DllImport], or the inner import of a [LibraryImport]).</summary>
    private static bool IsUnicornImport(MethodBase method)
    {
        return (method.Attributes & MethodAttributes.PinvokeImpl) != 0
            && method.GetCustomAttribute<DllImportAttribute>() is { } import
            && import.Value == "unicorn";
    }

    /// <summary>The methods the IL of <paramref name="method"/> calls, creates or takes the address of.</summary>
    private static IEnumerable<MethodBase> Calls(MethodBase method)
    {
        byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
        if (il == null)
        {
            yield break;
        }

        Type[]? typeArguments = method.DeclaringType is { IsGenericType: true } declaring ? declaring.GetGenericArguments() : null;
        Type[]? methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        int at = 0;
        while (at < il.Length)
        {
            short value = il[at] == 0xFE ? (short)(0xFE00 | il[at + 1]) : il[at];
            at += il[at] == 0xFE ? 2 : 1;
            if (!s_opCodes.TryGetValue(value, out OpCode opCode))
            {
                yield break;
            }

            int operandAt = at;
            at += OperandSize(opCode, il, operandAt);
            if (opCode.OperandType != OperandType.InlineMethod)
            {
                continue;
            }

            MethodBase? callee = null;
            try
            {
                callee = method.Module.ResolveMethod(BitConverter.ToInt32(il, operandAt), typeArguments, methodArguments);
            }
            catch (ArgumentException)
            {
            }

            if (callee != null)
            {
                yield return callee;
            }
        }
    }

    private static int OperandSize(OpCode opCode, byte[] il, int at)
    {
        return opCode.OperandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, at)),
            _ => 4,
        };
    }
}
