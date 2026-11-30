using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using DeskTap.Core.Brightness;
using DeskTap.Core.Logging;
using DeskTap.Core.Monitors;
using DeskTap.Server.Auth;
using DeskTap.Server.Infra;
using DeskTap.Server.Pairing;

namespace DeskTap.Server.HttpApi;

/// <summary>
/// Kestrel HTTPS API：仅协议白名单路由（见 protocol/PROTOCOL.md §2.3）。
/// 认证采用中间件统一处理：匿名路由之外的请求全部先验签（HMAC-SHA256，防重放）。
/// </summary>
public sealed class ApiServer : IDisposable
{
    private readonly DeskTapHost _host;
    private WebApplication? _app;

    public int Port => _host.Settings.Port;

    public ApiServer(DeskTapHost host) => _host = host;

    public void Start()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.ListenAnyIP(Port, listen =>
            {
                listen.UseHttps(h => h.ServerCertificate = _host.Certs.ServerCertificate);
            });
            o.AddServerHeader = false;
            // P2-09：请求体上限 64KB——匿名攻击者无法用大请求占内存；协议请求体最大仅数 KB
            o.Limits.MaxRequestBodySize = 64 * 1024;
        });

        var app = builder.Build();

        // ---- 网络边界（N-17）：产品承诺「仅局域网」→ 代码级强制。
        // 仅允许私有网段/链路本地/环回来源；公网来源直接 403，不依赖防火墙单一防线。
        app.Use(async (ctx, next) =>
        {
            var remote = ctx.Connection.RemoteIpAddress;
            if (remote is null || !NetworkBoundary.IsAllowedRemote(remote))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(
                    ProtocolJson.Serialize(ApiEnvelope<object>.Fail(
                        "NETWORK_BOUNDARY", "请求来源不在允许的局域网网段")), ctx.RequestAborted);
                return;
            }
            await next();
        });

        // ---- 认证中间件：暂存请求体；匿名路由之外的请求全部验签 ----
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            var isAnonymous =
                path.StartsWith("/api/v1/pair/cert-fp", StringComparison.Ordinal) ||
                path.StartsWith("/api/v1/pair/complete", StringComparison.Ordinal);

            // 超限请求快速拒绝（413），不读入内存
            if (ctx.Request.ContentLength is > 64 * 1024)
            {
                ctx.Response.StatusCode = 413;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(
                    ProtocolJson.Serialize(ApiEnvelope<object>.Fail(
                        "PAYLOAD_TOO_LARGE", "请求体超过 64KB 上限")), ctx.RequestAborted);
                return;
            }

            // 所有带请求体的请求先读出并暂存（签名校验与端点解析共用）
            if (ctx.Request.ContentLength is > 0)
            {
                ctx.Request.EnableBuffering();
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                ctx.Items["DeskTap.Body"] = ms.ToArray();
                ctx.Request.Body.Position = 0;
            }

            if (!path.StartsWith("/api/v1", StringComparison.Ordinal) || isAnonymous)
            {
                await next();
                return;
            }

            var body = GetBody(ctx);
            var code = _host.Auth.Authenticate(ctx.Request.Headers["Authorization"], body);
            if (code != AuthCode.Ok)
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(
                    ProtocolJson.Serialize(ApiEnvelope<object>.Fail(
                        AuthCodeText.ToCode(code), AuthCodeText.ToMessage(code))),
                    ctx.RequestAborted);
                return;
            }

            await next();
        });

        // ---- 白名单路由（方法组必须转为 Delegate，否则 IResult 返回值会被 RequestDelegate 丢弃）----
        app.MapGet("/api/v1/pair/cert-fp", (Delegate)GetCertFp);
        app.MapPost("/api/v1/pair/complete", (Delegate)PostPairComplete);
        app.MapGet("/api/v1/status", (Delegate)GetStatus);
        app.MapPost("/api/v1/desktop", (Delegate)PostDesktop);
        app.MapPost("/api/v1/brightness", (Delegate)PostBrightness);
        app.MapPost("/api/v1/audio", (Delegate)PostAudio);
        app.MapPost("/api/v1/privacy", (Delegate)PostPrivacy);

        _app = app;
        // P1-07：同步等待绑定完成——端口被占用/证书不可用时立刻抛错，
        // 绝不允许「启动失败但打印已监听、托盘显示就绪」的静默失败。
        try
        {
            // Windows 允许 Kestrel 与设置了 SO_REUSEADDR 的进程重复绑定同一端口，
            // 会出现「显示已监听但请求被其他程序接走」。先做一次独占探测，
            // 把端口冲突在启动阶段如实暴露。
            var probe = new TcpListener(IPAddress.Any, Port) { ExclusiveAddressUse = true };
            try
            {
                probe.Start();
            }
            finally
            {
                try { probe.Stop(); } catch { }
            }

            app.StartAsync().Wait(TimeSpan.FromSeconds(15));
            if (!app.Lifetime.ApplicationStarted.IsCancellationRequested)
                throw new InvalidOperationException("HTTPS API 在 15 秒内未完成启动");
        }
        catch (Exception ex)
        {
            var reason = ex.InnerException?.Message ?? ex.Message;
            try { app.DisposeAsync().AsTask().Wait(3000); } catch { }
            _app = null;
            throw new InvalidOperationException(
                $"HTTPS API 启动失败（端口 {Port}）：{reason}。常见原因：端口被其他程序占用，请在控制台修改端口后重启。", ex);
        }

        Log.Info($"HTTPS API 已监听 0.0.0.0:{Port}");

        // 运行期意外终止也要留痕（不吞异常）
        var lifetime = app.Lifetime;
        lifetime.ApplicationStopped.Register(() =>
            Log.Info("HTTPS API 已停止"));
    }

    // ============ 端点（显式方法，返回 IResult 由框架执行）============

    private IResult GetCertFp() =>
        Results.Json(ApiEnvelope<CertFpResponse>.Success(new CertFpResponse(
            1, _host.Identity.MachineId, _host.DisplayName,
            _host.Certs.FingerprintHex, "windows",
            _host.Devices.GetAll().Count > 0,
            _host.Identity.MachineName, DeskTapHost.AgentVersion)), ProtocolJson.Options);

    private async Task<IResult> PostPairComplete(HttpContext ctx)
    {
        var req = ParseBody<PairCompleteRequest>(GetBody(ctx));
        if (req is null)
            return Error(400, "INVALID_PARAM", "请求体格式错误");

        var remoteIp = ctx.Connection.RemoteIpAddress?.MapToIPv4()?.ToString()
                       ?? ctx.Connection.RemoteIpAddress?.ToString();
        var (apiKey, status) = await _host.Pairing.CompleteAsync(
            req.Token, req.Code, req.DeviceId, req.DeviceName, remoteIp);
        if (apiKey is null)
        {
            return status switch
            {
                PairCompleteStatus.TokenInvalid => Error(403, "PAIRING_TOKEN_INVALID", "配对令牌无效"),
                PairCompleteStatus.TokenExpired => Error(403, "PAIRING_TOKEN_EXPIRED", "配对令牌已过期，请在电脑端重新生成"),
                PairCompleteStatus.TokenUsed => Error(403, "PAIRING_TOKEN_USED", "配对令牌已被使用"),
                PairCompleteStatus.RateLimited => Error(403, "PAIRING_RATE_LIMITED", "配对错误次数过多，令牌已作废，请在电脑端重新生成"),
                PairCompleteStatus.Denied => Error(403, "PAIRING_DENIED", "电脑端拒绝或未在时限内确认"),
                _ => Error(500, "INTERNAL_ERROR", "配对失败"),
            };
        }
        return Results.Json(ApiEnvelope<PairCompleteResponse>.Success(
            new PairCompleteResponse(apiKey, _host.DisplayName, _host.Identity.MachineId,
                _host.Identity.MachineName, 1)),
            ProtocolJson.Options);
    }

    private IResult GetStatus() =>
        Results.Json(ApiEnvelope<StatusResponse>.Success(_host.BuildStatus()), ProtocolJson.Options);

    private IResult PostDesktop(HttpContext ctx)
    {
        var req = ParseBody<DesktopRequest>(GetBody(ctx));
        if (req is null || req.Action is not ("show" or "restore" or "toggle"))
            return Error(400, "INVALID_PARAM", "action 必须为 show / restore / toggle");

        var result = _host.DesktopAction(req.Action);
        // 硬失败 → 失败信封；部分成功（记录已保留可重试）→ 200 + outcome=partial_success + pending，
        // 保证客户端能区分「部分完成可重试」与「彻底失败」（跨端语义一致）
        if (!result.Success && result.Outcome != DeskTap.Core.Brightness.OperationOutcomes.PartialSuccess)
            return Error(500, "DESKTOP_ACTION_FAILED", result.Error ?? "桌面指令失败");
        return Results.Json(ApiEnvelope<DesktopResponseData>.Success(
            new DesktopResponseData(result.Action, result.Success, result.DesktopVisible,
                result.Outcome, result.Pending, result.Error)), ProtocolJson.Options);
    }

    private IResult PostBrightness(HttpContext ctx)
    {
        var req = ParseBody<BrightnessRequest>(GetBody(ctx));
        if (req is null || string.IsNullOrWhiteSpace(req.Action))
            return Error(400, "INVALID_PARAM", "缺少 action");

        try
        {
            BrightnessResponseData result;
            if (req.Action == "get")
            {
                result = MakeGetResponse();
            }
            else
            {
                var batch = req.Action switch
                {
                    "set" => req.Value is null || req.Target is null
                        ? null
                        : _host.Brightness.Set(req.Target, req.Value.Value),
                    "minimum" => _host.Brightness.SetMinimum(),
                    "restore" => _host.Brightness.RestoreOriginal(),
                    _ => null,
                };
                if (batch is null)
                    return Error(400, "INVALID_PARAM", "action/target/value 组合不合法");
                result = MapBatch(batch);
            }
            return Results.Json(ApiEnvelope<BrightnessResponseData>.Success(result), ProtocolJson.Options);
        }
        catch (KeyNotFoundException)
        {
            return Error(404, "MONITOR_NOT_FOUND", "指定的显示器不存在");
        }
        catch (ArgumentOutOfRangeException)
        {
            return Error(400, "INVALID_PARAM", "亮度取值范围 0-100");
        }
    }

    private IResult PostPrivacy(HttpContext ctx)
    {
        var req = ParseBody<PrivacyRequest>(GetBody(ctx));
        if (req is null || req.Action is not ("enter" or "exit"))
            return Error(400, "INVALID_PARAM", "action 必须为 enter / exit");

        if (req.Action == "enter")
        {
            var enter = _host.Privacy.Enter();
            // N-09：未达到 active = 关键目标未实现 → 失败信封（HTTP 500），
            // 绝不允许客户端把 200/ok=true 解读为「隐私模式已开启」
            if (enter.State != "active")
                return Error(500, "PRIVACY_ENTER_FAILED",
                    "隐私模式未能开启" +
                    (string.IsNullOrEmpty(enter.Results.FirstOrDefault(r => !r.Success)?.Message)
                        ? "（请检查电脑端日志）"
                        : $"：{enter.Results.First(r => !r.Success).Message}"));
            return Results.Json(ApiEnvelope<PrivacyEnterData>.Success(new PrivacyEnterData(
                enter.State, enter.BrightnessSaved, enter.DesktopShown,
                MapResults(enter.Results), enter.PartialFailure, enter.Outcome,
                enter.DesktopFullyHidden,
                enter.Audio is null ? null : MapAudio(enter.Audio))), ProtocolJson.Options);
        }

        var exit = _host.Privacy.Exit();
        return Results.Json(ApiEnvelope<PrivacyExitData>.Success(new PrivacyExitData(
            exit.State, exit.BrightnessRestored, exit.WindowsRestored,
            MapResults(exit.Results), exit.PartialFailure, exit.Outcome,
            exit.WindowsPending,
            exit.Audio is null ? null : MapAudio(exit.Audio))), ProtocolJson.Options);
    }

    /// <summary>系统音量（v1.2.0）：业务失败使用 200 + outcome=failed，客户端逐台展示原因。</summary>
    private IResult PostAudio(HttpContext ctx)
    {
        var req = ParseBody<AudioRequest>(GetBody(ctx));
        if (req is null || req.Action is not ("get" or "set" or "mute" or "unmute" or "minimum" or "restore"))
            return Error(400, "INVALID_PARAM", "action 必须为 get / set / mute / unmute / minimum / restore");
        if (req.Action == "set" && req.Volume is null)
            return Error(400, "INVALID_PARAM", "set 需要 volume（0-100）");
        if (req.Volume is < 0 or > 100)
            return Error(400, "INVALID_PARAM", "音量取值范围 0-100");

        try
        {
            var result = _host.AudioAction(req.Action, req.Volume);
            return Results.Json(ApiEnvelope<AudioResponseData>.Success(MapAudio(result)), ProtocolJson.Options);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return Error(400, "INVALID_PARAM", ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error("音频操作失败", ex);
            return Error(500, "INTERNAL_ERROR", "音频操作失败：" + ex.Message);
        }
    }

    // ============ 辅助 ============

    private BrightnessResponseData MapBatch(BrightnessBatchResult batch) =>
        new(
            batch.Results.Select(r => new BrightnessResultDto(
                r.Id, r.Name, r.Success, r.Current, r.Method, r.Previous, r.Message, r.Verified)).ToList(),
            batch.PartialFailure,
            batch.OriginalSaved,
            batch.RestoreAvailable,
            batch.Outcome);

    private BrightnessResponseData MakeGetResponse()
    {
        var results = new List<BrightnessResultDto>();
        foreach (var (info, reading) in _host.Brightness.GetStatus())
        {
            results.Add(new BrightnessResultDto(
                info.Id, info.Name, info.Supported,
                reading?.Current,
                info.Method switch
                {
                    BrightnessMethod.Ddc => "ddc",
                    BrightnessMethod.Wmi => "wmi",
                    BrightnessMethod.Software => "software",
                    _ => "none",
                }));
        }
        return new BrightnessResponseData(
            results, PartialFailure: false, OriginalSaved: false,
            RestoreAvailable: _host.Brightness.IsRestoreAvailable(),
            Outcome: DeskTap.Core.Brightness.OperationOutcomes.Success);
    }

    private static IReadOnlyList<BrightnessResultDto> MapResults(
        IReadOnlyList<MonitorBrightnessResult> results) =>
        results.Select(r => new BrightnessResultDto(
            r.Id, r.Name, r.Success, r.Current, r.Method, r.Previous, r.Message, r.Verified)).ToList();

    private static AudioResponseData MapAudio(DeskTap.Core.Audio.AudioOperationResult r) =>
        new(r.Action, r.EndpointId, r.EndpointName, r.Available, r.Success, r.Verified,
            r.Volume, r.Muted, r.PreviousVolume, r.PreviousMuted,
            r.OriginalSaved, r.RestoreAvailable, r.Outcome, r.Message, r.StoreFault);

    private static byte[] GetBody(HttpContext ctx) =>
        ctx.Items.TryGetValue("DeskTap.Body", out var v) && v is byte[] b ? b : Array.Empty<byte>();

    private static T? ParseBody<T>(byte[] body) where T : class
    {
        if (body.Length == 0) return null;
        try
        {
            return ProtocolJson.Deserialize<T>(System.Text.Encoding.UTF8.GetString(body));
        }
        catch
        {
            return null;
        }
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Json(ApiEnvelope<object>.Fail(code, message), ProtocolJson.Options, statusCode: status);

    public void Dispose()
    {
        try { _app?.StopAsync().Wait(3000); } catch { }
        try { _app?.DisposeAsync().AsTask().Wait(3000); } catch { }
    }
}
