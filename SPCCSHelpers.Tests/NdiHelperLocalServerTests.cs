using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SPCCSHelpers.Tests.TestUtilities;

namespace SPCCSHelpers.Tests;

/// <summary>
/// Deterministic NdiHelper tests against an in-process Kestrel echo server (see <see cref="LocalEchoServer"/>).
/// Unlike <see cref="NdiHelperTests"/>, these do not need internet access, so they are safe to gate CI on.
/// </summary>
[Collection("EnvironmentVariableDependent")]
public class NdiHelperLocalServerTests : IClassFixture<LocalEchoServer>
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly LocalEchoServer _server;
    private readonly NdiHelper _ndiHelper = new();

    public NdiHelperLocalServerTests(LocalEchoServer server)
    {
        _server = server;
    }

    private static EnvironmentVariableScope Env(string? aspnetEnvironment = "Production", string? apiKey = "")
    {
        return new EnvironmentVariableScope(
            ("ASPNETCORE_ENVIRONMENT", aspnetEnvironment),
            ("API_GATEWAY_KEY", apiKey));
    }

    private static EchoResponse ParseEcho(string? body)
    {
        Assert.NotNull(body);
        var echo = JsonSerializer.Deserialize<EchoResponse>(body!, JsonOptions);
        Assert.NotNull(echo);
        return echo!;
    }

    #region Authorization modes

    [Fact]
    public async Task BearerMode_get_sendsBearerAuthorizationHeaderAndNoForm()
    {
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/userinfo", "access-123",
            lambdaHeaderMode: false, isPostMethod: false);

        var echo = ParseEcho(body);
        Assert.Equal("GET", echo.Method);
        Assert.Equal("/userinfo", echo.Path);
        Assert.Equal("Bearer access-123", echo.Headers["authorization"]);
        Assert.False(echo.Headers.ContainsKey("dpop"));
        Assert.Null(echo.Form);
    }

    [Fact]
    public async Task BearerMode_postByDefault_sendsEmptyFormBody()
    {
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/token", "access-123", false);

        var echo = ParseEcho(body);
        Assert.Equal("POST", echo.Method);
        Assert.Equal("Bearer access-123", echo.Headers["authorization"]);
        Assert.StartsWith("application/x-www-form-urlencoded", echo.ContentType);
        Assert.NotNull(echo.Form);
        Assert.Empty(echo.Form!);
    }

    [Fact]
    public async Task LambdaHeaderMode_sendsTokenAsAuthFormFieldInsteadOfHeader()
    {
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/lambda", "lambda-token", true);

        var echo = ParseEcho(body);
        Assert.Equal("POST", echo.Method);
        Assert.False(echo.Headers.ContainsKey("authorization"));
        Assert.Equal("lambda-token", echo.Form!["auth"]);
        Assert.False(echo.Form.ContainsKey("auth-use-dpop"));
    }

    [Fact]
    public async Task LambdaHeaderMode_withDpop_sendsBothFormFieldsAndNoDpopHeaders()
    {
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/lambda", "lambda-token", true, true,
            "dpop-proof");

        var echo = ParseEcho(body);
        Assert.Equal("lambda-token", echo.Form!["auth"]);
        Assert.Equal("dpop-proof", echo.Form["auth-use-dpop"]);
        Assert.False(echo.Headers.ContainsKey("authorization"));
        Assert.False(echo.Headers.ContainsKey("dpop"));
    }

    [Fact]
    public async Task LambdaHeaderMode_withGet_dropsFormFieldsBecauseGetHasNoBody()
    {
        // Characterisation: lambda mode puts the token in the form body, but a GET never sends that body,
        // so the token is silently not transmitted at all.
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/lambda", "lambda-token", true, false);

        var echo = ParseEcho(body);
        Assert.Equal("GET", echo.Method);
        Assert.Null(echo.Form);
        Assert.False(echo.Headers.ContainsKey("authorization"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DpopMode_sendsDpopAuthorizationSchemeAndProofHeader(bool isPost)
    {
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/userinfo", "dpop-bound-token", false,
            isPost, "eyJ.proof.sig");

        var echo = ParseEcho(body);
        Assert.Equal(isPost ? "POST" : "GET", echo.Method);
        Assert.Equal("DPoP dpop-bound-token", echo.Headers["authorization"]);
        Assert.Equal("eyJ.proof.sig", echo.Headers["dpop"]);
    }

    #endregion

    #region API gateway key

    [Fact]
    public async Task ApiGatewayKey_whenSet_isSentAsXApiKeyHeader()
    {
        using var _ = Env(apiKey: "gw-key-1");

        var echo = ParseEcho(await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/x", "t", false, false));

        Assert.Equal("gw-key-1", echo.Headers["x-api-key"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task ApiGatewayKey_whenEmptyOrUnset_isNotSent(string? apiKey)
    {
        using var _ = Env(apiKey: apiKey);

        var echo = ParseEcho(await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, "/x", "t", false, false));

        Assert.False(echo.Headers.ContainsKey("x-api-key"));
    }

    #endregion

    #region Responses and failures

    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(502)]
    public async Task NonSuccessStatusCodes_stillReturnResponseBody(int statusCode)
    {
        using var _ = Env();

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl, $"/status/{statusCode}", "t", false,
            false);

        Assert.NotNull(body);
        Assert.Contains($"\"status\":{statusCode}", body);
    }

    [Fact]
    public async Task ConnectionRefused_returnsNull()
    {
        using var _ = Env();
        var closedPort = GetUnusedTcpPort();

        var body = await _ndiHelper.CallNdiEndpoint($"http://127.0.0.1:{closedPort}", "/x", "t", false, false);

        Assert.Null(body);
    }

    [Fact]
    public async Task InvalidBaseUrl_throwsUriFormatExceptionBeforeAnyRequest()
    {
        using var _ = Env();

        await Assert.ThrowsAsync<UriFormatException>(() =>
            _ndiHelper.CallNdiEndpoint("not a url", "/x", "t", false, false));
    }

    [Fact]
    public async Task EndpointPath_isResolvedRelativeToBaseUrl()
    {
        using var _ = Env();

        // Base with trailing slash + relative path => appended under the base path.
        var appended = ParseEcho(await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl + "/api/v1/", "users", "t",
            false, false));
        // Leading slash on the endpoint => replaces the base path (standard Uri resolution).
        var rooted = ParseEcho(await _ndiHelper.CallNdiEndpoint(_server.HttpBaseUrl + "/api/v1/", "/users", "t",
            false, false));

        Assert.Equal("/api/v1/users", appended.Path);
        Assert.Equal("/users", rooted.Path);
    }

    #endregion

    #region TLS validation by environment

    [Theory]
    [InlineData("Development")]
    [InlineData(null)] // unset defaults to Development
    public async Task DevelopmentEnvironment_acceptsSelfSignedHttpsCertificate(string? environment)
    {
        using var _ = Env(aspnetEnvironment: environment);

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpsBaseUrl, "/secure", "t", false, false);

        Assert.Equal("/secure", ParseEcho(body).Path);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("development")] // NdiHelper compares case-sensitively (unlike EnvHelper.IsDevelopmentEnvironment)
    public async Task NonDevelopmentEnvironment_rejectsSelfSignedHttpsCertificate(string environment)
    {
        using var _ = Env(aspnetEnvironment: environment);

        var body = await _ndiHelper.CallNdiEndpoint(_server.HttpsBaseUrl, "/secure", "t", false, false);

        Assert.Null(body);
    }

    #endregion

    private static int GetUnusedTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
