using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// SceHttp with real internet: a server whose root is one of the installed firmware's (vs0:data/external/cert/CA_LIST.cer)
/// is trusted, as on a Vita, and every other check of the server's certificate stays. The authorities, the certificates and
/// the firmware's file are made here; the server is on 127.0.0.1 and nothing else can be reached.
/// </summary>
[Collection("guest")]
public sealed class HttpsSystemRootsTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int SslError = unchecked((int)0x80431075);
    private const int CertificateError = unchecked((int)0x80435060);
    private const string ServerUse = "1.3.6.1.5.5.7.3.1", ClientUse = "1.3.6.1.5.5.7.3.2";

    private readonly HleHarness _harness = new(fixture, "https-roots");
    private readonly X509Certificate2 _root = Authority("Firmware Root");
    private readonly X509Certificate2 _other = Authority("Other Root");

    public void Dispose()
    {
        _root.Dispose();
        _other.Dispose();
        _harness.Dispose();
    }

    [Fact]
    public void AServerOfAFirmwareRootIsTrusted()
    {
        WriteCaList(Pem(_other), "-----BEGIN CERTIFICATE-----\r\nbroken\r\n-----END CERTIFICATE-----\r\n", Pem(_root));
        using X509Certificate2 server = Issue(_root);
        Assert.Equal((0, 0, 0u), Get(server));
    }

    /// <summary>The checks of a server whose root the firmware has: its name, its dates, what it is for and who signed
    /// it.</summary>
    [Theory]
    [InlineData("name", 0x04u)]
    [InlineData("expired", 0x08u)]
    [InlineData("not yet valid", 0x10u)]
    [InlineData("client", 0u)]
    [InlineData("forged", 0u)]
    public void AFirmwareRootChangesNoOtherCheck(string problem, uint detail)
    {
        WriteCaList(Pem(_root));
        using X509Certificate2 sameName = Authority("Firmware Root"); // another key behind the root's name
        using X509Certificate2 server = problem switch
        {
            "name" => Issue(_root, address: "127.0.0.2"),
            "expired" => Issue(_root, fromDay: -5, toDay: -2),
            "not yet valid" => Issue(_root, fromDay: 2, toDay: 5),
            "client" => Issue(_root, use: ClientUse),
            _ => Issue(sameName),
        };
        (int result, int error, uint failed) = Get(server);
        Assert.Equal((SslError, CertificateError), (result, error));
        Assert.Equal(detail, failed & detail);
    }

    /// <summary>No firmware, a damaged file, or a file without the server's root: refused, as before.</summary>
    [Theory]
    [InlineData("no firmware")]
    [InlineData("damaged")]
    [InlineData("empty")]
    [InlineData("another root")]
    public void AnUnknownRootIsRefused(string file)
    {
        switch (file)
        {
            case "damaged":
                WriteCaList(Pem(_root)[..^200], "\0\u0001garbage");
                break;
            case "empty":
                WriteCaList();
                break;
            case "another root":
                WriteCaList(Pem(_other));
                break;
        }

        using X509Certificate2 server = Issue(_root);
        (int result, int error, uint failed) = Get(server);
        Assert.Equal((SslError, CertificateError), (result, error));
        Assert.NotEqual(0u, failed & 0x20); // unknown CA
    }

    /// <summary>libssl 3.74 does not look for a server's root in category 12 (positions 39 and 40 of the file), nor among
    /// roots its table does not have (from position 69).</summary>
    [Theory]
    [InlineData(38, true)]
    [InlineData(39, false)]
    [InlineData(40, false)]
    [InlineData(41, true)]
    [InlineData(68, true)]
    [InlineData(69, false)]
    public void OnlyTheRootsTheSystemLooksForCount(int position, bool trusted)
    {
        string[] roots = new string[70];
        Array.Fill(roots, Pem(_other));
        roots[position] = Pem(_root);
        WriteCaList(roots);
        using X509Certificate2 server = Issue(_root);
        Assert.Equal(trusted, Accepts(server, null));
    }

    /// <summary>The certificates between the server's and the root come from the server.</summary>
    [Fact]
    public void AnIntermediateTheServerSendsLeadsToAFirmwareRoot()
    {
        WriteCaList(Pem(_root));
        using X509Certificate2 between = Issue(_root, authority: true);
        using X509Certificate2 server = Issue(between);
        Assert.True(Accepts(server, between));
        Assert.False(Accepts(server, null));
    }

    /// <summary>A root only the PC has (new ones, such as Let's Encrypt's) is still trusted.</summary>
    [Fact]
    public void ARootOnlyThePcHasIsStillTrusted()
    {
        WriteCaList(Pem(_other));
        using X509Certificate2 server = Issue(_root);
        Assert.True(Accepts(server, null, SslPolicyErrors.None));
    }

    /// <summary>libhttp looks for the system's roots only with flag 0x40, which is on unless the game turns it off.</summary>
    [Fact]
    public void AGameCanTurnTheFirmwareRootsOff()
    {
        WriteCaList(Pem(_root));
        using X509Certificate2 server = Issue(_root);
        Assert.True(Accepts(server, null));
        Assert.False(Accepts(server, null, flags: 0x3D));
    }

    /// <summary>The dates count unless the game turns them off.</summary>
    [Fact]
    public void AnExpiredServerOfAFirmwareRootNeedsTheGameToTurnTheDatesOff()
    {
        WriteCaList(Pem(_root));
        using X509Certificate2 server = Issue(_root, fromDay: -5, toDay: -2);
        Assert.False(Accepts(server, null));
        Assert.True(Accepts(server, null, flags: 0x65));
    }

    /// <summary>The server check for <paramref name="server"/>, with the chain .NET's TLS client gives it.</summary>
    private bool Accepts(X509Certificate2 server, X509Certificate2? between, SslPolicyErrors? errors = null, uint flags = 0x7D)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerUse));
        if (between != null)
        {
            chain.ChainPolicy.ExtraStore.Add(between);
        }

        Assert.False(chain.Build(server));
        Http http = _harness.Module<Http>();
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://127.0.0.1/");
        request.Options.Set(new HttpRequestOptionsKey<(Http, Http.Exchange, uint)>("vitasharp.ssl"), (http, new Http.Exchange(), flags));
        return (bool)HleHarness.Invoke(http, "ValidateCertificate", request, server, chain, errors ?? SslPolicyErrors.RemoteCertificateChainErrors)!;
    }

    /// <summary>A GET to a server with <paramref name="certificate"/>: the result of sceHttpSendRequest, and what
    /// sceHttpsGetSslError says.</summary>
    private (int Result, int Error, uint Detail) Get(X509Certificate2 certificate)
    {
        Http http = _harness.Module<Http>();
        http.ConfigOverride = new NetConfig(NetMode.Real, ["localhost"]);
        using var server = new TlsServer(certificate);
        Assert.Equal(0, HleHarness.Call(http, "sceHttpInit", 0x40000u));
        int template = HleHarness.Call(http, "sceHttpCreateTemplate", _harness.Str("VitaSharpTest/1.0"), 2, 0);
        uint url = _harness.Str($"https://127.0.0.1:{server.Port}/");
        int connection = HleHarness.Call(http, "sceHttpCreateConnectionWithURL", template, url, 1);
        int request = HleHarness.Call(http, "sceHttpCreateRequestWithURL", connection, 0, url, 0ul);
        Assert.True(request > 0, $"request 0x{request:X8}");
        int result = HleHarness.Call(http, "sceHttpSendRequest", request, 0u, 0u);
        uint error = _harness.Word(0), detail = _harness.Word(0);
        Assert.Equal(0, HleHarness.Call(http, "sceHttpsGetSslError", request, new Ptr<int>(error), new Ptr<uint>(detail)));
        return (result, (int)GuestMemory.R32(error), GuestMemory.R32(detail));
    }

    /// <summary>A stand-in for the firmware's file: "#name" lines between the roots.</summary>
    private void WriteCaList(params string[] roots)
    {
        string path = _harness.Emu.Vfs.Resolve("vs0:data/external/cert/CA_LIST.cer", forWrite: true)!;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Concat(roots.Select(root => "#Root\r\n" + root + "\r\n")));
    }

    private static string Pem(X509Certificate2 certificate) => certificate.ExportCertificatePem().ReplaceLineEndings("\r\n") + "\r\n";

    private static X509Certificate2 Authority(string name)
    {
        using var key = RSA.Create(2048);
        CertificateRequest request = Request(name, key, authority: true);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(10));
    }

    private static X509Certificate2 Issue(X509Certificate2 issuer, string address = "127.0.0.1", int fromDay = -1, int toDay = 1, string use = ServerUse, bool authority = false)
    {
        using var key = RSA.Create(2048);
        CertificateRequest request = Request(authority ? "Between" : "Server", key, authority);
        if (!authority)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Parse(address));
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(use)], false));
        }

        // the whole days fit in an intermediate's own dates
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset from = now.AddDays(authority ? -9 : fromDay), to = now.AddDays(authority ? 9 : toDay);
        using X509Certificate2 issued = request.Create(issuer, from, to, RandomNumberGenerator.GetBytes(8));
        using X509Certificate2 withKey = issued.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable); // Windows' TLS takes no key in memory
    }

    private static CertificateRequest Request(string name, RSA key, bool authority)
    {
        var request = new CertificateRequest($"CN=VitaSharp Test {name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(authority, false, 0, true));
        return request;
    }

    /// <summary>An HTTPS server on 127.0.0.1 that answers one request with "ok".</summary>
    private sealed class TlsServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _served;

        public TlsServer(X509Certificate2 certificate)
        {
            _listener.Start();
            _served = Task.Run(() => Serve(certificate));
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public void Dispose()
        {
            _listener.Stop();
            _served.Wait();
        }

        private async Task Serve(X509Certificate2 certificate)
        {
            try
            {
                using TcpClient client = await _listener.AcceptTcpClientAsync();
                using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(certificate);
                using var reader = new StreamReader(tls, Encoding.ASCII);
                while (await reader.ReadLineAsync() is { Length: > 0 })
                {
                }

                await tls.WriteAsync("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
            }
            catch (Exception refused) when (refused is IOException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
            {
            }
        }
    }
}
