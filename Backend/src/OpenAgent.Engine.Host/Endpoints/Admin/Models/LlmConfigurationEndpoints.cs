using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Models;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Config;
using OpenAgent.Engine.Host.Endpoints;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Hosting.Errors;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Models;

internal static class LlmConfigurationEndpoints
{
    private const string AdminLlmTag = "Admin LLM";

    internal static void MapLlmConfigurationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/llm", ListModelsAsync)
            .WithName("ListLlmProfiles")
            .WithTags(AdminLlmTag);

        group.MapGet("/llm/{id}", GetModelAsync)
            .WithName("GetLlmProfile")
            .WithTags(AdminLlmTag);

        group.MapPut("/llm/{id}", SaveModelAsync)
            .WithName("SaveLlmProfile")
            .WithTags(AdminLlmTag);

        group.MapDelete("/llm/{id}", DeleteModelAsync)
            .WithName("DeleteLlmProfile")
            .WithTags(AdminLlmTag);

        group.MapPost("/llm/test-connection", TestModelAsync)
            .WithName("TestLlmConnection")
            .WithTags(AdminLlmTag);
    }

    private static async Task<Results<Ok<IReadOnlyList<LlmProviderProfile>>, ProblemHttpResult>> ListModelsAsync(
        [FromServices] ConfigurationService configuration,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<LlmProviderProfile> profiles = await configuration
            .ListAsync(RequireTenant(context), cancellationToken)
            .ConfigureAwait(false);
        IReadOnlyList<LlmProviderProfile> redacted = profiles
            .Select(ConfigurationRedactor.RedactLlm).ToList();
        return TypedResults.Ok(redacted);
    }

    private static async Task<Results<Ok<LlmProviderProfile>, ProblemHttpResult>> GetModelAsync(
        string id,
        [FromServices] ConfigurationService configuration,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        LlmProviderProfile? profile = await configuration
            .GetAsync(RequireTenant(context), id, cancellationToken)
            .ConfigureAwait(false);
        return profile == null
            ? LlmProfileNotFound(context, id)
            : TypedResults.Ok(ConfigurationRedactor.RedactLlm(profile));
    }

    private static async Task<Results<Ok<LlmProviderProfile>, ProblemHttpResult>> SaveModelAsync(
        string id,
        [FromQuery] bool? createOnly,
        [FromBody] LlmProviderProfile profile,
        [FromServices] ConfigurationService configuration,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(profile.Name)
            || string.IsNullOrWhiteSpace(profile.Endpoint)
            || string.IsNullOrWhiteSpace(profile.ModelId)
            || profile.ContextTokens < 0 || (!profile.Format.IsImageGeneration() && profile.ContextTokens == 0)
            || !Enum.IsDefined(profile.Modality) || !Enum.IsDefined(profile.Format))
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid(
                "LLM requires id, name, endpoint and modelId. Chat models require a positive contextTokens value.", context));
        }
        if (profile.Format == ApiFormat.OpenAIImages && !OpenAIImagesEndpoint.TryGetBaseUrl(profile.Endpoint, out _))
            return InvalidImageEndpoint(context);

        if (createOnly == true)
        {
            LlmProviderProfile? created = await configuration.TryCreateLlmAsync(id, profile, RequireTenant(context), cancellationToken)
                .ConfigureAwait(false);
            return created == null
                ? TypedResults.Problem(AgentProblemDetails.Conflict("模型配置 ID 已存在，请更换 ID 或编辑已有配置。", context))
                : TypedResults.Ok(ConfigurationRedactor.RedactLlm(created));
        }

        profile.Id = id;
        try
        {
            LlmProviderProfile saved = await configuration
                .SaveLlmAsync(profile, RequireTenant(context), cancellationToken)
                .ConfigureAwait(false);
            return TypedResults.Ok(ConfigurationRedactor.RedactLlm(saved));
        }
        catch (AgentException error) when (error.ErrorCode == AgentErrorCode.InvalidRequest)
        {
            return TypedResults.Problem(AgentProblemDetails.Invalid(error.Message, context));
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteModelAsync(
        string id,
        [FromServices] ConfigurationService configuration,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        return await configuration.DeleteLlmAsync(id, RequireTenant(context), cancellationToken).ConfigureAwait(false)
            ? TypedResults.NoContent()
            : LlmProfileNotFound(context, id);
    }

    private static async Task<Results<Ok<LlmConnectionTestResult>, ProblemHttpResult>> TestModelAsync(
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] ConfigurationService configuration,
        [FromBody] LlmProviderProfile profile,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(profile.Id)
            && ConfigurationService.IsKeyPlaceholder(profile.ApiKey))
        {
            LlmProviderProfile? stored = await configuration.GetAsync(
                RequireTenant(context),
                profile.Id,
                cancellationToken).ConfigureAwait(false);
            if (stored != null)
            {
                if (!ConfigurationService.CanReuseLlmKey(stored, profile))
                    return TypedResults.Problem(AgentProblemDetails.Invalid(ConfigurationService.EndpointKeyError, context));
                profile.ApiKey = stored.ApiKey;
            }
        }
        string traceId = context.GetAgentRequest().TraceId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(profile.Endpoint))
        {
            return TypedResults.Ok(new LlmConnectionTestResult
            {
                ModelId = profile.ModelId,
                Error = "LLM endpoint is required.",
                TraceId = traceId
            });
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            string endpoint = profile.Endpoint.TrimEnd('/');
            if (profile.Format == ApiFormat.OpenAIImages)
            {
                if (!OpenAIImagesEndpoint.TryGetBaseUrl(profile.Endpoint, out string? baseUrl))
                    return InvalidImageEndpoint(context);
                // 探测只列出模型，不触发收费生图。
                endpoint = baseUrl + "/models";
            }
            else if (!endpoint.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                endpoint += "/models";
            using HttpRequestMessage httpRequest = new(HttpMethod.Get, endpoint);
            if (!string.IsNullOrWhiteSpace(profile.ApiKey) && !profile.ApiKey.StartsWith("***", StringComparison.Ordinal))
            {
                if (profile.Format == ApiFormat.AnthropicMessages)
                {
                    httpRequest.Headers.TryAddWithoutValidation("x-api-key", profile.ApiKey);
                    httpRequest.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }
                else
                {
                    httpRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", profile.ApiKey);
                }
            }

            using HttpResponseMessage response = await httpClientFactory
                .CreateClient(ConfigurationProbeClient.Name)
                .SendAsync(httpRequest, cancellationToken)
                .ConfigureAwait(false);
            stopwatch.Stop();
            return TypedResults.Ok(new LlmConnectionTestResult
            {
                Success = response.IsSuccessStatusCode,
                Connected = true,
                StatusCode = (int)response.StatusCode,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                ModelId = profile.ModelId,
                Error = response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                TraceId = traceId
            });
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            stopwatch.Stop();
            return TypedResults.Ok(new LlmConnectionTestResult
            {
                Success = false,
                Connected = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                ModelId = profile.ModelId,
                Error = exception.Message,
                TraceId = traceId
            });
        }
    }

    private static ProblemHttpResult InvalidImageEndpoint(HttpContext context) =>
        TypedResults.Problem(AgentProblemDetails.Invalid(
            "请填写 HTTP(S) 图片生成服务地址，不要包含用户信息、查询参数或片段。", context));

    private static ProblemHttpResult LlmProfileNotFound(HttpContext context, string id) =>
        TypedResults.Problem(AgentProblemDetails.NotFound($"LLM profile '{id}' was not found.", context));

    private static string RequireTenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
