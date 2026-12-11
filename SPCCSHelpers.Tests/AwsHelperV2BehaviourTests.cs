using System.Reflection;
using System.Text;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Moq;
using SPCCSHelpers.Tests.TestUtilities;

namespace SPCCSHelpers.Tests;

/// <summary>
/// Additional behavioural coverage for the legacy <see cref="AwsHelperV2"/>. Complements <see cref="AwsHelperV2Tests"/>.
/// </summary>
[Collection("EnvironmentVariableDependent")]
public sealed class AwsHelperV2BehaviourTests : IDisposable
{
    private const string ParameterArn = "arn:aws:ssm:ap-southeast-1:123456789012:parameter/legacy";

    private readonly EnvironmentVariableScope _env;
    private readonly Mock<AmazonS3Client> _s3 = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonKeyManagementServiceClient> _kms = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonSecretsManagerClient> _sm = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonSimpleSystemsManagementClient> _ssm = new(RegionEndpoint.APSoutheast1);

    public AwsHelperV2BehaviourTests()
    {
        _env = new EnvironmentVariableScope(
            ("KMS_KEY_ID", "alias/legacy"),
            ("AWS_PROFILE_NAME", null),
            ("S3_BUCKET_NAME", "legacy-bucket"));
    }

    public void Dispose() => _env.Dispose();

    private AwsHelperV2 CreateHelper() => new(_s3.Object, _kms.Object, _sm.Object, _ssm.Object);

    private void SetupSsmResponse(GetParameterResponse? response) =>
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(response!);

    [Fact]
    public async Task ParameterStoreMethods_returnNullWhenSsmReturnsNullResponse()
    {
        SetupSsmResponse(null);
        var helper = CreateHelper();

        Assert.Null(await helper.GetStringFromParameterStore("/p"));
        Assert.Null(await helper.GetStringFromParameterStoreSecureString("/p", true));
        Assert.Null(await helper.GetStringFromParameterStoreSecureString("/p", false));
        Assert.Null(await helper.GetSecureStringFromParameterStore("/p"));
    }

    [Fact]
    public async Task GetStringFromParameterStoreSecureString_returnsNullWhenParameterMissing()
    {
        SetupSsmResponse(new GetParameterResponse { Parameter = null });

        Assert.Null(await CreateHelper().GetStringFromParameterStoreSecureString("/p", false));
    }

    [Fact]
    public async Task GetStringFromParameterStoreSecureString_sendsKeyIdCiphertextAndArnContextToKms()
    {
        var ciphertext = new byte[] { 7, 8, 9 };
        SetupSsmResponse(new GetParameterResponse
        {
            Parameter = new Parameter { Value = Convert.ToBase64String(ciphertext), ARN = ParameterArn }
        });
        DecryptRequest? decrypt = null;
        byte[]? sent = null;
        _kms.Setup(x => x.DecryptAsync(It.IsAny<DecryptRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DecryptRequest, CancellationToken>((r, _) =>
            {
                decrypt = r;
                sent = r.CiphertextBlob.ToArray();
            })
            .ReturnsAsync(new DecryptResponse { Plaintext = new MemoryStream(Encoding.UTF8.GetBytes("plain")) });

        var result = await CreateHelper().GetStringFromParameterStoreSecureString("/p", false);

        Assert.Equal("plain", result);
        Assert.Equal("alias/legacy", decrypt!.KeyId);
        Assert.Equal(ciphertext, sent);
        Assert.Equal(ParameterArn, decrypt.EncryptionContext["PARAMETER_ARN"]);
    }

    [Fact]
    public async Task GetSecretFromSecretsManager_propagatesResourceNotFound()
    {
        // Unlike V3, V2 only catches IOException.
        _sm.Setup(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Amazon.SecretsManager.Model.ResourceNotFoundException("missing"));

        await Assert.ThrowsAsync<Amazon.SecretsManager.Model.ResourceNotFoundException>(() =>
            CreateHelper().GetSecretFromSecretsManager("missing"));
    }

    [Fact]
    public async Task GetSecretFromSecretsManager_throwsOnNonObjectJson()
    {
        _sm.Setup(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = "[1,2,3]" });

        await Assert.ThrowsAnyAsync<Newtonsoft.Json.JsonException>(() =>
            CreateHelper().GetSecretFromSecretsManager("s"));
    }

    #region Non-test-mode client factories

    // AwsHelperV2 only exposes the constructor that injects clients (which always enables test mode), so the
    // "real" client factories are unreachable for consumers today. These tests flip the private flag to verify
    // the factories still behave if a parameterless constructor is ever (re)introduced.

    private AwsHelperV2 CreateNonTestModeHelper()
    {
        var helper = CreateHelper();
        var field = typeof(AwsHelperV2).GetField("_testMode", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        field!.SetValue(helper, false);
        return helper;
    }

    private static object? InvokePrivate(AwsHelperV2 helper, string methodName)
    {
        var method = typeof(AwsHelperV2).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        try
        {
            return method!.Invoke(helper, null);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    public static TheoryData<string> FactoryNames => new()
    {
        "GetKmsClient", "GetS3Client", "GetSecretsManagerClient", "GetSimpleSystemsManagementClient"
    };

    [Theory]
    [MemberData(nameof(FactoryNames))]
    public void ClientFactory_withoutProfile_createsDefaultClientInApSoutheast1(string factory)
    {
        var helper = CreateNonTestModeHelper();

        using var client = Assert.IsAssignableFrom<AmazonServiceClient>(InvokePrivate(helper, factory));

        Assert.Equal(RegionEndpoint.APSoutheast1, client.Config.RegionEndpoint);
    }

    [Theory]
    [MemberData(nameof(FactoryNames))]
    public void ClientFactory_withUnknownProfile_throws(string factory)
    {
        _env.Set("AWS_PROFILE_NAME", "spccshelpers-v2-profile-does-not-exist");
        var helper = CreateNonTestModeHelper();

        var ex = Assert.Throws<AmazonServiceException>(() => InvokePrivate(helper, factory));
        Assert.Equal("Failed to get AWS credentials", ex.Message);
    }

    #endregion
}
