using System.Text.Json;
using System.Text.Json.Nodes;
using ChatACP.WorkerServer.Core;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer;

/// <summary>POST /tool — workers MCP 兼容面（设计文档 §8.4）。鉴权/头注入已在中间件完成。</summary>
public sealed class ToolEndpoint
{
    private readonly WorkerService _workers;

    public ToolEndpoint(WorkerService workers) => _workers = workers;

    public async Task<IResult> HandleAsync(HttpContext ctx)
    {
        WorkersToolArgs? args;
        try
        {
            args = await ctx.Request.ReadFromJsonAsync<WorkersToolArgs>(ApiJson.Options).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return Results.Json(new WorkersToolResult
            {
                Ok = false,
                Mode = "",
                Error = new WorkersToolError { Code = ErrorCodes.BadJson, Message = "request body is not valid JSON" },
            }, statusCode: 400);
        }

        args ??= new WorkersToolArgs();
        // caller 身份只信任请求头（永不信任 body）
        var callerRole = ctx.Request.Headers["X-ChatACP-Caller"].ToString() is { Length: > 0 } r ? r : "primary";
        var callerWorkerId = ctx.Request.Headers["X-ChatACP-Worker-Id"].ToString() is { Length: > 0 } w ? w : null;
        // hub（专属 Primary 会话）经 workers MCP 的调用升级为 primary 语义：
        // 派生 token 已由鉴权中间件校验（HMAC(secret, hubWorkerId)，仅 hub 进程持有），
        // 这里只做角色翻转 —— run_workflow / full 工具面 / notify primary 对 hub 放行。
        // workspace 取 hub 归属（MCP 脚本不带 X-ChatACP-Workspace）。
        string? hubWorkspace = null;
        if (callerRole == "worker" &&
            !string.IsNullOrEmpty(callerWorkerId) &&
            _workers.RoleOfWork(callerWorkerId) == "hub")
        {
            hubWorkspace = _workers.WorkspaceIdOfWork(callerWorkerId);
            callerRole = "primary";
            callerWorkerId = null;
        }
        var caller = new ToolCallerContext
        {
            CallerRole = callerRole,
            CallerWorkerId = callerWorkerId,
            CallerChannel = "mcp",
            WorkspaceId = ctx.Request.Headers["X-ChatACP-Workspace"].ToString() is { Length: > 0 } ws ? ws : hubWorkspace,
        };
        args.CallerRole = caller.CallerRole;
        args.CallerWorkerId = caller.CallerWorkerId;
        args.CallerChannel = caller.CallerChannel;

        WorkersToolResult result;
        try
        {
            result = await _workers.HandleWorkersToolAsync(args, caller).ConfigureAwait(false);
        }
        catch (WorkerServerException ex)
        {
            result = new WorkersToolResult { Ok = false, Mode = args.Mode ?? "", Error = new WorkersToolError { Code = ex.Code, Message = ex.Message } };
        }
        catch (Exception ex)
        {
            result = new WorkersToolResult { Ok = false, Mode = args.Mode ?? "", Error = new WorkersToolError { Code = ErrorCodes.Internal, Message = ex.Message } };
        }

        var status = result.Ok ? 200 : result.Error?.Code switch
        {
            ErrorCodes.Unauthorized or ErrorCodes.BadJson => 401,
            ErrorCodes.WorkerNotFound or ErrorCodes.SessionNotFound or ErrorCodes.NotFound => 404,
            _ => 200, // 业务错误一律 200 + envelope（dsh 语义）
        };
        return Results.Json(result, statusCode: status);
    }
}

public static class ToolEndpointExtensions
{
    /// <summary>鉴权中间件：/api/* 与 /tool 需要 Bearer（主 token 或 per-worker 派生 token）。</summary>
    public static void UseWorkerServerAuth(this IApplicationBuilder app, RuntimeState runtime)
    {
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            var needsAuth = path.StartsWith("/api", StringComparison.Ordinal) || path.StartsWith("/tool", StringComparison.Ordinal);
            if (needsAuth)
            {
                var tokenQuery = ctx.Request.Query["access_token"].ToString();
                var authHeader = ctx.Request.Headers.Authorization.ToString();
                if (string.IsNullOrEmpty(authHeader) && !string.IsNullOrEmpty(tokenQuery))
                    authHeader = $"Bearer {tokenQuery}";
                var workerId = ctx.Request.Headers["X-ChatACP-Worker-Id"].ToString();
                var callerIsWorker = ctx.Request.Headers["X-ChatACP-Caller"].ToString() == "worker";
                if (!AuthCheck.IsValid(authHeader, runtime.Token, runtime.Secret,
                        string.IsNullOrEmpty(workerId) ? null : workerId, callerIsWorker))
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(
                        JsonSerializer.Serialize(new { ok = false, error = new { code = ErrorCodes.Unauthorized, message = "bearer token required" } }))
                        .ConfigureAwait(false);
                    return;
                }
            }
            await next().ConfigureAwait(false);
        });
    }
}
