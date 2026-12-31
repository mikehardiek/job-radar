using HotChocolate;
using HotChocolate.AspNetCore;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using JobRadar.Api.GraphQL.Types;

namespace JobRadar.Api.GraphQL;

/// <summary>
/// The GraphQL server (Hot Chocolate) over the app services, with the limits of plan decision A10: POST over HTTP only (no GET,
/// no multipart, no websockets, so no subscriptions), no request or variable batching, introspection only for a signed-in user,
/// execution depth at most 8, pages of at most 100, cost analysis on, requests of at most 1 MB (files go over REST).
/// </summary>
public static class GraphQLSetup
{
    public const string Path = "/graphql";
    public const int MaxRequestBytes = 1024 * 1024;
    public const int MaxDepth = 8;
    public const int MaxPageSize = 100;
    public const int DefaultPageSize = 25;

    public static IRequestExecutorBuilder Add(IServiceCollection services)
        => services
            .AddGraphQLServer(maxAllowedRequestSize: MaxRequestBytes)
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .AddType<ApplicationDetailType>()
            .AddType<RoundSummaryType>()
            .AddErrorFilter<ErrorFilter>()
            .ModifyServerOptions(o =>
            {
                o.EnableGetRequests = false;
                o.EnableMultipartRequests = false;
                o.EnableSchemaRequests = false;
                o.EnableQueryRequests = false;
                o.Batching = AllowedBatching.None;
                o.Tool.Enable = false;
            })
            .ModifyRequestOptions(o => o.IncludeExceptionDetails = false)
            .ModifyPagingOptions(o =>
            {
                o.MaxPageSize = MaxPageSize;
                o.DefaultPageSize = DefaultPageSize;
                o.IncludeTotalCount = false;
                o.AllowBackwardPagination = false;
            })
            .ModifyCostOptions(o => o.EnforceCostLimits = true)
            .AddMaxExecutionDepthRule(MaxDepth, skipIntrospectionFields: false)
            // Off for everyone, then allowed per request for a signed-in user (the endpoint already refuses anyone else).
            .DisableIntrospection()
            .AddHttpRequestInterceptor((context, _, request, _) =>
            {
                if (context.User.Identity?.IsAuthenticated == true)
                {
                    request.AllowIntrospection();
                }

                return ValueTask.CompletedTask;
            });

    /// <summary>The schema as SDL with <c>\n</c> line ends and a final newline, as committed in <c>web/schema.graphql</c>.</summary>
    public static string PrintSdl(ISchemaDefinition schema) => schema.ToString()!.ReplaceLineEndings("\n").TrimEnd('\n') + "\n";
}
