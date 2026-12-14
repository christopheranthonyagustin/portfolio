using System.Reflection;
using Mindora.Core.Observability;
using Mindora.Core.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Mindora.App;

/// <summary>
/// Optional OpenTelemetry export of the Mindora.Rag spans to a local OTLP/HTTP collector such as Arize Phoenix
/// (2026-12-14). Off by default: without Observability:Enabled no listener exists and the ActivitySource is a no-op.
/// Export runs on the SDK's batch thread, so a collector that is down never delays a query; a failed export is dropped.
/// </summary>
public static class Tracing
{
    /// <summary>Starts tracing when enabled and the endpoint is a loopback http(s) URL; otherwise returns null.</summary>
    public static TracerProvider? Start(ObservabilityOptions o, Action<string>? warn = null)
    {
        if (!o.Enabled) return null;
        if (!IsLoopbackEndpoint(o.OtlpEndpoint, out var endpoint))
        {
            warn?.Invoke("observability: tracing stays off; OtlpEndpoint must be http(s) on 127.0.0.1, ::1 or localhost");
            return null;
        }
        MindoraTelemetry.CaptureContent = o.CaptureContent;
        MindoraTelemetry.MaxContentChars = Math.Clamp(o.MaxContentChars, 100, 20000);
        var version = typeof(Tracing).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        return Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(ResourceBuilder.CreateEmpty()
                .AddService("mindora", serviceVersion: version, autoGenerateServiceInstanceId: false)
                .AddAttributes([new KeyValuePair<string, object>("openinference.project.name", string.IsNullOrWhiteSpace(o.ProjectName) ? "mindora" : o.ProjectName)]))
            .AddSource(MindoraTelemetry.SourceName)
            .AddOtlpExporter(e =>
            {
                e.Endpoint = endpoint!;
                e.Protocol = OtlpExportProtocol.HttpProtobuf;
                e.TimeoutMilliseconds = Math.Clamp(o.ExportTimeoutMs, 200, 30000);
                e.ExportProcessorType = ExportProcessorType.Batch;
                e.BatchExportProcessorOptions = new BatchExportActivityProcessorOptions { ScheduledDelayMilliseconds = 1000, MaxQueueSize = 2048, MaxExportBatchSize = 256 };
            })
            .Build();
    }

    /// <summary>Flushes and stops tracing within a bounded time (a collector that is down cannot hold the process open).</summary>
    public static void Stop(TracerProvider? provider, int timeoutMs = 3000)
    {
        if (provider is null) return;
        try { provider.ForceFlush(timeoutMs); provider.Shutdown(timeoutMs); }
        catch { /* tracing must never fail the command */ }
        finally { provider.Dispose(); }
    }

    internal static bool IsLoopbackEndpoint(string? value, out Uri? uri)
    {
        uri = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var u)) return false;
        if (u.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(u.UserInfo)) return false;
        var host = u.IdnHost.Trim('[', ']');
        var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip));
        if (!loopback) return false;
        uri = u;
        return true;
    }
}
