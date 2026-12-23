using System.Diagnostics;

using Microsoft.Extensions.DependencyInjection;

using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ShahAgent.Agents;

/// <summary>
/// Spans for agent runs, for any tool that reads OpenTelemetry. Only what belongs to a run you started with
/// <see cref="StartRun"/> is exported: <see cref="AgentRunSampler"/> drops every other span, so a customer whose runs you don't
/// start leaves no trace.
/// <para>
/// Nothing here puts prompts, answers or tool arguments into spans. Keep them out of your own tags too.
/// </para>
/// </summary>
/// <param name="sourceName">Name of your app's agent spans. Create one instance and keep it.</param>
/// <param name="runTag">The tag that marks a run and says whose it is, for example "customer.id".</param>
public sealed class AgentTracing(string sourceName, string runTag)
{
    public ActivitySource Source { get; } = new(sourceName);

    public string RunTag { get; } = runTag;

    /// <summary>
    /// For <c>UseOpenTelemetry(sourceName: ...)</c> on a chat client, which adds the model calls to the run. Leave its
    /// <c>EnableSensitiveData</c> off, and don't set OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT, which turns it on.
    /// </summary>
    public string ChatClientSourceName { get; } = sourceName + ".Chat";

    /// <summary>The innermost span of a traced run on this flow, if any.</summary>
    public Activity? Current
    {
        get
        {
            for (var activity = Activity.Current; activity is not null; activity = activity.Parent)
            {
                if (activity.Source == Source)
                {
                    return activity;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Starts a traced run, or returns null when nothing listens. Call it in the method that does the work, not in an async
    /// helper: the span would not reach the caller. The run starts a new trace even inside an HTTP request, because the request
    /// is not traced, and its span would otherwise drop the run.
    /// </summary>
    /// <param name="runTagValue">Whose run it is. Without a value the run is not exported.</param>
    public AgentTraceRun? StartRun(string name, string runTagValue, IReadOnlyDictionary<string, object?>? tags = null)
    {
        var outer = Activity.Current;
        Activity.Current = null;
        var startTags = new List<KeyValuePair<string, object?>> { new(RunTag, runTagValue) };
        if (tags is not null)
        {
            startTags.AddRange(tags);
        }

        var activity = Source.StartActivity(name, ActivityKind.Internal, parentContext: default, tags: startTags);
        if (activity is null)
        {
            Activity.Current = outer;
            return null;
        }

        return new AgentTraceRun(activity, outer);
    }

    /// <summary>A step inside the current traced run, or null outside one.</summary>
    public Activity? StartStep(string name, IReadOnlyDictionary<string, object?>? tags = null)
        => Current is null
            ? null
            : Source.StartActivity(name, ActivityKind.Internal, parentContext: default, tags: tags);

    /// <summary>Marks the span as failed with the exception's type. Its message can hold personal data and is left out.</summary>
    public static void RecordError(Activity? activity, Exception exception)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
        activity.SetTag("error.type", exception.GetType().FullName);
    }
}

/// <summary>Ends the run's span and puts back the span that was current before it.</summary>
public sealed class AgentTraceRun(Activity activity, Activity? outer) : IDisposable
{
    public Activity Activity { get; } = activity;

    public void Dispose()
    {
        Activity.Dispose();
        Activity.Current = outer;
    }
}

/// <summary>
/// Keeps only agent runs: a span without a parent is recorded when it has the run tag, and any other span only when its parent
/// was recorded. Model calls, HTTP calls or library spans outside a run are dropped.
/// </summary>
/// <param name="runTag">The same as <see cref="AgentTracing.RunTag"/>.</param>
public class AgentRunSampler(string runTag) : Sampler
{
    public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
    {
        var record = samplingParameters.ParentContext.TraceId != default
            ? samplingParameters.ParentContext.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
            : HasRunTag(samplingParameters);
        return new SamplingResult(record ? SamplingDecision.RecordAndSample : SamplingDecision.Drop);
    }

    private bool HasRunTag(in SamplingParameters samplingParameters)
    {
        foreach (var tag in samplingParameters.Tags ?? [])
        {
            if (tag.Key == runTag && tag.Value is string { Length: > 0 })
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Replaces the error text of a span with the error's type. Microsoft.Extensions.AI, Semantic Kernel and other libraries put the
/// exception's message there, and that can repeat a tool's arguments. Add it before the exporter; <c>AddAgentTracing</c> does.
/// </summary>
public sealed class ErrorTextRemover : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        if (!string.IsNullOrEmpty(data.StatusDescription))
        {
            var type = data.GetTagItem("error.type") as string;
            data.SetStatus(data.Status, type?[(type.LastIndexOf('.') + 1)..]);
        }
    }
}

/// <summary>Where the traces go.</summary>
public sealed record AgentTracingExport(string Endpoint, string ServiceName)
{
    /// <summary><c>grpc</c> (default) or <c>http/protobuf</c>.</summary>
    public string? Protocol { get; init; }

    /// <summary>Optional headers for the collector, as <c>key=value,key2=value2</c>, for example an API key.</summary>
    public string? Headers { get; init; }

    public bool IsConfigured => Uri.TryCreate(Endpoint?.Trim(), UriKind.Absolute, out _);
}

public static class AgentTracingRegistration
{
    /// <summary>
    /// Sends agent runs, with their model, tool and HTTP calls, to an OTLP collector. Does nothing without a valid endpoint.
    /// </summary>
    /// <param name="sources">Further span sources to include when they belong to a run.</param>
    public static IServiceCollection AddAgentTracing(
        this IServiceCollection services,
        AgentTracing tracing,
        AgentTracingExport export,
        params string[] sources)
    {
        if (!export.IsConfigured)
        {
            return services;
        }

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(export.ServiceName))
            .WithTracing(builder => builder
                .SetSampler(new AgentRunSampler(tracing.RunTag))
                .AddSource([tracing.Source.Name, tracing.ChatClientSourceName, .. sources])
                .AddHttpClientInstrumentation()
                .AddProcessor(new ErrorTextRemover())
                .AddOtlpExporter(exporter =>
                {
                    exporter.Endpoint = new Uri(export.Endpoint.Trim());
                    exporter.Protocol = string.Equals(export.Protocol?.Trim(), "http/protobuf", StringComparison.OrdinalIgnoreCase)
                        ? OtlpExportProtocol.HttpProtobuf
                        : OtlpExportProtocol.Grpc;
                    if (!string.IsNullOrWhiteSpace(export.Headers))
                    {
                        exporter.Headers = export.Headers.Trim();
                    }
                }));

        return services;
    }
}
