using VitaSharp.AndroidApkCheck;

// build/build-android-apk.ps1 / build/build-android-apk.sh: checks the arm64 Native AOT APK (ApkContents). Usage:
// AndroidApkCheck <apk> [--gc-variant <server|clrgc>]; exit code 0 when it passes, 1 with the problems on stderr, 2 for a
// wrong command line. --gc-variant clrgc: the APK must carry the standalone GC library (every other APK must not).
string? variant = null;
if (args.Length == 3 && args[1] == "--gc-variant" && args[2] is "server" or "clrgc")
{
    variant = args[2];
}
else if (args.Length != 1)
{
    Console.Error.WriteLine("usage: AndroidApkCheck <apk> [--gc-variant <server|clrgc>]");
    return 2;
}

bool standaloneGc = variant == "clrgc";
List<string> problems = ApkContents.Problems(args[0], standaloneGc);
if (problems.Count > 0)
{
    Console.Error.WriteLine($"APK check failed: {args[0]}");
    foreach (string problem in problems)
    {
        Console.Error.WriteLine($"  {problem}");
    }

    return 1;
}

string gc = standaloneGc ? ", " + ApkContents.StandaloneGcLibrary : "";
Console.WriteLine($"APK check: ok ({ApkContents.Abi}, Native AOT, {string.Join(", ", ApkContents.RequiredLibraries.Skip(1))}{gc})");
return 0;
