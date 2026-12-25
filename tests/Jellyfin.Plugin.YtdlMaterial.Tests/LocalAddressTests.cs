using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Jellyfin.Plugin.YtdlMaterial.Security;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

[CollectionDefinition("Certificate environment", DisableParallelization = true)]
public class CertificateEnvironmentCollection
{
}

[Collection("Certificate environment")]
public class LocalAddressTests : IDisposable
{
    private const string AllowUntrustedVariable = "JELLYFIN_ALLOW_UNTRUSTED_CERTIFICATES";
    private readonly string? _previousSetting = Environment.GetEnvironmentVariable(AllowUntrustedVariable);

    public LocalAddressTests()
    {
        Environment.SetEnvironmentVariable(AllowUntrustedVariable, null);
    }

    public void Dispose() => Environment.SetEnvironmentVariable(AllowUntrustedVariable, _previousSetting);

    // The same table as Arr Calendar's and Torrent Throttle's, so the plugins treat an address the same way.
    [Theory]
    [InlineData("https://172.30.12.103/", true)]
    [InlineData("https://172.16.0.1:8443/", true)]
    [InlineData("https://10.1.2.3/", true)]
    [InlineData("https://192.168.1.20:8989/", true)]
    [InlineData("https://127.0.0.1/", true)]
    [InlineData("https://169.254.10.10/", true)]
    [InlineData("https://[::1]/", true)]
    [InlineData("https://[fd00::20]/", true)]
    [InlineData("https://[fe80::1]/", true)]
    [InlineData("https://[::ffff:192.168.1.20]/", true)]
    [InlineData("https://172.32.0.1/", false)]
    [InlineData("https://172.15.255.255/", false)]
    [InlineData("https://8.8.8.8/", false)]
    [InlineData("https://[2001:db8::1]/", false)]
    [InlineData("https://localhost/", false)]
    [InlineData("https://ytdl-material/", false)]
    [InlineData("https://ytdl.example.net/", false)]
    public void OnlyPrivateAndLoopbackAddressesSkipValidation(string url, bool expected)
    {
        Assert.Equal(expected, LocalAddress.IsPrivateAddress(new Uri(url)));
    }

    [Theory]
    [InlineData("https://192.168.1.20:8989/api/getAllFiles", SslPolicyErrors.RemoteCertificateChainErrors, true)]
    [InlineData("https://192.168.1.20:8989/api/getAllFiles", SslPolicyErrors.RemoteCertificateNameMismatch, true)]
    [InlineData("https://ytdl.example.net/api/getAllFiles", SslPolicyErrors.RemoteCertificateChainErrors, false)]
    [InlineData("https://8.8.8.8/api/getAllFiles", SslPolicyErrors.RemoteCertificateNameMismatch, false)]
    [InlineData("https://ytdl.example.net/api/getAllFiles", SslPolicyErrors.None, true)]
    public void ValidateCertificate_DecidesPerRequestAddress(string url, SslPolicyErrors errors, bool accepted)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        Assert.Equal(accepted, LocalAddress.ValidateCertificate(request, null, null, errors));
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("[fd00::20]", true)]
    [InlineData("fd00::20", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("ytdl-material", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPrivateHost_ReadsHostsWithOrWithoutBrackets(string? host, bool expected)
    {
        Assert.Equal(expected, LocalAddress.IsPrivateHost(host));
    }

    [Fact]
    public void ValidateCertificate_RejectsAFailureWithoutARequestToJudge()
    {
        Assert.False(LocalAddress.ValidateCertificate(new object(), null, null, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(LocalAddress.ValidateCertificate(new object(), null, null, SslPolicyErrors.None));
    }

    [Theory]
    [InlineData("127.0.0.1", null)]
    [InlineData("127.0.0.1", "false")]
    [InlineData("localhost", "true")]
    public async Task SelfSignedCertificateIsAcceptedForAllowedAddress(string host, string? setting)
    {
        Environment.SetEnvironmentVariable(AllowUntrustedVariable, setting);
        using var certificate = CreateSelfSignedCertificate();
        var (listener, port) = Listen();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeOnce(listener, certificate, timeout.Token);
        try
        {
            using var http = YtdlClient.CreateHttpClient();
            var client = new YtdlClient(http, new ListLogger<YtdlClient>());
            var info = await client.GetJsonAsync(
                YtdlConnection.Create($"https://{host}:{port}", "key"),
                "versionInfo",
                null,
                TimeSpan.FromSeconds(5),
                timeout.Token);
            Assert.Equal("1.3.7", info.GetProperty("version_info").GetProperty("version").GetString());
        }
        finally
        {
            listener.Stop();
            await server;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("1")]
    public async Task SelfSignedCertificateIsRejectedForAHostNameWithoutOptIn(string? setting)
    {
        Environment.SetEnvironmentVariable(AllowUntrustedVariable, setting);
        using var certificate = CreateSelfSignedCertificate();
        var (listener, port) = Listen();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = ServeOnce(listener, certificate, timeout.Token);
        try
        {
            using var http = YtdlClient.CreateHttpClient();
            var client = new YtdlClient(http, new ListLogger<YtdlClient>());
            var error = await Assert.ThrowsAsync<YtdlConnectionException>(() => client.GetJsonAsync(
                YtdlConnection.Create($"https://localhost:{port}", "key"),
                "versionInfo",
                null,
                TimeSpan.FromSeconds(5),
                timeout.Token));
            Assert.Contains("certificate is not trusted", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            listener.Stop();
            await server;
        }
    }

    [Fact]
    public async Task TlsHandshakeFailureWithOptInIsReportedAsAConnectionFailure()
    {
        Environment.SetEnvironmentVariable(AllowUntrustedVariable, "true");
        var failure = new HttpRequestException("TLS handshake failed", new AuthenticationException());
        using var http = new HttpClient(new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(failure)));
        var client = new YtdlClient(http, new ListLogger<YtdlClient>());
        var connection = YtdlConnection.Create("https://ytdl.example.net", "key");

        var error = await Assert.ThrowsAsync<YtdlConnectionException>(() => client.GetJsonAsync(
            connection, "versionInfo", null, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Contains("could not be reached", error.Message, StringComparison.Ordinal);
        Assert.Same(failure, error.InnerException);
    }

    private static (TcpListener Listener, int Port) Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return (listener, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=ytdl.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Reload so the private key is usable by SslStream on every platform.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

    private static Task ServeOnce(TcpListener listener, X509Certificate2 certificate, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        try
        {
            using var socket = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var tls = new SslStream(socket.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, cancellationToken);
            var buffer = new byte[4096];
            var request = new StringBuilder();
            while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var read = await tls.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    return;
                }

                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            Assert.StartsWith("GET /api/versionInfo ", request.ToString(), StringComparison.Ordinal);
            var body = "{\"version_info\":{\"version\":\"1.3.7\"}}";
            var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            await tls.WriteAsync(Encoding.ASCII.GetBytes(response), cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // The rejecting client aborts the handshake; the test asserts on the client side.
        }
    });
}

public class LogSanitizerTests
{
    [Theory]
    [InlineData(null, "(empty)")]
    [InlineData("", "(empty)")]
    [InlineData("/api/getAllFiles", "/api/getAllFiles")]
    [InlineData("line\r\nforged entry", "line??forged entry")]
    [InlineData("bidi\u202Eoverride", "bidi?override")]
    [InlineData("sep\u2028arator", "sep?arator")]
    [InlineData("tag\U000E0001character", "tag?character")]
    [InlineData("emoji 🎬 kept", "emoji 🎬 kept")]
    public void ForLog_NeutralizesWhatCouldForgeALine(string? value, string expected)
    {
        Assert.Equal(expected, LogSanitizer.ForLog(value));
    }

    [Fact]
    public void ForLog_BoundsTheLength()
    {
        Assert.Equal(259, LogSanitizer.ForLog(new string('a', 1000)).Length);
    }
}
