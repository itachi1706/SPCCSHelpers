using System.Net;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Moq;
using SPCCSHelpers.Tests.TestUtilities;

namespace SPCCSHelpers.Tests;

/// <summary>
/// Behavioural tests for <see cref="AwsHelperV3"/> using mocked AWS clients: what is sent to AWS, how responses
/// are mapped, and how each failure mode is surfaced. Complements <see cref="AwsHelperV3Tests"/>.
/// </summary>
[Collection("EnvironmentVariableDependent")]
public sealed class AwsHelperV3BehaviourTests : IDisposable
{
    private const string ParameterArn = "arn:aws:ssm:ap-southeast-1:123456789012:parameter/app/secret";

    private readonly EnvironmentVariableScope _env;
    private readonly Mock<AmazonS3Client> _s3 = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonKeyManagementServiceClient> _kms = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonSecretsManagerClient> _sm = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonSimpleSystemsManagementClient> _ssm = new(RegionEndpoint.APSoutheast1);
    private readonly Mock<AmazonCloudWatchClient> _cw = new(RegionEndpoint.APSoutheast1);

    public AwsHelperV3BehaviourTests()
    {
        _env = new EnvironmentVariableScope(
            ("KMS_KEY_ID", "alias/unit-test"),
            ("S3_BUCKET_NAME", "default-bucket"),
            ("AWS_SECRET_NAME", "default-secret"),
            ("AWS_ACCESS_KEY_ID", "AKIAUNITTEST"),
            ("AWS_SECRET_ACCESS_KEY", "unit-test-secret"),
            ("AWS_VERBOSE_DEBUG", "false"),
            ("AWS_PRINT_STACK_TRACE", "false"),
            ("AWS_REQUEST_ID_DEBUG", "false"),
            ("AWS_RESPONSE_METADATA_DEBUG", "false"),
            ("AWS_CUSTOM_METRICS", "true"),
            ("METRICS_NAMESPACE", null),
            ("APP_ID", null));
    }

    public void Dispose() => _env.Dispose();

    private AwsHelperV3 CreateHelper() =>
        new(_s3.Object, _kms.Object, _sm.Object, _ssm.Object, _cw.Object);

    private static ResponseMetadata Metadata(string requestId = "req-1") => new()
    {
        RequestId = requestId,
        Metadata = { ["x-test"] = "meta-value" }
    };

    private void SetupParameter(string? value, string arn = ParameterArn)
    {
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetParameterResponse
            {
                Parameter = value == null ? null : new Parameter { Value = value, ARN = arn },
                ResponseMetadata = Metadata()
            });
    }

    #region Parameter Store

    [Fact]
    public async Task GetStringFromParameterStore_requestsParameterByName()
    {
        GetParameterRequest? request = null;
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetParameterRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new GetParameterResponse
                { Parameter = new Parameter { Value = "v" }, ResponseMetadata = Metadata() });

        var result = await CreateHelper().GetStringFromParameterStore("/app/config");

        Assert.Equal("v", result);
        Assert.Equal("/app/config", request!.Name);
        Assert.NotEqual(true, request.WithDecryption);
    }

    [Fact]
    public async Task GetStringFromParameterStoreSecureString_withDecryptionTrue_letsSsmDecryptAndSkipsKms()
    {
        GetParameterRequest? request = null;
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetParameterRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new GetParameterResponse
                { Parameter = new Parameter { Value = "plain" }, ResponseMetadata = Metadata() });

        var result = await CreateHelper().GetStringFromParameterStoreSecureString("/app/secret", true);

        Assert.Equal("plain", result);
        Assert.True(request!.WithDecryption);
        _kms.Verify(x => x.DecryptAsync(It.IsAny<DecryptRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetStringFromParameterStoreSecureString_withDecryptionFalse_decryptsWithKmsUsingArnContext()
    {
        var ciphertext = new byte[] { 1, 2, 3, 4, 250 };
        SetupParameter(Convert.ToBase64String(ciphertext));

        DecryptRequest? decrypt = null;
        byte[]? sentCiphertext = null;
        _kms.Setup(x => x.DecryptAsync(It.IsAny<DecryptRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DecryptRequest, CancellationToken>((r, _) =>
            {
                decrypt = r;
                sentCiphertext = r.CiphertextBlob.ToArray();
            })
            .ReturnsAsync(new DecryptResponse
            {
                Plaintext = new MemoryStream(Encoding.UTF8.GetBytes("héllo wörld ✓")),
                ResponseMetadata = Metadata()
            });

        var result = await CreateHelper().GetStringFromParameterStoreSecureString("/app/secret", false);

        Assert.Equal("héllo wörld ✓", result);
        Assert.Equal("alias/unit-test", decrypt!.KeyId);
        Assert.Equal(ciphertext, sentCiphertext);
        Assert.Equal(ParameterArn, decrypt.EncryptionContext["PARAMETER_ARN"]);
    }

    [Fact]
    public async Task GetSecureStringFromParameterStore_requestsWithoutDecryptionAndReturnsKmsPlaintext()
    {
        GetParameterRequest? request = null;
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetParameterRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new GetParameterResponse
            {
                Parameter = new Parameter { Value = Convert.ToBase64String([9, 9]), ARN = ParameterArn },
                ResponseMetadata = Metadata()
            });
        DecryptRequest? decrypt = null;
        _kms.Setup(x => x.DecryptAsync(It.IsAny<DecryptRequest>(), It.IsAny<CancellationToken>()))
            .Callback<DecryptRequest, CancellationToken>((r, _) => decrypt = r)
            .ReturnsAsync(new DecryptResponse
            {
                Plaintext = new MemoryStream(Encoding.UTF8.GetBytes("s3cr3t-ü")),
                ResponseMetadata = Metadata()
            });

        using var secure = await CreateHelper().GetSecureStringFromParameterStore("/app/secret");

        Assert.False(request!.WithDecryption);
        Assert.Equal(ParameterArn, decrypt!.EncryptionContext["PARAMETER_ARN"]);
        Assert.Equal("s3cr3t-ü", ToPlainString(secure!));
    }

    [Fact]
    public async Task GetSecureStringFromParameterStore_returnsNullWhenParameterMissing()
    {
        SetupParameter(null);

        var result = await CreateHelper().GetSecureStringFromParameterStore("/missing");

        Assert.Null(result);
        _kms.Verify(x => x.DecryptAsync(It.IsAny<DecryptRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetStringFromParameterStore_propagatesSsmParameterNotFound()
    {
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ParameterNotFoundException("nope"));

        await Assert.ThrowsAsync<ParameterNotFoundException>(() =>
            CreateHelper().GetStringFromParameterStore("/missing"));
    }

    [Fact]
    public async Task GetStringFromParameterStoreSecureString_propagatesKmsFailures()
    {
        SetupParameter(Convert.ToBase64String([1]));
        _kms.Setup(x => x.DecryptAsync(It.IsAny<DecryptRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidCiphertextException("bad"));

        await Assert.ThrowsAsync<InvalidCiphertextException>(() =>
            CreateHelper().GetStringFromParameterStoreSecureString("/app/secret", false));
    }

    #endregion

    #region S3

    [Fact]
    public async Task GetFileFromS3_usesDefaultBucketAndKey()
    {
        GetObjectRequest? request = null;
        _s3.Setup(x => x.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetObjectRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new GetObjectResponse
            {
                ResponseStream = new MemoryStream([0, 1, 2, 255]),
                ResponseMetadata = Metadata()
            });

        var bytes = await CreateHelper().GetFileFromS3("folder/file.bin");

        Assert.Equal([0, 1, 2, 255], bytes);
        Assert.Equal("default-bucket", request!.BucketName);
        Assert.Equal("folder/file.bin", request.Key);
    }

    [Fact]
    public async Task GetFileFromS3_propagatesS3Errors()
    {
        _s3.Setup(x => x.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("NoSuchKey"));

        await Assert.ThrowsAsync<AmazonS3Exception>(() => CreateHelper().GetFileFromS3("missing", "bucket"));
    }

    [Fact]
    public async Task PutFileToS3_overloadsApplyDefaultBucketAndContentType()
    {
        var requests = new List<(string Bucket, string Key, string ContentType, byte[] Body)>();
        _s3.Setup(x => x.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PutObjectRequest, CancellationToken>((r, _) =>
            {
                using var ms = new MemoryStream();
                r.InputStream.CopyTo(ms);
                requests.Add((r.BucketName, r.Key, r.ContentType, ms.ToArray()));
            })
            .ReturnsAsync(new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK, ResponseMetadata = Metadata() });

        var helper = CreateHelper();
        var body = Encoding.UTF8.GetBytes("a,b\n1,2");
        Assert.True(await helper.PutFileToS3(body, "k1"));
        Assert.True(await helper.PutFileToS3(body, "k2", "text/csv"));
        Assert.True(await helper.PutFileToS3(body, "k3", "application/json", "other-bucket"));

        Assert.Equal(("default-bucket", "k1", "text/plain"), (requests[0].Bucket, requests[0].Key, requests[0].ContentType));
        Assert.Equal(("default-bucket", "k2", "text/csv"), (requests[1].Bucket, requests[1].Key, requests[1].ContentType));
        Assert.Equal(("other-bucket", "k3", "application/json"), (requests[2].Bucket, requests[2].Key, requests[2].ContentType));
        Assert.All(requests, r => Assert.Equal(body, r.Body));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PutFileToS3_returnsFalseOnS3Exception_regardlessOfStackTraceFlag(bool printStackTrace)
    {
        _env.Set("AWS_PRINT_STACK_TRACE", printStackTrace.ToString()).Set("AWS_VERBOSE_DEBUG", "true");
        _s3.Setup(x => x.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("AccessDenied"));

        Assert.False(await CreateHelper().PutFileToS3([1], "k"));
    }

    [Fact]
    public async Task PutFileToS3_doesNotSwallowNonS3Exceptions()
    {
        _s3.Setup(x => x.PutObjectAsync(It.IsAny<PutObjectRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network down"));

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateHelper().PutFileToS3([1], "k"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10080)] // exactly 7 days is allowed
    public void GeneratePreSignedS3UrlDownload_allowsExpiryUpToSevenDays(long expiryMinutes)
    {
        var url = CreateHelper().GeneratePreSignedS3UrlDownload("k.txt", expiryMinutes, "bucket-a");

        Assert.NotNull(url);
        Assert.Contains("bucket-a", url);
        Assert.Contains("k.txt", url);
        AssertExpiresSeconds(url, expiryMinutes * 60);
    }

    [Fact]
    public void GeneratePreSignedS3UrlDownload_withNullBucket_silentlyProducesUrlWithoutBucket()
    {
        // Characterisation: if S3_BUCKET_NAME is unset, the default-bucket overload passes a null bucket and the
        // SDK still signs a URL (with no bucket in it) instead of failing. Callers get a URL that will not work.
        var url = CreateHelper().GeneratePreSignedS3UrlDownload("k.txt", 5, null);

        Assert.NotNull(url);
        Assert.StartsWith("https://s3.ap-southeast-1.amazonaws.com/k.txt?", url);
    }

    [Fact]
    public void GeneratePreSignedS3UrlDownload_doesNotRejectNonPositiveExpiry()
    {
        // Characterisation: only the 7-day upper bound is validated. A negative expiry yields an already-expired URL.
        var url = CreateHelper().GeneratePreSignedS3UrlDownload("k.txt", -5, "bucket-a");

        Assert.True(AssertExpiresSeconds(url, -300) < 0);
    }

    #endregion

    #region Secrets Manager

    [Fact]
    public async Task GetSecretFromSecretsManager_defaultOverloadUsesAwsSecretName()
    {
        GetSecretValueRequest? request = null;
        _sm.Setup(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetSecretValueRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new GetSecretValueResponse
                { SecretString = "{\"a\":\"1\",\"b\":\"2\"}", ResponseMetadata = Metadata() });

        var secrets = await CreateHelper().GetSecretFromSecretsManager();

        Assert.Equal("default-secret", request!.SecretId);
        Assert.Equal(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" }, secrets);
    }

    [Fact]
    public async Task GetSecretFromSecretsManager_returnsNullWhenSecretStringIsJsonNull()
    {
        _sm.Setup(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetSecretValueResponse { SecretString = "null", ResponseMetadata = Metadata() });

        Assert.Null(await CreateHelper().GetSecretFromSecretsManager("s"));
    }

    [Fact]
    public async Task GetSecretFromSecretsManager_returnsNullOnSsmResourceNotFoundException()
    {
        // The catch clause is bound (via a using alias) to the SSM ResourceNotFoundException type, not the
        // Secrets Manager one. See GetSecretFromSecretsManager_throwsWhenSecretsManagerResourceNotFoundOccurs.
        _sm.Setup(x => x.GetSecretValueAsync(It.IsAny<GetSecretValueRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Amazon.SimpleSystemsManagement.Model.ResourceNotFoundException("x"));

        Assert.Null(await CreateHelper().GetSecretFromSecretsManager("s"));
    }

    #endregion

    #region CloudWatch metrics

    [Fact]
    public async Task PushMetric_withList_whenDisabled_doesNothing()
    {
        _env.Set("AWS_CUSTOM_METRICS", "false");

        await CreateHelper().PushMetric([new MetricDatum { MetricName = "m", Value = 1 }]);

        _cw.Verify(x => x.PutMetricDataAsync(It.IsAny<PutMetricDataRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task PushMetric_usesBuiltInDefaultNamespaceWhenNothingConfigured()
    {
        PutMetricDataRequest? request = null;
        _cw.Setup(x => x.PutMetricDataAsync(It.IsAny<PutMetricDataRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PutMetricDataRequest, CancellationToken>((r, _) => request = r)
            .ReturnsAsync(new PutMetricDataResponse());

        await CreateHelper().PushMetric("Requests", 2, uniqueIdentifier: "pod-1");

        Assert.Equal("App/SPCCSGateway", request!.Namespace);
        var datum = Assert.Single(request.MetricData);
        Assert.Equal(StandardUnit.Count, datum.Unit);
        Assert.Equal(2, datum.Value);
        Assert.Equal(("UniqueIdentifier", "pod-1"), (datum.Dimensions[0].Name, datum.Dimensions[0].Value));
    }

    [Fact]
    public async Task PushMetric_withClient_propagatesCloudWatchErrors()
    {
        _cw.Setup(x => x.PutMetricDataAsync(It.IsAny<PutMetricDataRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonCloudWatchException("throttled"));

        await Assert.ThrowsAsync<AmazonCloudWatchException>(() =>
            CreateHelper().PushMetric(_cw.Object, [new MetricDatum { MetricName = "m", Value = 1 }]));
    }

    #endregion

    #region Logging flags

    [Fact]
    public async Task ResponseLogging_whenEnabled_logsRequestIdAndMetadata()
    {
        _env.Set("AWS_REQUEST_ID_DEBUG", "true").Set("AWS_RESPONSE_METADATA_DEBUG", "true");
        var sink = CollectingSink.InstallAsGlobalLogger();
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetParameterResponse
                { Parameter = new Parameter { Value = "v" }, ResponseMetadata = Metadata("req-abc-123") });

        await CreateHelper().GetStringFromParameterStore("/p");

        var messages = sink.RenderedMessages(nameof(AwsHelperV3)).ToList();
        Assert.Contains(messages, m => m.Contains("req-abc-123") && m.Contains("GetStringFromParameterStore"));
        Assert.Contains(messages, m => m.Contains("meta-value"));
    }

    [Fact]
    public async Task ResponseLogging_whenDisabled_doesNotLogRequestIdOrMetadata()
    {
        var sink = CollectingSink.InstallAsGlobalLogger();
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetParameterResponse
                { Parameter = new Parameter { Value = "v" }, ResponseMetadata = Metadata("req-hidden-999") });

        await CreateHelper().GetStringFromParameterStore("/p");

        var messages = sink.RenderedMessages(nameof(AwsHelperV3)).ToList();
        Assert.DoesNotContain(messages, m => m.Contains("req-hidden-999"));
        Assert.DoesNotContain(messages, m => m.Contains("meta-value"));
        Assert.DoesNotContain(messages, m => m.Contains("Obtained String from Parameter Store"));
    }

    [Fact]
    public async Task VerboseLogging_whenEnabled_emitsStepByStepDebugLogs()
    {
        _env.Set("AWS_VERBOSE_DEBUG", "true");
        var sink = CollectingSink.InstallAsGlobalLogger();
        _ssm.Setup(x => x.GetParameterAsync(It.IsAny<GetParameterRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetParameterResponse
                { Parameter = new Parameter { Value = "v" }, ResponseMetadata = Metadata() });

        await CreateHelper().GetStringFromParameterStore("/p");

        Assert.Contains(sink.RenderedMessages(nameof(AwsHelperV3)),
            m => m.Contains("[GetStringFromParameterStore] Obtained String from Parameter Store"));
    }

    #endregion

    /// <summary>
    /// The helper computes an absolute expiry before signing, and the SDK converts it to seconds at signing time, so
    /// the signed X-Amz-Expires can be slightly below the requested value if signing is slow (e.g. cold CI runner).
    /// Accept up to 30 seconds of drift below the requested value, never above it.
    /// </summary>
    private static long AssertExpiresSeconds(string? url, long requestedSeconds)
    {
        Assert.NotNull(url);
        var match = Regex.Match(url!, @"[?&]X-Amz-Expires=(-?\d+)");
        Assert.True(match.Success, $"X-Amz-Expires not found in {url}");
        var actual = long.Parse(match.Groups[1].Value);
        Assert.InRange(actual, requestedSeconds - 30, requestedSeconds);
        return actual;
    }

    private static string ToPlainString(SecureString secure)
    {
        var ptr = Marshal.SecureStringToGlobalAllocUnicode(secure);
        try
        {
            return Marshal.PtrToStringUni(ptr)!;
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(ptr);
        }
    }
}
