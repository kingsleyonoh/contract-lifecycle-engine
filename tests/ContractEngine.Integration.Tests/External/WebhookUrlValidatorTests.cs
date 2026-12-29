using System.Net;
using ContractEngine.Infrastructure.External;
using FluentAssertions;
using Xunit;

namespace ContractEngine.Integration.Tests.External;

public class WebhookUrlValidatorTests
{
    [Theory]
    [InlineData("http://docs.example.com/file.pdf")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://docs.example.com/file.pdf")]
    [InlineData("https://user:pass@docs.example.com/file.pdf")]
    [InlineData("https://localhost/file.pdf")]
    [InlineData("https://sub.localhost/file.pdf")]
    [InlineData("https://metadata.google.internal/computeMetadata/v1/")]
    [InlineData("https://service.internal/file.pdf")]
    [InlineData("https://printer.local/file.pdf")]
    [InlineData("https://127.0.0.1/file.pdf")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://10.0.0.1/file.pdf")]
    [InlineData("https://172.16.0.1/file.pdf")]
    [InlineData("https://192.168.1.1/file.pdf")]
    [InlineData("https://100.64.0.1/file.pdf")]
    [InlineData("https://0.0.0.0/file.pdf")]
    [InlineData("https://[::1]/file.pdf")]
    [InlineData("https://[fc00::1]/file.pdf")]
    [InlineData("https://[fe80::1]/file.pdf")]
    [InlineData("https://[::ffff:169.254.169.254]/latest/meta-data/")]
    [InlineData("https://[::ffff:127.0.0.1]/file.pdf")]
    public async Task ValidateAsync_BlocksUnsafeUrlsAndPrivateAddresses(string url)
    {
        var validator = new WebhookUrlValidator(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var act = () => validator.ValidateAsync(url);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ValidateAsync_BlocksHostResolvingToPrivateOrMixedIp()
    {
        var validator = new WebhookUrlValidator(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[]
            {
                IPAddress.Parse("93.184.216.34"),
                IPAddress.Parse("169.254.169.254"),
            }));

        var act = () => validator.ValidateAsync("https://rebind.example.com/signed.pdf");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*non-public IP*");
    }

    [Fact]
    public async Task ValidateAsync_AllowsPublicHttpsUrl()
    {
        var validator = new WebhookUrlValidator(
            allowPrivateForTesting: false,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var uri = await validator.ValidateAsync("https://dl.docusign.example.com/envelopes/123.pdf?sig=abc");

        uri.Scheme.Should().Be("https");
        uri.Host.Should().Be("dl.docusign.example.com");
    }
}
