using Brp.Shared.Infrastructure.Json;
using Destructurama;
using Elastic.CommonSchema;
using Elastic.CommonSchema.Serilog;
using Elastic.Serilog.Enrichers.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Serilog;
using Serilog.Enrichers.Sensitive;
using Serilog.Events;
using Serilog.Exceptions;

namespace Brp.Shared.Infrastructure.Logging;

public static class SerilogHelpers
{
    /// <summary>
    /// Setup stage 1 van Serilog's [two-stage initialization](https://github.com/serilog/serilog-aspnetcore#two-stage-initialization)
    ///
    /// Ook de log regels die tijdens het opstarten worden geschreven, zijn in Elastic Common Schema formaat,
    /// zodat elke regel op de console door het logplatform kan worden verwerkt.
    /// Ze krijgen log_type 'insecure': het zijn geen request logs en ze bevatten geen persoonsgegevens.
    /// </summary>
    /// <returns>Serilog.ILogger</returns>
    public static Serilog.ILogger SetupSerilogBootstrapLogger()
    {
        return new LoggerConfiguration()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Information)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("log_type", "insecure")
            .WriteTo.Console(new EcsTextFormatter())
            .CreateBootstrapLogger();
    }

    /// <summary>
    /// Setup stage 2 van Serilog's [two-stage initialization](https://github.com/serilog/serilog-aspnetcore#two-stage-initialization)
    /// 
    /// Voeg de aanroep 'builder.Services.AddHttpContextAccessor();' toe vóór de aanroep van 'SetupSerilog' zodat de HttpContext instance kan worden uitgelezen voor het genereren van de request log
    /// 
    /// Log regels worden in Elastic Common Schema formaat naar de console geschreven:
    /// - een regel met gemaskeerde PII gegevens (log_type: insecure)
    /// - een regel zonder masking, met request- en response body (log_type: secure)
    /// </summary>
    /// <param name="builder"></param>
    /// <param name="logger">wordt niet meer gebruikt; behouden zodat bestaande aanroepen blijven compileren</param>
    public static void SetupSerilog(this WebApplicationBuilder builder, Serilog.ILogger logger)
    {
        builder.Logging.ClearProviders();

        builder.Host.UseSerilog(Configure());
    }

    /// <summary>
    /// Setup Serilog HTTP request logging als vervanging van ASP.NET Core default request logging
    /// Configureert ook de benodigde middleware voor het uitlezen van de request- en response body
    /// </summary>
    /// <param name="app"></param>
    public static void SetupSerilogRequestLogging(this WebApplication app)
    {
        app.UseSerilogRequestLogging(options =>
        {
            options.GetLevel = GetLogEventLevel;
            options.EnrichDiagnosticContext = EnrichDiagnosticContext;
        });

        app.UseMiddleware<RequestResponseLoggerMiddleware>();
    }

    /// <summary>
    /// Configureert de Log Level van een request log aan de hand van de HTTP status code.
    /// 
    /// |HTTP status code | Log Level   |
    /// |>= 500           | Error       |
    /// |>= 400 en < 500  | Warning     |
    /// |< 400            | Information |
    /// </summary>
    /// <param name="httpContext"></param>
    /// <param name="_"></param>
    /// <param name="exception"></param>
    /// <returns></returns>
    private static LogEventLevel GetLogEventLevel(HttpContext httpContext, double _, Exception? exception)
    {
        if (exception != null)
        {
            // Always log exceptions as Error
            return LogEventLevel.Error;
        }

        var statusCode = httpContext.Response.StatusCode;

        return statusCode switch
        {
            >= 500 => LogEventLevel.Error,
            >= 400 => httpContext.ClientErrorLogEventLevel(),
            _ => httpContext.SuccessfulResponseLogEventLevel()
        };
    }

    private static LogEventLevel ClientErrorLogEventLevel(this HttpContext httpContext)
    {
        var isHealthCheckRequest = httpContext.Request.Headers.ContainsKey("x-healthcheck");

        return isHealthCheckRequest
            ? LogEventLevel.Verbose
            : LogEventLevel.Warning;
    }

    private static LogEventLevel SuccessfulResponseLogEventLevel(this HttpContext httpContext) =>
        httpContext.IsHealthCheckEndpoint()
            ? LogEventLevel.Verbose
            : LogEventLevel.Information;

    private static bool IsHealthCheckEndpoint(this HttpContext httpContext)
    {
        var endpoint = httpContext.GetEndpoint();
        return endpoint is not null && string.Equals(endpoint.DisplayName, "Health checks", StringComparison.Ordinal);
    }

    private static void EnrichDiagnosticContext(IDiagnosticContext diagnosticContext, HttpContext httpContext)
    {
        diagnosticContext.Set(MapToEcsKeys.EcsResponseContentType, httpContext.Response.ContentType);
        httpContext.MapToDiagnosticContext(diagnosticContext);
    }

    private static Action<HostBuilderContext, IServiceProvider, LoggerConfiguration> Configure()
    {
        return (context, serviceProvider, config) =>
        {
            var maskProperties = context.Configuration.GetSection("SensitiveProperties").Get<string[]>() ?? Array.Empty<string>();

            config
                .ReadFrom.Configuration(context.Configuration)
                .SetMinimumLevelOverrides()
                .Destructure.UsingAttributes(x => x.IgnoreNullProperties = true)
                .Destructure.JsonNetTypes()
                .Enrich.FromLogContext()
                .Enrich.WithExceptionDetails();

            ConfigureElasticLogging(serviceProvider, config, maskProperties);
        };
    }

    private static LoggerConfiguration SetMinimumLevelOverrides(this LoggerConfiguration config)
    {
        // uitzetten van logging van de ASP.NET Core ExceptionHandlerMiddleware
        config.MinimumLevel.Override("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogEventLevel.Fatal);

        return config;
    }

    private static EcsTextFormatter<EcsDocument> ConfigureLoggingWithEcsTextFormatter(this LoggerConfiguration config, IServiceProvider serviceProvider)
    {
        var httpContextAccessor = serviceProvider.GetRequiredService<IHttpContextAccessor>();
        config.Enrich.WithEcsHttpContext(httpContextAccessor);

        EcsTextFormatterConfiguration<EcsDocument> ecsTextFormatterConfig = new()
        {
            MapCustom = (ecs, logEvent) =>
            {
                httpContextAccessor?.HttpContext?.MapHttpContextItemToEcsHttpProperty(MapToEcsKeys.EcsRequestContentType, ecs);
                httpContextAccessor?.HttpContext?.MapHttpContextItemToEcsTraceId(ecs);

                return ecs;
            }
        };

        return new EcsTextFormatter<EcsDocument>(ecsTextFormatterConfig);
    }

    private static EcsTextFormatter<EcsDocument> ConfigureSecuredLoggingWithEcsTextFormatter(this LoggerConfiguration config, IServiceProvider serviceProvider)
    {
        var httpContextAccessor = serviceProvider.GetRequiredService<IHttpContextAccessor>();
        config.Enrich.WithEcsHttpContext(httpContextAccessor);

        EcsTextFormatterConfiguration<EcsDocument> ecsTextFormatterConfig = new()
        {
            MapCustom = (ecs, logEvent) =>
            {
                httpContextAccessor?.HttpContext?.MapHttpContextItemToEcsHttpProperty(MapToEcsKeys.EcsRequestContentType, ecs);
                httpContextAccessor?.HttpContext?.MapHttpContextItemToEcsTraceId(ecs);
                // Secured logging -> log request en response body tbv naspelen
                httpContextAccessor?.HttpContext?.MapHttpContextItemToEcsHttpProperty(MapToEcsKeys.EcsRequestBody, ecs);
                httpContextAccessor?.HttpContext?.MapHttpContextItemToEcsHttpProperty(MapToEcsKeys.EcsResponseBody, ecs);

                return ecs;
            }
        };

        return new EcsTextFormatter<EcsDocument>(ecsTextFormatterConfig);
    }

    private static void MapHttpContextItemToEcsHttpProperty(this HttpContext httpContext, string key, EcsDocument ecs)
    {
        if (httpContext.Items[key] is not string val)
        {
            return;
        }

        ecs.Http ??= new Elastic.CommonSchema.Http();
        switch (key)
        {
            case MapToEcsKeys.EcsRequestContentType:
                ecs.Http.RequestMimeType = val;
                break;
            case MapToEcsKeys.EcsRequestBody:
                ecs.Http.RequestBodyContent = val;
                break;
            case MapToEcsKeys.EcsResponseBody:
                ecs.Http.ResponseBodyContent = val;
                break;
            default:
                break;

        }
    }

    private static void MapHttpContextItemToEcsTraceId(this HttpContext httpContext, EcsDocument ecs)
    {
        if (httpContext.Items[MapToEcsKeys.EcsTraceId] is string traceId && !string.IsNullOrWhiteSpace(traceId))
        {
            ecs.TraceId = traceId;
        }
    }

    private static void MapToDiagnosticContext(this HttpContext httpContext, IDiagnosticContext diagnosticContext)
    {
        foreach (var item in httpContext.Items)
        {
            var key = item.Key.ToString();
            switch (key)
            {
                case LogConstants.Autorisatie:
                case LogConstants.RequestHeaders:
                case LogConstants.ResponseHeaders:
                    diagnosticContext.SetGestructureerd(key, $"'{key}'", () => JObject.Parse(item.Value!.ToJsonCompact()));
                    break;
                case MapToEcsKeys.EcsRequestBody:
                case MapToEcsKeys.EcsResponseBody:
                    if (item.Value is string val && !string.IsNullOrWhiteSpace(val))
                    {
                        // remove 'ecs.' from property name
                        diagnosticContext.SetGestructureerd(key[4..], key[4..], () => JObject.Parse(val));
                    }
                    break;
                case LogConstants.Protocollering:
                    diagnosticContext.Set(key, item.Value, true);
                    break;
                case LogConstants.Meldingen:
                    diagnosticContext.SetGestructureerd(key, $"'{key}'", () => JArray.Parse(item.Value!.ToJsonCompact()));
                    break;
                default:
                    break;
            }
        }
    }

    private static void SetGestructureerd(this IDiagnosticContext diagnosticContext, string naam, string naamInFout, Func<JToken> parse)
    {
        try
        {
            diagnosticContext.Set(naam, parse(), true);
        }
        catch
        {
            diagnosticContext.Set("error", $"destructuring voorbereiding gefaald voor {naamInFout}");
        }
    }

    private static void ConfigureElasticLogging(IServiceProvider serviceProvider, 
    LoggerConfiguration config, IEnumerable<string> maskProperties)
    {
            config
                .WriteTo.Logger(lc => lc
                    .Enrich.WithProperty("log_type", "insecure")
                    .Enrich.WithSensitiveDataMasking(options =>
                    {
                        options.MaskingOperators.Clear();
                        options.MaskProperties.AddRange(maskProperties.Select(MaskProperty.WithDefaults));
                    })
                .WriteTo.Console(config.ConfigureLoggingWithEcsTextFormatter(serviceProvider))
                );
            config
                .WriteTo.Logger(lc => lc.Enrich.WithProperty("log_type", "secure")
                .WriteTo.Console(config.ConfigureSecuredLoggingWithEcsTextFormatter(serviceProvider))
                );
    }
}
