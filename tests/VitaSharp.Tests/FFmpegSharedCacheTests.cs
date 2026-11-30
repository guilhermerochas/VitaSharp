using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace VitaSharp.Tests;

/// <summary>
/// build/FFmpeg.proj's per-user shared cache, run with the real MSBuild against a fake FFmpeg archive served from a
/// local HTTP listener: the first checkout downloads once into the shared cache (checksum list + stamp) and takes its
/// libraries from there; a second checkout gets them from the cache without downloading; a cache file that changed
/// after it was written is caught by its checksum and downloaded again; an archive with the wrong SHA-256 is refused
/// and leaves no usable cache; and with VitaSharpFFmpegSharedCache=false (or no cache) the download goes straight into
/// the checkout, as before the cache existed.
/// </summary>
public sealed class FFmpegSharedCacheTests : IDisposable
{
    private const string Asset = "ffmpeg-test-win64-lgpl-shared.zip";

    private static readonly string[] s_libraries =
    {
        "avcodec-62.dll", "avformat-62.dll", "avutil-60.dll", "swresample-6.dll", "swscale-9.dll",
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-ffmpeg-cache-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _archive;
    private readonly string _archiveSha;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private int _downloads;

    public FFmpegSharedCacheTests()
    {
        Directory.CreateDirectory(_root);
        _archive = BuildArchive();
        _archiveSha = Convert.ToHexString(SHA256.HashData(_archive)).ToLowerInvariant();
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _server = Task.Run(ServeAsync);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            _server.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
        }

        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string Shared => Path.Combine(_root, "shared");

    private string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{Asset}";

    [Fact]
    public void TheFirstCheckoutFillsTheSharedCacheAndTheNextOneDoesNotDownload()
    {
        string first = Path.Combine(_root, "wt1");
        string second = Path.Combine(_root, "wt2");

        RunFetch(first, _archiveSha);
        Assert.Equal(1, _downloads);
        string sharedDir = SharedRidDir();
        Assert.Equal(Asset, File.ReadAllText(Path.Combine(sharedDir, ".version")).Trim());
        string[] manifest = File.ReadAllLines(Path.Combine(sharedDir, ".sha256"));
        Assert.Equal(s_libraries.Length + 1, manifest.Length);
        AssertCheckoutHasTheLibraries(first);

        RunFetch(second, _archiveSha);
        Assert.Equal(1, _downloads);
        AssertCheckoutHasTheLibraries(second);
    }

    [Fact]
    public void ACacheFileThatChangedIsDownloadedAgain()
    {
        RunFetch(Path.Combine(_root, "wt1"), _archiveSha);
        Assert.Equal(1, _downloads);
        // a new file, not an in-place write: the first checkout's copy may be a hard link to the cached one
        string cached = Path.Combine(SharedRidDir(), "avutil-60.dll");
        File.Delete(cached);
        File.WriteAllBytes(cached, new byte[] { 1, 2, 3 });

        string output = RunFetch(Path.Combine(_root, "wt2"), _archiveSha);
        Assert.Contains("fails its checksum list", output);
        Assert.Equal(2, _downloads);
        Assert.Equal(LibraryBytes("avutil-60.dll"), File.ReadAllBytes(cached));
        AssertCheckoutHasTheLibraries(Path.Combine(_root, "wt2"));
    }

    [Fact]
    public void AnArchiveWithTheWrongChecksumLeavesNoCache()
    {
        string output = RunFetch(Path.Combine(_root, "wt1"), new string('0', 64), expectSuccess: false);
        Assert.Contains("checksum mismatch", output);
        string[] published = Directory.Exists(Shared)
            ? Directory.GetFiles(Shared, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetFileName(file) is ".version" or ".sha256")
                .ToArray()
            : Array.Empty<string>();
        Assert.Empty(published);
        Assert.False(File.Exists(Path.Combine(_root, "wt1", "win-x64", ".version")));
    }

    [Fact]
    public void WithoutTheSharedCacheTheCheckoutDownloadsItself()
    {
        string first = Path.Combine(_root, "wt1");
        string second = Path.Combine(_root, "wt2");

        RunFetch(first, _archiveSha, "-p:VitaSharpFFmpegSharedCache=false");
        RunFetch(second, _archiveSha, "-p:VitaSharpFFmpegSharedCache=false");

        Assert.Equal(2, _downloads);
        Assert.False(Directory.Exists(Shared));
        AssertCheckoutHasTheLibraries(first);
        AssertCheckoutHasTheLibraries(second);
    }

    private string SharedRidDir()
    {
        string[] tags = Directory.Exists(Shared) ? Directory.GetDirectories(Shared) : Array.Empty<string>();
        Assert.Single(tags);
        return Path.Combine(tags[0], "win-x64");
    }

    private void AssertCheckoutHasTheLibraries(string checkout)
    {
        string dir = Path.Combine(checkout, "win-x64");
        Assert.Equal(Asset, File.ReadAllText(Path.Combine(dir, ".version")).Trim());
        foreach (string library in s_libraries)
        {
            Assert.Equal(LibraryBytes(library), File.ReadAllBytes(Path.Combine(dir, library)));
        }

        Assert.True(File.Exists(Path.Combine(dir, "LICENSE.txt")));
    }

    /// <summary>Runs the Fetch target of build/FFmpeg.proj for win-x64 with the fake archive; returns the output.</summary>
    private string RunFetch(string checkout, string sha256, string? extra = null, bool expectSuccess = true)
    {
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet";
        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("msbuild");
        psi.ArgumentList.Add(Path.Combine(RepoRoot(), "build", "FFmpeg.proj"));
        psi.ArgumentList.Add("-t:Fetch");
        psi.ArgumentList.Add("-nologo");
        psi.ArgumentList.Add("-nodeReuse:false");
        psi.ArgumentList.Add("-p:FFmpegRid=win-x64");
        psi.ArgumentList.Add("-p:FFmpegAsset=" + Asset);
        psi.ArgumentList.Add("-p:FFmpegSha256=" + sha256);
        psi.ArgumentList.Add("-p:FFmpegUrl=" + Url);
        psi.ArgumentList.Add("-p:FFmpegCacheRoot=" + checkout + Path.DirectorySeparatorChar);
        psi.ArgumentList.Add("-p:FFmpegSharedCacheRoot=" + Shared);
        if (extra != null)
        {
            psi.ArgumentList.Add(extra);
        }

        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "msbuild did not finish in 120 s");
        string all = output + error.Result;
        Assert.True((process.ExitCode == 0) == expectSuccess, $"msbuild exit {process.ExitCode}:\n{all}");
        return all;
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "VitaSharp.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("VitaSharp.sln not found above " + AppContext.BaseDirectory);
    }

    private static byte[] LibraryBytes(string name)
    {
        return Encoding.UTF8.GetBytes("fake FFmpeg library " + name + new string('x', 4096));
    }

    /// <summary>The layout of a BtbN Windows archive: one top folder with bin/*.dll and LICENSE.txt, plus a library
    /// VitaSharp does not take (avfilter).</summary>
    private static byte[] BuildArchive()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (string library in s_libraries)
            {
                AddEntry(zip, "ffmpeg-test/bin/" + library, LibraryBytes(library));
            }

            AddEntry(zip, "ffmpeg-test/bin/avfilter-11.dll", LibraryBytes("avfilter-11.dll"));
            AddEntry(zip, "ffmpeg-test/LICENSE.txt", Encoding.UTF8.GetBytes("LGPL"));
        }

        return stream.ToArray();
    }

    private static void AddEntry(ZipArchive zip, string name, byte[] content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(name);
        using Stream output = entry.Open();
        output.Write(content);
    }

    /// <summary>A minimal HTTP/1.1 server: every GET gets the archive and counts as one download.</summary>
    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            using (client)
            {
                NetworkStream stream = client.GetStream();
                var request = new StringBuilder();
                byte[] buffer = new byte[4096];
                while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    int read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                if (request.ToString().StartsWith("GET ", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _downloads);
                }

                byte[] header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: " + _archive.Length + "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, _stop.Token);
                await stream.WriteAsync(_archive, _stop.Token);
                await stream.FlushAsync(_stop.Token);
            }
        }
    }
}
