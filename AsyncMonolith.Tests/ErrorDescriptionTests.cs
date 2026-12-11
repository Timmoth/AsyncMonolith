using System.Diagnostics;
using AsyncMonolith.Tests.Infra;
using AsyncMonolith.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>What is stored in last_error and added to traces when a consumer throws.</summary>
public class ErrorDescriptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string? LastError, Activity Activity)> FailOnce(
        Func<Exception, string?>? describe, Exception? failure = null)
    {
        var consumed = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is "AsyncMonolith.Tests.ErrorDescription" or
                AsyncMonolithInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                lock (consumed)
                {
                    consumed.Add(a);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        await using var host = await SqliteTestHost.Create(s => s.DescribeError = describe);
        // Produced in a trace of its own, so this test's consume activity can be told from other tests'.
        using var source = new ActivitySource("AsyncMonolith.Tests.ErrorDescription");
        ActivityTraceId traceId;
        using (var request = source.StartActivity("request")!)
        {
            traceId = request.TraceId;
            if (failure is null)
            {
                await host.Produce(new ExceptionConsumerMessage { Name = "x" });
            }
            else
            {
                host.Services.GetRequiredService<ConsumerHook>().OnConsume = _ => Task.FromException(failure);
                await host.Produce(new StubbornMessage());
            }
        }

        await host.ConsumerProcessor.ProcessBatch(Ct);

        var message = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        lock (consumed)
        {
            return (message.LastError,
                consumed.Single(a => a.OperationName == AsyncMonolithInstrumentation.ProcessConsumerMessageActivity &&
                                     a.TraceId == traceId));
        }
    }

    [Fact]
    public async Task Dependency_timeout_is_a_consumer_failure()
    {
        var (error, span) = await FailOnce(e => e.GetType().Name, new TimeoutException("dependency"));
        error.ShouldBe("TimeoutException");
        span.GetTagItem("exception.type").ShouldBe("System.TimeoutException");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Suppressed_errors_never_reach_the_span(bool cancellation)
    {
        var (_, span) = await FailOnce(_ => null, cancellation
            ? new OperationCanceledException("private-marker")
            : new TimeoutException("private-marker"));
        span.StatusDescription.ShouldBeNull();
        span.GetTagItem("exception.message").ShouldBeNull();
    }

    [Fact]
    public async Task By_default_the_type_and_message_are_stored_and_traced()
    {
        var (lastError, activity) = await FailOnce(null);

        lastError.ShouldBe($"System.InvalidOperationException: {new InvalidOperationException().Message}");
        activity.GetTagItem("exception.message").ShouldBe(lastError);
        activity.StatusDescription.ShouldBe(lastError);
    }

    [Fact]
    public async Task DescribeError_controls_what_is_stored_and_traced()
    {
        var (lastError, activity) = await FailOnce(e => "redacted " + e.GetType().Name);

        lastError.ShouldBe("redacted InvalidOperationException");
        activity.GetTagItem("exception.message").ShouldBe("redacted InvalidOperationException");
        activity.StatusDescription.ShouldBe("redacted InvalidOperationException");
        activity.GetTagItem("exception.type").ShouldBe("System.InvalidOperationException");
    }

    [Fact]
    public async Task DescribeError_can_store_nothing()
    {
        var (lastError, activity) = await FailOnce(_ => null);

        lastError.ShouldBeNull();
        activity.GetTagItem("exception.message").ShouldBeNull();
        activity.Status.ShouldBe(ActivityStatusCode.Error);
    }

    [Fact]
    public async Task A_DescribeError_that_throws_falls_back_to_the_type_and_never_the_message()
    {
        var (lastError, _) = await FailOnce(_ => throw new FormatException("bug in redaction"));

        lastError.ShouldBe("System.InvalidOperationException");
    }

    [Fact]
    public async Task Long_descriptions_are_cut_to_2000_characters()
    {
        var (lastError, _) = await FailOnce(_ => new string('x', 5000));

        lastError!.Length.ShouldBe(2000);
    }
}
