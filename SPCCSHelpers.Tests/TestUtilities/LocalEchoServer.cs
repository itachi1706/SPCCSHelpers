using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SPCCSHelpers.Tests.TestUtilities;

/// <summary>
/// In-process Kestrel server that echoes back what it received, so HTTP helpers can be tested
/// deterministically (no dependency on httpbin.org or any other external host).
///
/// Exposes one plain HTTP endpoint and one HTTPS endpoint that uses a freshly generated,
/// self-signed (therefore untrusted) certificate.
///
/// Routes:
/// <list type="bullet">
///   <item><c>/status/{code}</c> responds with that status code and a small JSON body.</item>
///   <item>Anything else responds 200 with a JSON echo of method, path, headers and form fields.</item>
/// </list>
/// </summary>
public sealed class LocalEchoServer : IAsyncLifetime
{
    private WebApplication? _app;

    public string HttpBaseUrl { get; private set; } = string.Empty;
    public string HttpsBaseUrl { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var certificate = CreateSelfSignedCertificate();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
        });

        _app = builder.Build();
        _app.Run(HandleAsync);
        await _app.StartAsync();

        var addresses = _app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses;
        HttpBaseUrl = addresses.Single(a => a.StartsWith("http://", StringComparison.Ordinal));
        HttpsBaseUrl = addresses.Single(a => a.StartsWith("https://", StringComparison.Ordinal));
    }

    public async Task DisposeAsync()
    {
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (path.StartsWith("/status/", StringComparison.Ordinal) &&
            int.TryParse(path["/status/".Length..], out var code))
        {
            context.Response.StatusCode = code;
            await context.Response.WriteAsJsonAsync(new { status = code });
            return;
        }

        Dictionary<string, string>? form = null;
        if (context.Request.HasFormContentType)
        {
            var parsed = await context.Request.ReadFormAsync();
            form = parsed.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        }

        var headers = context.Request.Headers.ToDictionary(
            h => h.Key.ToLowerInvariant(), h => h.Value.ToString());

        await context.Response.WriteAsJsonAsync(new EchoResponse(
            context.Request.Method,
            path,
            headers,
            form,
            context.Request.ContentType));
    }

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false)); // serverAuth

        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));
        // Round-trip through PFX so the private key is usable by SslStream on every OS.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }
}

public sealed record EchoResponse(
    string Method,
    string Path,
    Dictionary<string, string> Headers,
    Dictionary<string, string>? Form,
    string? ContentType);
