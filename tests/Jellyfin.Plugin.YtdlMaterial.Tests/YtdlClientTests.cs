using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.YtdlMaterial.Ytdl;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

public class YtdlClientTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Handler_RefusesRedirectsAndPassesMediaThroughUntouched()
    {
        using var handler = YtdlClient.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.NotNull(handler.SslOptions.RemoteCertificateValidationCallback);
    }

    // A real socket, because the exception a broken-off body raises comes from the content
    // stream of the real handler: HttpIOException, an IOException, not an HttpRequestException.
    [Fact]
    public async Task GetJson_AnAnswerThatBreaksOffIsAConnectionError()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync();
            await socket.ReceiveAsync(new byte[4096]);
            await socket.SendAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 1000\r\n\r\n{\"files\":["));
            socket.Shutdown(SocketShutdown.Both);
        });
        try
        {
            var client = new YtdlClient(new HttpClient(), new ListLogger<YtdlClient>());
            var connection = YtdlConnection.Create("http://127.0.0.1:" + port, "ytdl_admin_test");

            var error = await Assert.ThrowsAsync<YtdlConnectionException>(
                () => client.GetJsonAsync(connection, "config", null, Timeout, CancellationToken.None));

            Assert.Equal("ytdl-material stopped answering part way through.", error.Message);
            await server;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task GetJson_AnAnswerThatStallsPartWayHitsTheTimeout()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream()) { Headers = { ContentType = new("application/json") } }
        });
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlConnectionException>(
            () => client.GetJsonAsync(Connections.Default(), "config", null, TimeSpan.FromMilliseconds(100), CancellationToken.None));

        Assert.Equal("ytdl-material did not answer within 1 second.", error.Message);
    }

    [Fact]
    public async Task GetJson_HeadersThatNeverComeHitTheTimeout()
    {
        var handler = new StubHandler(async (_, token) =>
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
            return StubHandler.Json("{}");
        });
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlConnectionException>(
            () => client.GetJsonAsync(Connections.Default(), "config", null, TimeSpan.FromSeconds(1.5), CancellationToken.None));

        Assert.Equal("ytdl-material did not answer within 2 seconds.", error.Message);
    }

    // Without a Content-Length the bound can only be enforced while reading.
    [Fact]
    public async Task GetJson_AnAnswerWithoutALengthThatOutgrowsTheBoundIsRefused()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new EndlessSpaces()) { Headers = { ContentType = new("application/json") } }
        });
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlApiException>(
            () => client.GetJsonAsync(Connections.Default(), "config", null, Timeout, CancellationToken.None));

        Assert.Contains("more data than the plugin accepts", error.Message, StringComparison.Ordinal);
    }

    private sealed class EndlessSpaces : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)' ', offset, count);
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PostJson_SendsTheAdminKeyTheLibraryAndTheBody()
    {
        var handler = new StubHandler(_ => StubHandler.Json("{\"files\":[]}"));
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var answer = await client.PostJsonAsync(Connections.Default(), "getAllFiles", new Dictionary<string, object> { ["range"] = new[] { 0, 250 } }, "alice", Timeout, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://ytdl:17442/api/getAllFiles?library=alice", request.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("ytdl_admin_test", request.Headers.Authorization?.Parameter);
        Assert.Equal("{\"range\":[0,250]}", handler.Bodies[0]);
        Assert.Equal(JsonValueKind.Array, answer.GetProperty("files").ValueKind);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError)]
    public async Task Failures_BecomeApiErrorsWithoutTheUpstreamBody(HttpStatusCode upstream, HttpStatusCode expected)
    {
        var handler = new StubHandler(_ => StubHandler.Json("{\"secret\":\"leak\"}", upstream));
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlApiException>(() => client.GetJsonAsync(Connections.Default(), "config", null, Timeout, CancellationToken.None));

        Assert.Equal(expected, error.StatusCode);
        Assert.DoesNotContain("leak", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirect_IsAConfigurationProblem()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://elsewhere/") } });
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        await Assert.ThrowsAsync<YtdlConfigurationException>(() => client.GetJsonAsync(Connections.Default(), "config", null, Timeout, CancellationToken.None));
    }

    [Fact]
    public async Task ALoginPage_IsNotJson()
    {
        var handler = new StubHandler(_ => StubHandler.Bytes("<html>sign in</html>"u8.ToArray(), "text/html"));
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlApiException>(() => client.GetJsonAsync(Connections.Default(), "config", null, Timeout, CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
    }

    [Fact]
    public async Task AnUnreachableServer_IsAConnectionProblem()
    {
        var handler = new StubHandler((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("refused")));
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlConnectionException>(() => client.GetJsonAsync(Connections.Default(), "config", null, Timeout, CancellationToken.None));
        Assert.Contains("ytdl:17442", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Images_OnlyAllowlistedTypes_AndNoneOn404()
    {
        var answers = new Queue<HttpResponseMessage>(
        [
            StubHandler.Bytes([1, 2, 3], "image/png"),
            StubHandler.Bytes([1, 2, 3], "text/html"),
            new HttpResponseMessage(HttpStatusCode.NotFound)
        ]);
        var client = new YtdlClient(new HttpClient(new StubHandler(_ => answers.Dequeue())), new ListLogger<YtdlClient>());

        Assert.Equal("image/png", (await client.GetImageAsync(Connections.Default(), "thumbnail/a", "alice", Timeout, CancellationToken.None))?.ContentType);
        Assert.Null(await client.GetImageAsync(Connections.Default(), "thumbnail/a", "alice", Timeout, CancellationToken.None));
        Assert.Null(await client.GetImageAsync(Connections.Default(), "thumbnail/a", "alice", Timeout, CancellationToken.None));
    }

    [Fact]
    public async Task OpenStream_ForwardsTheRange_AndAuthenticatesOnlyWhenAsked()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.PartialContent));
        var client = new YtdlClient(new HttpClient(handler), new ListLogger<YtdlClient>());
        var connection = Connections.Default();

        using var withKey = await client.OpenStreamAsync(connection, connection.Build("stream", [new("uid", "a")]), true, HttpMethod.Get, "bytes=10-20", Timeout, CancellationToken.None);
        using var withoutKey = await client.OpenStreamAsync(connection, connection.Build("stream", [new("uid", "a")]), false, HttpMethod.Head, null, Timeout, CancellationToken.None);

        Assert.Equal("bytes=10-20", handler.Requests[0].Headers.Range?.ToString());
        Assert.NotNull(handler.Requests[0].Headers.Authorization);
        Assert.Null(handler.Requests[1].Headers.Authorization);
        Assert.Equal(HttpMethod.Head, handler.Requests[1].Method);
    }

    [Fact]
    public async Task OpenStream_RefusesAnyUrlOutsideTheServer()
    {
        var client = new YtdlClient(new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))), new ListLogger<YtdlClient>());

        await Assert.ThrowsAsync<YtdlConfigurationException>(() => client.OpenStreamAsync(Connections.Default(), new Uri("http://evil.example/api/stream"), true, HttpMethod.Get, null, Timeout, CancellationToken.None));
    }

    [Fact]
    public async Task Json_IsBounded()
    {
        var huge = new string(' ', YtdlClient.MaxJsonBytes + 1);
        var client = new YtdlClient(new HttpClient(new StubHandler(_ => StubHandler.Json(huge))), new ListLogger<YtdlClient>());

        var error = await Assert.ThrowsAsync<YtdlApiException>(() => client.GetJsonAsync(Connections.Default(), "config", null, Timeout, CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadGateway, error.StatusCode);
    }
}
