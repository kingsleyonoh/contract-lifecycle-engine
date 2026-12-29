using System.Net;
using System.Net.Sockets;
using System.Text;
using ContractEngine.Core.Integrations.Webhooks;
using ContractEngine.Core.Interfaces;
using ContractEngine.Infrastructure.Configuration;
using ContractEngine.Infrastructure.External;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Xunit;

namespace ContractEngine.Integration.Tests.External;

/// <summary>
/// Integration tests for <see cref="WebhookDocumentDownloader"/> against a WireMock fake server.
/// Covers streaming downloads, HTTP error mapping, SSRF fail-closed defaults, redirect blocking,
/// and maximum download size enforcement.
/// </summary>
public class WebhookDocumentDownloaderTests : IAsyncLifetime
{
    private WireMockServer _server = default!;
    private ServiceProvider _provider = default!;

    public Task InitializeAsync()
    {
        _server = WireMockServer.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _provider?.Dispose();
        _server?.Stop();
        _server?.Dispose();
        return Task.CompletedTask;
    }

    private IWebhookDocumentDownloader BuildDownloader(
        bool allowPrivateForTesting = true,
        long? maxBodyBytes = null)
    {
        var services = new ServiceCollection();
        var values = new Dictionary<string, string?>();
        if (allowPrivateForTesting)
        {
            values["WEBHOOK_ALLOW_PRIVATE_DOWNLOAD_URLS"] = "true";
        }
        if (maxBodyBytes.HasValue)
        {
            values["MAX_REQUEST_BODY_BYTES"] = maxBodyBytes.Value.ToString();
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(NullLogger<WebhookDocumentDownloader>.Instance);
        services.AddHttpClient<IWebhookDocumentDownloader, WebhookDocumentDownloader>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        })
        .ConfigurePrimaryHttpMessageHandler(() =>
            ServiceRegistration.CreateWebhookDownloadHttpHandler(allowPrivateForTesting));

        _provider?.Dispose();
        _provider = services.BuildServiceProvider();
        return _provider.GetRequiredService<IWebhookDocumentDownloader>();
    }

    [Fact]
    public async Task Download_200_StreamsBytes()
    {
        var content = "the signed pdf bytes";
        _server
            .Given(Request.Create().WithPath("/file.pdf").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/pdf")
                .WithBody(Encoding.UTF8.GetBytes(content)));

        var downloader = BuildDownloader();
        await using var stream = await downloader.DownloadAsync($"{_server.Url}/file.pdf");

        using var reader = new StreamReader(stream);
        (await reader.ReadToEndAsync()).Should().Be(content);
    }

    [Fact]
    public async Task Download_404_ThrowsWebhookDownloadException()
    {
        _server
            .Given(Request.Create().WithPath("/missing.pdf").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.NotFound));

        var downloader = BuildDownloader();
        var act = async () => await downloader.DownloadAsync($"{_server.Url}/missing.pdf");

        var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
        ex.StatusCode.Should().Be(404);
    }

    [Fact]
    public async Task Download_500_ThrowsWebhookDownloadException()
    {
        _server
            .Given(Request.Create().WithPath("/brokenserver.pdf").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.InternalServerError));

        var downloader = BuildDownloader();
        var act = async () => await downloader.DownloadAsync($"{_server.Url}/brokenserver.pdf");

        var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
        ex.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task Download_EmptyUrl_ThrowsArgumentException()
    {
        var downloader = BuildDownloader();
        var act = async () => await downloader.DownloadAsync("");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [InlineData("http://127.0.0.1/secret.pdf")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("https://127.0.0.1/secret.pdf")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    public async Task Download_DefaultFailClosed_BlocksLoopbackAndMetadataUrls(string blockedUrl)
    {
        var downloader = BuildDownloader(allowPrivateForTesting: false);

        var act = async () => await downloader.DownloadAsync(blockedUrl);

        var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
        ex.StatusCode.Should().Be(400);
        ex.Message.Should().Contain("blocked");
    }

    [Fact]
    public async Task Download_RedirectToMetadataIp_IsBlockedByValidator()
    {
        // Use a custom handler returning 302 -> http://169.254.169.254/latest/meta-data/
        var handler = new StubHttpMessageHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
            return resp;
        });
        using var http = new HttpClient(handler);
        var validator = new WebhookUrlValidator(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var downloader = new WebhookDocumentDownloader(
            http, NullLogger<WebhookDocumentDownloader>.Instance, configuration: null, urlValidator: validator);

        var act = async () => await downloader.DownloadAsync("https://public.example.com/start.pdf");

        var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
        ex.StatusCode.Should().Be(400);
        handler.CallCount.Should().Be(1, "redirect target must be rejected before issuing a second HTTP request");
    }

    [Fact]
    public async Task Download_ExceedingMaxRedirects_ThrowsWebhookDownloadException()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("https://public.example.com/loop.pdf");
            return resp;
        });
        using var http = new HttpClient(handler);
        var validator = new WebhookUrlValidator(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var downloader = new WebhookDocumentDownloader(
            http, NullLogger<WebhookDocumentDownloader>.Instance, configuration: null, urlValidator: validator);

        var act = async () => await downloader.DownloadAsync("https://public.example.com/start.pdf");

        var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
        ex.StatusCode.Should().Be(400);
        handler.CallCount.Should().Be(WebhookDocumentDownloader.MaxRedirects + 1);
    }

    [Fact]
    public async Task Download_ExceedingMaxBytes_Throws413()
    {
        var payload = new byte[1024];
        _server
            .Given(Request.Create().WithPath("/huge.pdf").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/pdf")
                .WithBody(payload));

        var downloader = BuildDownloader(allowPrivateForTesting: true, maxBodyBytes: 128);

        var act = async () =>
        {
            await using var stream = await downloader.DownloadAsync($"{_server.Url}/huge.pdf");
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
        };

        var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
        ex.StatusCode.Should().Be(413);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("10.0.0.1")]
    [InlineData("192.168.1.5")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("64:ff9b:1::1")]
    public async Task ConnectCallback_RejectsLoopbackImdsAndPrivateIpsWithoutConnecting(string resolvedIp)
    {
        var connectorCalled = false;
        using var handler = ServiceRegistration.CreateWebhookDownloadHttpHandler(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse(resolvedIp) }),
            socketConnector: (_, _, _) =>
            {
                connectorCalled = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });

        using var http = new HttpClient(handler);
        var act = () => http.GetAsync("https://rebind.example.com/signed.pdf");

        var ex = await act.Should().ThrowAsync<Exception>();
        var isBlocked = ex.Which is InvalidOperationException
            || (ex.Which is HttpRequestException hre && hre.InnerException is InvalidOperationException);
        isBlocked.Should().BeTrue("ConnectCallback must fail closed with InvalidOperationException");
        connectorCalled.Should().BeFalse("blocked IP must never open a socket");
    }

    [Fact]
    public async Task ConnectCallback_RejectsEmptyAndMixedPublicPrivateAddressLists()
    {
        var connectorCalled = false;

        using var emptyHandler = ServiceRegistration.CreateWebhookDownloadHttpHandler(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(Array.Empty<IPAddress>()),
            socketConnector: (_, _, _) =>
            {
                connectorCalled = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });
        using var emptyHttp = new HttpClient(emptyHandler);
        await FluentActions.Invoking(() => emptyHttp.GetAsync("https://empty.example.com/file.pdf"))
            .Should().ThrowAsync<Exception>();

        using var mixedHandler = ServiceRegistration.CreateWebhookDownloadHttpHandler(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("93.184.216.34"),
                IPAddress.Parse("169.254.169.254"),
            }),
            socketConnector: (_, _, _) =>
            {
                connectorCalled = true;
                return ValueTask.FromResult<Stream>(new MemoryStream());
            });
        using var mixedHttp = new HttpClient(mixedHandler);
        await FluentActions.Invoking(() => mixedHttp.GetAsync("https://mixed.example.com/file.pdf"))
            .Should().ThrowAsync<Exception>();

        connectorCalled.Should().BeFalse();
    }

    [Fact]
    public async Task ConnectCallback_ConnectsOnlyToValidatedPublicIpAddress()
    {
        var expectedIp = IPAddress.Parse("93.184.216.34");
        var connectedTargets = new List<(IPAddress Ip, int Port)>();
        var dnsCalls = 0;

        using var handler = ServiceRegistration.CreateWebhookDownloadHttpHandler(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) =>
            {
                dnsCalls++;
                return Task.FromResult(new[] { expectedIp });
            },
            socketConnector: (ip, port, _) =>
            {
                connectedTargets.Add((ip, port));
                throw new SocketException((int)SocketError.ConnectionRefused);
            });

        using var http = new HttpClient(handler);
        var act = () => http.GetAsync("https://docs.example.com:8443/signed.pdf");

        await act.Should().ThrowAsync<HttpRequestException>();
        dnsCalls.Should().Be(1, "ConnectCallback resolves DNS once per connection");
        connectedTargets.Should().ContainSingle()
            .Which.Should().Be((expectedIp, 8443));
    }

    [Fact]
    public async Task Download_DnsRebindingToLoopbackAfterInitialValidation_IsBlockedAtConnectTime()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptedConnection = false;
        using var cts = new CancellationTokenSource();
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                using var _ = await listener.AcceptTcpClientAsync(cts.Token);
                acceptedConnection = true;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        });

        try
        {
            // Initial ValidateAsync sees a public IP, while connect-time DNS rebinds to 127.0.0.1.
            var validator = new WebhookUrlValidator(
                allowPrivateForTesting: false,
                dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

            using var handler = ServiceRegistration.CreateWebhookDownloadHttpHandler(
                allowPrivateForTesting: false,
                dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
            using var http = new HttpClient(handler);
            var downloader = new WebhookDocumentDownloader(
                http, NullLogger<WebhookDocumentDownloader>.Instance, configuration: null, urlValidator: validator);

            var act = () => downloader.DownloadAsync($"https://rebind.example.com:{port}/signed.pdf");

            var ex = (await act.Should().ThrowAsync<WebhookDownloadException>()).Subject.Single();
            ex.StatusCode.Should().Be(400);
            ex.Message.Should().Contain("blocked");
            acceptedConnection.Should().BeFalse("rebound loopback listener must never receive a TCP connection");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await acceptTask;
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int CallCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_responder(request));
        }
    }
}
