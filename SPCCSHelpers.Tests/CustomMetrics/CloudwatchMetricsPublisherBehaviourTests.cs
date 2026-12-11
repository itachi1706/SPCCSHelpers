using System.Collections.Concurrent;
using System.Diagnostics;
using Amazon;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.KeyManagementService;
using Amazon.S3;
using Amazon.SecretsManager;
using Amazon.SimpleSystemsManagement;
using Moq;
using SPCCSHelpers.CustomMetrics;
using SPCCSHelpers.Tests.TestUtilities;

namespace SPCCSHelpers.Tests.CustomMetrics;

/// <summary>
/// End-to-end behaviour of <see cref="CloudwatchMetricsPublisher"/> (queue -> batch -> PutMetricData).
/// The publisher ticks every 5 seconds, so each test that waits for a flush takes roughly one tick.
/// </summary>
[Collection("EnvironmentVariableDependent")]
public sealed class CloudwatchMetricsPublisherBehaviourTests : IDisposable
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(15);

    private readonly EnvironmentVariableScope _env;
    private readonly Mock<AmazonCloudWatchClient> _cw = new(RegionEndpoint.APSoutheast1);
    private readonly ConcurrentQueue<PutMetricDataRequest> _requests = new();

    public CloudwatchMetricsPublisherBehaviourTests()
    {
        _env = new EnvironmentVariableScope(
            ("AWS_CUSTOM_METRICS", "true"),
            ("METRICS_ALWAYS_INSTANCE_ID", "true"),
            ("METRICS_VERBOSE_LOGGING", "true"),
            ("METRICS_NAMESPACE", "App/PublisherTests"),
            ("APP_ID", "publisher-test-instance"));
    }

    public void Dispose() => _env.Dispose();

    private AwsHelperV3 CreateHelper() => new(
        new Mock<AmazonS3Client>(RegionEndpoint.APSoutheast1).Object,
        new Mock<AmazonKeyManagementServiceClient>(RegionEndpoint.APSoutheast1).Object,
        new Mock<AmazonSecretsManagerClient>(RegionEndpoint.APSoutheast1).Object,
        new Mock<AmazonSimpleSystemsManagementClient>(RegionEndpoint.APSoutheast1).Object,
        _cw.Object);

    private async Task WaitForRequestsAsync(int count)
    {
        var sw = Stopwatch.StartNew();
        while (_requests.Count < count)
        {
            if (sw.Elapsed > FlushTimeout)
            {
                Assert.Fail($"Expected {count} PutMetricData calls but saw {_requests.Count} within {FlushTimeout}.");
            }

            await Task.Delay(50);
        }
    }

    /// <summary>
    /// Starts the publisher, runs <paramref name="whileRunning"/>, and always stops and disposes it — even when an
    /// assertion inside fails — so no 5-second loop outlives the test (and the environment restored in Dispose).
    /// </summary>
    private static async Task RunPublisherAsync(CloudwatchMetricsPublisher publisher, Func<Task> whileRunning)
    {
        await publisher.StartAsync(CancellationToken.None);
        try
        {
            await whileRunning();
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
            publisher.Dispose();
        }
    }

    private void CaptureRequests() =>
        _cw.Setup(x => x.PutMetricDataAsync(It.IsAny<PutMetricDataRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PutMetricDataRequest, CancellationToken>((r, _) => _requests.Enqueue(r))
            .ReturnsAsync(new PutMetricDataResponse());

    [Fact]
    public async Task Drain_mapsFieldsAppliesDimensionRulesAndSplitsBatchesAt1000()
    {
        CaptureRequests();
        var queue = new MetricQueue();
        var timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        // 1) Already has UniqueIdentifier -> must not be duplicated.
        queue.Enqueue(new CustomMetric
        {
            Name = "HasUid", Value = 1,
            Dimensions = [new Dimension { Name = "UniqueIdentifier", Value = "explicit-id" }]
        });
        // 2) Custom dimension only -> UniqueIdentifier appended (METRICS_ALWAYS_INSTANCE_ID=true).
        queue.Enqueue(new CustomMetric
        {
            Name = "Latency", Value = 12.5, Unit = StandardUnit.Milliseconds, Timestamp = timestamp,
            Dimensions = [new Dimension { Name = "Route", Value = "/health" }]
        });
        // 3..1001) Fillers to push the total over the 1000-per-request CloudWatch limit.
        for (var i = 0; i < 999; i++)
        {
            queue.Enqueue(new CustomMetric { Name = "Filler", Value = i });
        }

        var publisher = new CloudwatchMetricsPublisher(queue, CreateHelper());
        await RunPublisherAsync(publisher, () => WaitForRequestsAsync(2));

        var requests = _requests.ToArray();
        Assert.Equal([1000, 1], requests.Select(r => r.MetricData.Count));
        Assert.All(requests, r => Assert.Equal("App/PublisherTests", r.Namespace));

        var hasUid = requests[0].MetricData[0];
        Assert.Equal("HasUid", hasUid.MetricName);
        var uid = Assert.Single(hasUid.Dimensions);
        Assert.Equal("explicit-id", uid.Value);

        var latency = requests[0].MetricData[1];
        Assert.Equal(12.5, latency.Value);
        Assert.Equal(StandardUnit.Milliseconds, latency.Unit);
        Assert.Equal(timestamp, latency.Timestamp);
        Assert.Equal(["Route", "UniqueIdentifier"], latency.Dimensions.Select(d => d.Name));
        Assert.Equal("publisher-test-instance", latency.Dimensions[1].Value);

        var lastFiller = requests[1].MetricData.Single();
        Assert.Equal(StandardUnit.Count, lastFiller.Unit);
        Assert.Equal("publisher-test-instance", lastFiller.Dimensions.Single().Value);
    }

    [Fact]
    public async Task EmptyDimensions_alwaysGetUniqueIdentifier_evenWhenAlwaysAddIsDisabled()
    {
        _env.Set("METRICS_ALWAYS_INSTANCE_ID", "false");
        CaptureRequests();
        var queue = new MetricQueue();
        queue.Enqueue(new CustomMetric { Name = "NoDims", Value = 1 });

        var publisher = new CloudwatchMetricsPublisher(queue, CreateHelper());
        await RunPublisherAsync(publisher, () => WaitForRequestsAsync(1));

        var dimension = Assert.Single(_requests.Single().MetricData.Single().Dimensions);
        Assert.Equal(("UniqueIdentifier", "publisher-test-instance"), (dimension.Name, dimension.Value));
    }

    [Fact]
    public async Task FailedFlush_isLoggedAndDiscarded_andPublisherKeepsRunning()
    {
        var calls = 0;
        _cw.Setup(x => x.PutMetricDataAsync(It.IsAny<PutMetricDataRequest>(), It.IsAny<CancellationToken>()))
            .Returns<PutMetricDataRequest, CancellationToken>((r, _) =>
            {
                _requests.Enqueue(r);
                return Interlocked.Increment(ref calls) == 1
                    ? Task.FromException<PutMetricDataResponse>(new AmazonCloudWatchException("throttled"))
                    : Task.FromResult(new PutMetricDataResponse());
            });
        var sink = CollectingSink.InstallAsGlobalLogger();
        var queue = new MetricQueue();
        queue.Enqueue(new CustomMetric { Name = "Lost", Value = 1 });

        var publisher = new CloudwatchMetricsPublisher(queue, CreateHelper());
        await RunPublisherAsync(publisher, async () =>
        {
            await WaitForRequestsAsync(1);
            queue.Enqueue(new CustomMetric { Name = "Delivered", Value = 2 });
            await WaitForRequestsAsync(2);
        });

        var requests = _requests.ToArray();
        Assert.Equal("Lost", requests[0].MetricData.Single().MetricName);
        // The failed batch is not retried: the second request only carries the new metric.
        Assert.Equal("Delivered", requests[1].MetricData.Single().MetricName);
        Assert.Contains(sink.RenderedMessages(nameof(CloudwatchMetricsPublisher)),
            m => m.Contains("Failed to push metrics to CloudWatch"));
    }

    [Fact]
    public async Task Disabled_drainsMetricsQueuedBeforeItWasDisabled()
    {
        var queue = new MetricQueue(); // created while AWS_CUSTOM_METRICS=true, so it accepts metrics
        queue.Enqueue(new CustomMetric { Name = "A", Value = 1 });
        queue.Enqueue(new CustomMetric { Name = "B", Value = 2 });

        _env.Set("AWS_CUSTOM_METRICS", "false");
        var publisher = new CloudwatchMetricsPublisher(queue, CreateHelper());
        await RunPublisherAsync(publisher, async () =>
        {
            // Since .NET 10, BackgroundService runs ExecuteAsync on a background thread, so wait for the drain
            // instead of stopping immediately (an immediate stop can cancel ExecuteAsync before it runs).
            var sw = Stopwatch.StartNew();
            while (queue.Reader.Count > 0 && sw.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }
        });

        Assert.Equal(0, queue.Reader.Count);
        _cw.Verify(x => x.PutMetricDataAsync(It.IsAny<PutMetricDataRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Stop_returnsPromptlyWithoutWaitingForNextTick_andUnflushedMetricsAreNotSent()
    {
        CaptureRequests();
        var queue = new MetricQueue();
        using var publisher = new CloudwatchMetricsPublisher(queue, CreateHelper()); // Dispose cancels the loop
        await publisher.StartAsync(CancellationToken.None);
        queue.Enqueue(new CustomMetric { Name = "EnqueuedJustBeforeShutdown", Value = 1 });

        // StopAsync is the behaviour under test here, so it is timed directly rather than via RunPublisherAsync.
        var sw = Stopwatch.StartNew();
        await publisher.StopAsync(CancellationToken.None);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"StopAsync took {sw.Elapsed}");
        // There is no final flush on shutdown; metrics still queued are dropped.
        Assert.Empty(_requests);
    }
}
