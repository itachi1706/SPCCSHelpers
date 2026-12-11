using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace SPCCSHelpers.Tests;

public class JwtHelperRoundTripTests
{
    private readonly JwtHelper _helper = new();

    private static readonly SymmetricSecurityKey HmacKey =
        new(Encoding.UTF8.GetBytes("unit-test-hmac-key-that-is-at-least-32-bytes!"));

    private static X509Certificate2 CreateCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=jwt-unit-test", rsa, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    private static TokenValidationParameters Parameters(SecurityKey key) => new()
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = key,
        ValidIssuer = "issuer-a",
        ValidAudience = "audience-a",
        ClockSkew = TimeSpan.Zero
    };

    [Fact]
    public void CreateJws_withCertificate_producesRs256TokenThatValidatesWithCertificatePublicKey()
    {
        using var cert = CreateCertificate();

        var token = _helper.CreateJws("issuer-a", "audience-a", [new Claim("sub", "user-1")], DateTime.UtcNow,
            DateTime.UtcNow.AddMinutes(5), cert);

        Assert.Equal("RS256", new JwtSecurityTokenHandler().ReadJwtToken(token).Header.Alg);
        var ok = _helper.ValidateJwt(token, Parameters(new X509SecurityKey(cert)), out var claims, out var securityToken);

        Assert.True(ok);
        Assert.NotNull(securityToken);
        Assert.Contains(claims!, c => c.Value == "user-1");
    }

    [Fact]
    public void CreateJws_withNullCertificate_throws()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            _helper.CreateJws("i", "a", null, null, null, (X509Certificate2?)null));
    }

    [Fact]
    public void CreateJws_withNullSigningCredentials_producesUnsignedToken()
    {
        var token = _helper.CreateJws("i", "a", null, null, null, (SigningCredentials?)null);

        Assert.EndsWith(".", token); // header.payload. with empty signature
        Assert.Equal("none", new JwtSecurityTokenHandler().ReadJwtToken(token).Header.Alg);
    }

    [Fact]
    public void ValidateJwt_rejectsUnsignedToken()
    {
        var token = _helper.CreateJws("issuer-a", "audience-a", null, null, DateTime.UtcNow.AddMinutes(5),
            (SigningCredentials?)null);

        Assert.False(_helper.ValidateJwt(token, Parameters(HmacKey), out var claims, out var securityToken));
        Assert.Null(claims);
        Assert.Null(securityToken);
    }

    [Fact]
    public void ValidateJwt_rejectsExpiredToken()
    {
        var token = _helper.CreateJws("issuer-a", "audience-a", null, DateTime.UtcNow.AddMinutes(-10),
            DateTime.UtcNow.AddMinutes(-5), new SigningCredentials(HmacKey, SecurityAlgorithms.HmacSha256));

        Assert.False(_helper.ValidateJwt(token, Parameters(HmacKey), out _, out _));
    }

    [Fact]
    public void ValidateJwt_rejectsWrongIssuerAudienceOrKey()
    {
        var creds = new SigningCredentials(HmacKey, SecurityAlgorithms.HmacSha256);
        var expires = DateTime.UtcNow.AddMinutes(5);
        var otherKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a-completely-different-32-byte-key!!"));

        var wrongIssuer = _helper.CreateJws("issuer-b", "audience-a", null, null, expires, creds);
        var wrongAudience = _helper.CreateJws("issuer-a", "audience-b", null, null, expires, creds);
        var valid = _helper.CreateJws("issuer-a", "audience-a", null, null, expires, creds);

        Assert.False(_helper.ValidateJwt(wrongIssuer, Parameters(HmacKey), out _, out _));
        Assert.False(_helper.ValidateJwt(wrongAudience, Parameters(HmacKey), out _, out _));
        Assert.False(_helper.ValidateJwt(valid, Parameters(otherKey), out _, out _));
        Assert.True(_helper.ValidateJwt(valid, Parameters(HmacKey), out _, out _));
    }

    [Fact]
    public void ValidateJwt_rejectsTamperedPayload()
    {
        var token = _helper.CreateJws("issuer-a", "audience-a", [new Claim("role", "user")], null,
            DateTime.UtcNow.AddMinutes(5), new SigningCredentials(HmacKey, SecurityAlgorithms.HmacSha256));
        var parts = token.Split('.');
        var payload = Base64UrlEncoder.Decode(parts[1]).Replace("\"user\"", "\"admin\"");
        var tampered = $"{parts[0]}.{Base64UrlEncoder.Encode(payload)}.{parts[2]}";

        Assert.False(_helper.ValidateJwt(tampered, Parameters(HmacKey), out _, out _));
    }
}
