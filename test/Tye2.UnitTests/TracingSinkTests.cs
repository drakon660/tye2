// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Tye2.Hosting.Diagnostics;
using Xunit;

namespace Tye2.UnitTests;

public class TracingSinkTests
{
    private const string TraceId = "0123456789abcdef0123456789abcdef";
    private const string SpanId = "0123456789abcdef";
    private const string ParentId = "fedcba9876543210";

    [Fact]
    public void ActivityIdAccessorSupportsCurrentRuntime()
    {
        Assert.True(ActivityIdAccessor.IsSupported);
    }

    [Theory]
    [InlineData(ActivityKind.Server)]
    [InlineData(ActivityKind.Client)]
    public void EmitSpanPreservesChildIdsTimingTagsAndResource(ActivityKind kind)
    {
        var exported = new List<Activity>();
        using var source = new ActivitySource($"TracingSinkTests.{Guid.NewGuid()}");
        using var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .SetSampler(new AlwaysOnSampler())
            .ConfigureResource(r => r.Clear().AddService("frontend"))
            .AddInMemoryExporter(exported)
            .Build();
        var item = CreateItem();
        item.Kind = kind;
        item.ParentSpanId = ActivitySpanId.CreateFromString(ParentId);
        item.Attributes["http.method"] = "GET";
        item.Attributes["http.url"] = "http://localhost/orders";
        item.Attributes["http.path"] = "/orders";
        item.Attributes["http.status_code"] = 200;

        TracingSink.EmitSpan(source, item);

        var activity = Assert.Single(exported);
        Assert.Equal(item.TraceId, activity.TraceId);
        Assert.Equal(item.SpanId, activity.SpanId);
        Assert.Equal(item.ParentSpanId, activity.ParentSpanId);
        Assert.Equal($"00-{TraceId}-{SpanId}-01", activity.Id);
        Assert.Equal(item.Name, activity.DisplayName);
        Assert.Equal(kind, activity.Kind);
        Assert.Equal(item.StartTime, activity.StartTimeUtc);
        Assert.Equal(item.EndTime - item.StartTime, activity.Duration);
        Assert.Equal(ActivityStatusCode.Ok, activity.Status);
        Assert.True(activity.Recorded);
        foreach (var tag in item.Attributes)
        {
            Assert.Equal(tag.Value, activity.GetTagItem(tag.Key));
        }
        Assert.Equal("frontend", provider.GetResource().Attributes.Single(a => a.Key == "service.name").Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitRootSpanPreservesIdsAndRestoresAmbientActivity(bool useAmbient)
    {
        using var ambient = useAmbient ? new Activity("ambient").Start() : null;
        var previous = Activity.Current;
        var exported = new List<Activity>();
        using var source = new ActivitySource($"TracingSinkTests.{Guid.NewGuid()}");
        using var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .SetSampler(new AlwaysOnSampler())
            .AddInMemoryExporter(exported)
            .Build();
        var item = CreateItem();

        TracingSink.EmitSpan(source, item);

        var activity = Assert.Single(exported);
        Assert.Equal(item.TraceId, activity.TraceId);
        Assert.Equal(item.SpanId, activity.SpanId);
        Assert.Equal(default, activity.ParentSpanId);
        Assert.Null(activity.ParentId);
        Assert.Same(previous, Activity.Current);
    }

    [Fact]
    public void EmitSpanWithoutListenerRestoresAmbientActivity()
    {
        using var ambient = new Activity("ambient").Start();
        using var source = new ActivitySource($"TracingSinkTests.{Guid.NewGuid()}");

        TracingSink.EmitSpan(source, CreateItem());

        Assert.Same(ambient, Activity.Current);
    }

    [Theory]
    [InlineData(ParentId)]
    [InlineData("0000000000000000")]
    public void TryCreateActivityParsesW3CArguments(string parentId)
    {
        var expected = CreateItem();
        var arguments = StartArguments(parentId);

        Assert.True(TracingSink.TryCreateActivity(arguments, out var item));

        Assert.Equal(expected.Id, item.Id);
        Assert.Equal(expected.Name, item.Name);
        Assert.Equal(expected.TraceId, item.TraceId);
        Assert.Equal(expected.SpanId, item.SpanId);
        Assert.Equal(parentId == "0000000000000000" ? default : ActivitySpanId.CreateFromString(parentId), item.ParentSpanId);
        Assert.Equal(expected.StartTime, item.StartTime);
    }

    [Fact]
    public void TryCreateActivityRejectsHierarchicalIds()
    {
        var arguments = StartArguments(ParentId);
        arguments.Single(a => (string)a["Key"] == "ActivityIdFormat")["Value"] = "Hierarchical";

        Assert.False(TracingSink.TryCreateActivity(arguments, out _));
    }

    [Fact]
    public void TryCreateActivityRejectsMissingActivityId()
    {
        var arguments = StartArguments(ParentId).Where(a => (string)a["Key"] != "ActivityId").ToArray();

        Assert.False(TracingSink.TryCreateActivity(arguments, out _));
    }

    [Fact]
    public void GetActivityStopParsesIdAndDurationTicks()
    {
        var result = TracingSink.GetActivityStop(new[] { Arg("ActivityId", "original-id"), Arg("ActivityDuration", "1234567") });

        Assert.Equal("original-id", result.ActivityId);
        Assert.Equal(TimeSpan.FromTicks(1234567), result.Duration);
    }

    [Fact]
    public void RequestBodyIsAttachedToMatchingSpanAndExported()
    {
        var item = CreateItem();
        var other = new TracingSink.ActivityItem("other");
        var activities = new Dictionary<string, TracingSink.ActivityItem> { [item.Id] = item, [other.Id] = other };
        const string body = "{\"customerId\":\"alice\"}";
        TracingSink.ApplyRequestBody(activities, new[] { Arg("ActivityId", item.Id), Arg("RequestBody", body), Arg("Truncated", "False") });
        var exported = new List<Activity>();
        using var source = new ActivitySource($"TracingSinkTests.{Guid.NewGuid()}");
        using var provider = Sdk.CreateTracerProviderBuilder().AddSource(source.Name).AddInMemoryExporter(exported).Build();

        TracingSink.EmitSpan(source, item);

        var activity = Assert.Single(exported);
        Assert.Equal(body, activity.GetTagItem("http.request.body"));
        Assert.Equal(false, activity.GetTagItem("http.request.body.truncated"));
        Assert.Empty(other.Attributes);
    }

    [Theory]
    [InlineData(4096, false, false)]
    [InlineData(4096, true, true)]
    [InlineData(8192, false, true)]
    public void RequestBodyIsBounded(int length, bool producerTruncated, bool expectedTruncated)
    {
        var item = CreateItem();
        var activities = new Dictionary<string, TracingSink.ActivityItem> { [item.Id] = item };

        TracingSink.ApplyRequestBody(activities, new[] { Arg("ActivityId", item.Id), Arg("RequestBody", new string('a', length)), Arg("Truncated", producerTruncated.ToString()) });

        Assert.Equal(4096, Assert.IsType<string>(item.Attributes["http.request.body"]).Length);
        Assert.Equal(expectedTruncated, item.Attributes["http.request.body.truncated"]);
    }

    [Fact]
    public void UnknownRequestBodyDoesNotCreateAnOrphanSpan()
    {
        var activities = new Dictionary<string, TracingSink.ActivityItem>();
        TracingSink.ApplyRequestBody(activities, new[] { Arg("ActivityId", "missing"), Arg("RequestBody", "{}") });
        Assert.Empty(activities);
    }

    private static TracingSink.ActivityItem CreateItem() => new($"00-{TraceId}-{SpanId}-01")
    {
        Name = "/orders",
        TraceId = ActivityTraceId.CreateFromString(TraceId),
        SpanId = ActivitySpanId.CreateFromString(SpanId),
        Kind = ActivityKind.Server,
        StartTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        EndTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567),
    };

    private static IDictionary<string, object>[] StartArguments(string parentId) => new[]
    {
        Arg("ActivityId", CreateItem().Id),
        Arg("ActivityOperationName", "/orders"),
        Arg("ActivityTraceId", TraceId),
        Arg("ActivitySpanId", SpanId),
        Arg("ActivityParentSpanId", parentId),
        Arg("ActivityStartTime", CreateItem().StartTime.Ticks.ToString(CultureInfo.InvariantCulture)),
        Arg("ActivityIdFormat", "W3C"),
    };

    private static IDictionary<string, object> Arg(string key, string value) =>
        new Dictionary<string, object> { ["Key"] = key, ["Value"] = value };
}
