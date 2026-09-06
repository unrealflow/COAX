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
        // caller 身份由 token 类别决定（鉴权中间件已把 AuthCategory/workerId 写入
        // HttpContext.Items）。请求头只能作提示，缺省不再默认 primary —— 否则 worker
        // 派生 token 的调用方省略 X-ChatACP-Caller 即可冒充 primary 提权。
        var category = ctx.Items.TryGetValue(AuthCheck.ItemCategory, out var catObj) && catObj is AuthCategory c
            ? c : AuthCategory.None;
        var authWorkerId = ctx.Items.TryGetValue(AuthCheck.ItemWorkerId, out var widObj) ? widObj as string : null;
        string callerRole;
        string? callerWorkerId;
        string? hubWorkspace = null;
        if (category == AuthCategory.Worker && !string.IsNullOrEmpty(authWorkerId))
        {
            callerWorkerId = authWorkerId;
            if (_workers.RoleOfWork(authWorkerId) == "hub")
            {
                // hub（专属 Primary 会话）经 workers MCP 的调用升级为 primary 语义：
                // run_workflow / full 工具面 / notify primary 对 hub 放行；
                // workspace 取 hub 归属（MCP 脚本不带 X-ChatACP-Workspace）。
                callerRole = "primary";
                callerWorkerId = null;
                hubWorkspace = _workers.WorkspaceIdOfWork(authWorkerId);
            }
            else
            {
                callerRole = "worker";
            }
        }
        else
        {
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
    /// <summary>
    /// 鉴权中间件：/api/* 与 /tool 需要 Bearer（主 token 或 per-worker 派生 token）。
    /// 鉴权结果（AuthCategory + 绑定 workerId）写入 HttpContext.Items 供端点做角色判定。
    /// </summary>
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
                var auth = AuthCheck.Authenticate(authHeader, runtime.Token, runtime.Secret,
                    string.IsNullOrEmpty(workerId) ? null : workerId);
                if (auth.Category == AuthCategory.None)
                {
                    await Reject(ctx).ConfigureAwait(false);
                    return;
                }
                // 派生 token（agent 进程）只允许 /tool：/api/* 面向面板/CLI，其中
                // shutdown / fs.list_dir / workspaces.register 等方法必须主 token 专属，
                // 否则任意 agent 进程可关停服务、全盘枚举目录、持久化注册工作区。
                if (auth.Category == AuthCategory.Worker && path.StartsWith("/api", StringComparison.Ordinal))
                {
                    await Reject(ctx, "derived worker token is not valid for /api").ConfigureAwait(false);
                    return;
                }
                ctx.Items[AuthCheck.ItemCategory] = auth.Category;
                ctx.Items[AuthCheck.ItemWorkerId] = auth.WorkerId;
            }
            await next().ConfigureAwait(false);
        });
    }

    private static async Task Reject(HttpContext ctx, string? message = null)
    {
        ctx.Response.StatusCode = 401;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(
            JsonSerializer.Serialize(new { ok = false, error = new { code = ErrorCodes.Unauthorized, message = message ?? "bearer token required" } }))
            .ConfigureAwait(false);
    }
}
