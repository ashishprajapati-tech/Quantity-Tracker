using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace QuantityTracker.Server.Tests;

/// <summary>Runs the real server executable on real Kestrel (HTTPS, loopback) in simulation mode.</summary>
public sealed class RealServerProcess(string dataDir) : IAsyncDisposable
{
    private Process? _process;
    private readonly X509Certificate2 _cert = CreateCert();
    private readonly string _pfx = Path.Combine(Path.GetTempPath(), $"qt-test-{Guid.NewGuid():N}.pfx");
    public System.Text.StringBuilder Output { get; } = new();
    public int Port { get; private set; }
    public Uri BaseUri => new($"https://127.0.0.1:{Port}");

    public static string RepoRoot() => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    public static string ServerDll()
    {
        var testBin = AppContext.BaseDirectory; // tests/X/bin/<cfg>/net10.0/
        var cfg = new DirectoryInfo(testBin).Parent!.Name;
        var root = Path.GetFullPath(Path.Combine(testBin, "..", "..", "..", "..", ".."));
        var dll = Path.Combine(root, "src", "QuantityTracker.Server", "bin", cfg, "net10.0", "QuantityTracker.Server.dll");
        if (!File.Exists(dll)) throw new FileNotFoundException("Build the server first", dll);
        return dll;
    }

    private static X509Certificate2 CreateCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
    }

    public string DataDir => dataDir;

    public async Task StartAsync()
    {
        if (!File.Exists(_pfx)) await File.WriteAllBytesAsync(_pfx, _cert.Export(X509ContentType.Pfx, "test"));
        Port = FreePort();
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(ServerDll())!,
        };
        foreach (var a in new[]
                 {
                     ServerDll(), "--simulation", "--data-dir", dataDir, "--urls", $"https://127.0.0.1:{Port}",
                     $"--webroot={Path.Combine(RepoRoot(), "src", "QuantityTracker.Server", "wwwroot")}",
                     $"--Kestrel:Certificates:Default:Path={_pfx}", "--Kestrel:Certificates:Default:Password=test",
                     "--QuantityTracker:HashIterations=1000", "--QuantityTracker:LoginAttemptsPerMinutePerIp=100000", "--QuantityTracker:BackupIntervalHours=0",
                 })
            psi.ArgumentList.Add(a);
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        _process = Process.Start(psi)!;
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (Output) Output.AppendLine(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (Output) Output.AppendLine(e.Data); };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        using var http = Client();
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (_process.HasExited) throw new Exception($"Server exited with code {_process.ExitCode}: {Output}");
            try
            {
                if ((await http.GetAsync("/health/ready")).IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(200);
        }
        throw new TimeoutException("Server did not become ready");
    }

    public HttpClient Client() => new(new SocketsHttpHandler
    {
        UseCookies = false,
        MaxConnectionsPerServer = 64,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert is not null && cert.GetCertHashString() == _cert.GetCertHashString(),
        },
    }) { BaseAddress = BaseUri, Timeout = TimeSpan.FromSeconds(30) };

    public void Kill()
    {
        if (_process is { HasExited: false })
        {
            _process.Kill(entireProcessTree: true);
            _process.WaitForExit(10000);
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        try { File.Delete(_pfx); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }
}
