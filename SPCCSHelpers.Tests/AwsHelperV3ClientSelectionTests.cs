using System.Reflection;
using Amazon;
using Amazon.CloudWatch;
using Amazon.KeyManagementService;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.SecretsManager;
using Amazon.SimpleSystemsManagement;
using SPCCSHelpers.Tests.TestUtilities;

namespace SPCCSHelpers.Tests;

/// <summary>
/// Exercises the "real" (non-test-mode) client factories of <see cref="AwsHelperV3"/> and the credential source
/// precedence documented in the README:
/// <list type="number">
///   <item>AWS_PROFILE_NAME (shared credentials profile)</item>
///   <item>AWS_EKS_SA=true (web identity + STS)</item>
///   <item>AWS_BASIC_AUTH=true (AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY)</item>
///   <item>SDK default credential chain</item>
/// </list>
/// Nothing here performs a network call: S3 pre-signed URLs are signed locally, which lets us observe which
/// access key was selected via the X-Amz-Credential query parameter.
/// </summary>
[Collection("EnvironmentVariableDependent")]
public sealed class AwsHelperV3ClientSelectionTests : IDisposable
{
    private const string ProfileName = "spccshelpers-unit-test-profile";
    private const string ProfileAccessKey = "AKIAPROFILEEXAMPLE01";
    private const string BasicAccessKey = "AKIABASICAUTHEXAMPL1";

    private static readonly string AwsDir = Path.Combine(AppContext.BaseDirectory, "aws-unit-test");
    private static readonly string CredentialsFile = Path.Combine(AwsDir, "credentials");

    private readonly EnvironmentVariableScope _env;
    private readonly string? _originalProfilesLocation;

    public AwsHelperV3ClientSelectionTests()
    {
        Directory.CreateDirectory(AwsDir);
        File.WriteAllText(CredentialsFile,
            $"[{ProfileName}]\naws_access_key_id = {ProfileAccessKey}\naws_secret_access_key = profileSecret\n");

        // The SDK resolves AWS_SHARED_CREDENTIALS_FILE once per process, so whichever test touches credentials first
        // would win. AWSConfigs.AWSProfilesLocation is read on every CredentialProfileStoreChain construction instead.
        _originalProfilesLocation = AWSConfigs.AWSProfilesLocation;
        AWSConfigs.AWSProfilesLocation = CredentialsFile;

        // Isolate from the developer's ~/.aws files and from variables set by other test classes.
        _env = new EnvironmentVariableScope(
            ("AWS_SHARED_CREDENTIALS_FILE", CredentialsFile),
            ("AWS_CONFIG_FILE", Path.Combine(AwsDir, "config-does-not-exist")),
            ("AWS_PROFILE", null),
            ("AWS_PROFILE_NAME", null),
            ("AWS_EKS_SA", null),
            ("AWS_BASIC_AUTH", null),
            ("AWS_ACCESS_KEY_ID", null),
            ("AWS_SECRET_ACCESS_KEY", null),
            ("AWS_SESSION_TOKEN", null),
            ("AWS_WEB_IDENTITY_TOKEN_FILE", null),
            ("AWS_ROLE_ARN", null),
            ("S3_BUCKET_NAME", "unit-test-bucket"),
            ("AWS_VERBOSE_DEBUG", "true"));
    }

    public void Dispose()
    {
        AWSConfigs.AWSProfilesLocation = _originalProfilesLocation;
        _env.Dispose();
    }

    private static T InvokePrivate<T>(AwsHelperV3 helper, string methodName)
    {
        var method = typeof(AwsHelperV3).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        try
        {
            return (T)method!.Invoke(helper, null)!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    private static IEnumerable<Func<AwsHelperV3, AmazonServiceClient>> AllClientFactories()
    {
        yield return h => InvokePrivate<AmazonKeyManagementServiceClient>(h, "GetKmsClient");
        yield return h => InvokePrivate<AmazonS3Client>(h, "GetS3Client");
        yield return h => InvokePrivate<AmazonSecretsManagerClient>(h, "GetSecretsManagerClient");
        yield return h => InvokePrivate<AmazonSimpleSystemsManagementClient>(h, "GetSimpleSystemsManagementClient");
        yield return h => h.GetCloudWatchClient();
    }

    [Fact]
    public void ProfileName_selectsSharedCredentialsProfile()
    {
        _env.Set("AWS_PROFILE_NAME", ProfileName);
        var helper = new AwsHelperV3();

        var url = helper.GeneratePreSignedS3UrlDownload("reports/a.csv", 5);

        Assert.NotNull(url);
        Assert.Contains($"X-Amz-Credential={ProfileAccessKey}", url);
        Assert.Contains("unit-test-bucket", url);
    }

    [Fact]
    public void ProfileName_takesPrecedenceOverBasicAuthAndEksServiceAccount()
    {
        _env.Set("AWS_PROFILE_NAME", ProfileName)
            .Set("AWS_EKS_SA", "true")
            .Set("AWS_BASIC_AUTH", "true")
            .Set("AWS_ACCESS_KEY_ID", BasicAccessKey)
            .Set("AWS_SECRET_ACCESS_KEY", "basicSecret");
        var helper = new AwsHelperV3();

        var url = helper.GeneratePreSignedS3UrlDownload("a.csv", 5);

        Assert.Contains($"X-Amz-Credential={ProfileAccessKey}", url);
    }

    [Fact]
    public void ProfileName_createsEveryClientInApSoutheast1()
    {
        _env.Set("AWS_PROFILE_NAME", ProfileName);
        var helper = new AwsHelperV3();

        foreach (var factory in AllClientFactories())
        {
            using var client = factory(helper);
            Assert.Equal(RegionEndpoint.APSoutheast1, client.Config.RegionEndpoint);
        }
    }

    [Fact]
    public void ProfileName_thatDoesNotExist_throwsForEveryClient()
    {
        _env.Set("AWS_PROFILE_NAME", "profile-that-does-not-exist");
        var helper = new AwsHelperV3();

        foreach (var factory in AllClientFactories())
        {
            var ex = Assert.Throws<AmazonServiceException>(() => factory(helper));
            Assert.Equal("Failed to get AWS credentials", ex.Message);
        }
    }

    [Fact]
    public void BasicAuth_usesAccessKeyFromEnvironment()
    {
        _env.Set("AWS_BASIC_AUTH", "true")
            .Set("AWS_ACCESS_KEY_ID", BasicAccessKey)
            .Set("AWS_SECRET_ACCESS_KEY", "basicSecret");
        var helper = new AwsHelperV3();

        var url = helper.GeneratePreSignedS3UrlDownload("a.csv", 5, "explicit-bucket");

        Assert.Contains($"X-Amz-Credential={BasicAccessKey}", url);
        Assert.Contains("explicit-bucket", url);
    }

    [Fact]
    public void BasicAuth_createsEveryClientInApSoutheast1()
    {
        _env.Set("AWS_BASIC_AUTH", "true")
            .Set("AWS_ACCESS_KEY_ID", BasicAccessKey)
            .Set("AWS_SECRET_ACCESS_KEY", "basicSecret");
        var helper = new AwsHelperV3();

        foreach (var factory in AllClientFactories())
        {
            using var client = factory(helper);
            Assert.Equal(RegionEndpoint.APSoutheast1, client.Config.RegionEndpoint);
        }
    }

    [Theory]
    [InlineData(null, "secret")]
    [InlineData("AKIA", null)]
    [InlineData("", "")]
    public void BasicAuth_withMissingKeys_throwsForEveryClient(string? accessKey, string? secretKey)
    {
        _env.Set("AWS_BASIC_AUTH", "true")
            .Set("AWS_ACCESS_KEY_ID", accessKey)
            .Set("AWS_SECRET_ACCESS_KEY", secretKey);
        var helper = new AwsHelperV3();

        foreach (var factory in AllClientFactories())
        {
            var ex = Assert.Throws<AmazonServiceException>(() => factory(helper));
            Assert.Equal("Failed to get basic AWS Credentials", ex.Message);
        }
    }

    [Fact]
    public void EksServiceAccount_takesPrecedenceOverBasicAuth_andFailsWithoutWebIdentityConfig()
    {
        // With AWS_EKS_SA=true the helper must try the web-identity/STS flow even if basic auth is also enabled.
        // No web identity token is configured, so that flow fails before any network call.
        _env.Set("AWS_EKS_SA", "true")
            .Set("AWS_BASIC_AUTH", "true")
            .Set("AWS_ACCESS_KEY_ID", BasicAccessKey)
            .Set("AWS_SECRET_ACCESS_KEY", "basicSecret");
        var helper = new AwsHelperV3();

        foreach (var factory in AllClientFactories())
        {
            // GetProdCredentials blocks on the STS task with .Wait(), so failures surface as AggregateException.
            Assert.Throws<AggregateException>(() => factory(helper));
        }
    }

    [Fact]
    public void NoCredentialFlags_fallsBackToSdkDefaultClientsInApSoutheast1()
    {
        var helper = new AwsHelperV3();

        foreach (var factory in AllClientFactories())
        {
            using var client = factory(helper);
            Assert.Equal(RegionEndpoint.APSoutheast1, client.Config.RegionEndpoint);
        }
    }

    [Fact]
    public void EnvironmentVariables_areReadAtConstructionTime()
    {
        _env.Set("AWS_BASIC_AUTH", "true")
            .Set("AWS_ACCESS_KEY_ID", BasicAccessKey)
            .Set("AWS_SECRET_ACCESS_KEY", "basicSecret");
        var helper = new AwsHelperV3();

        // Flags are captured in readonly fields; changing them afterwards has no effect on this instance.
        _env.Set("AWS_BASIC_AUTH", "false").Set("AWS_PROFILE_NAME", ProfileName);

        var url = helper.GeneratePreSignedS3UrlDownload("a.csv", 5);
        Assert.Contains($"X-Amz-Credential={BasicAccessKey}", url);
    }
}
