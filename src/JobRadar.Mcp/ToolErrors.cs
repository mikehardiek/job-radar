using JobRadar.App.Applications;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace JobRadar.Mcp;

/// <summary>
/// Turns what a tool body throws into what Claude sees. The SDK shows only <see cref="McpException"/> messages (anything
/// else becomes a generic error), so the service's own refusals are rethrown as one; anything unexpected is logged to
/// stderr and reported without details.
/// </summary>
public static class ToolErrors
{
    /// <summary>The number <c>ApplicationService</c> throws when its application lock times out.</summary>
    public const int LockTimeoutNumber = 50001;

    public const string Busy = "The application is busy. Try again.";
    public const string Internal = "Internal error. See the Job Radar MCP log.";

    public static async Task<T> RunAsync<T>(Func<Task<T>> body, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // The client cancelled the call; the SDK handles it.
            throw;
        }
        catch (ArgumentException e)
        {
            throw new McpException(WithoutParameter(e), e);
        }
        catch (KeyNotFoundException e)
        {
            throw new McpException(e.Message, e);
        }
        catch (TrackerRuleException e)
        {
            throw new McpException(e.Message, e);
        }
        catch (SqlException e) when (e.Number == LockTimeoutNumber)
        {
            log.LogWarning("A tool call timed out waiting for the application lock.");
            throw new McpException(Busy, e);
        }
        catch (Exception e)
        {
            log.LogError(e, "A tool call failed unexpectedly.");
            throw new McpException(Internal, e);
        }
    }

    /// <summary>The message without the " (Parameter 'name')" that <see cref="ArgumentException.Message"/> appends.</summary>
    private static string WithoutParameter(ArgumentException e)
    {
        var message = e.Message;
        if (e.ParamName is not null)
        {
            var suffix = $" (Parameter '{e.ParamName}')";
            var at = message.IndexOf(suffix, StringComparison.Ordinal);
            if (at >= 0)
            {
                message = message.Remove(at, suffix.Length);
            }
        }

        return message;
    }
}
