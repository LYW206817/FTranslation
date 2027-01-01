using System.Globalization;
using System.Threading.RateLimiting;

namespace FastTranslation.Server.Api;

/// <summary>
/// 认证与管理接口上按 IP 的固定窗口限流。额度执行绝不能按 IP 做键，
/// 否则校园/企业 NAT 会误伤真实用户（设计 §7.4）——额度改为按账号和按设备计。
/// </summary>
public static class RateLimiting
{
    private const int SiteRequestsPerMinute = 120;

    public const string AuthPolicy = "auth";
    public const string SitePolicy = "site";
    public const string ExtensionPolicy = "extension";
    public const string DistributionPolicy = "distribution";
    public const string AdminPolicy = "admin";
    public const string AdminPresencePolicy = "admin-presence";
    public const string AdminPresenceStreamPolicy = "admin-presence-stream";
    public const string HostHealthPolicy = "admin-host-health";
    public const string ConsoleReadPolicy = "admin-console-read";

    public static IServiceCollection AddRateLimitingPolicies(this IServiceCollection services)
    {
        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.AddPolicy(AuthPolicy, context =>
            {
                var configured = context.RequestServices.GetRequiredService<ServerOptions>().AuthRequestsPerMinute;
                return IpPartition(context, configured > 0 ? configured : 20);
            });

            options.AddPolicy(AdminPolicy, AdminPartition);
            // 官网匿名事件单独限流，避免频繁刷新占用登录或管理操作的配额。
            options.AddPolicy(SitePolicy, context => IpPartition(context, SiteRequestsPerMinute));
            options.AddPolicy(ExtensionPolicy, context => IpPartition(context, SiteRequestsPerMinute));
            options.AddPolicy(DistributionPolicy, context => IpPartition(context, SiteRequestsPerMinute));
            // v225：自动人数轮询仍按 IP 限流，但不能用掉查询账号和处理订单的额度。
            options.AddPolicy(AdminPresencePolicy, AdminPartition);
            options.AddPolicy(AdminPresenceStreamPolicy, AdminPartition);
            options.AddPolicy(HostHealthPolicy, AdminPartition);
            // 搜索和列表翻页有独立的只读预算，不能耗尽审核订单的额度。
            options.AddPolicy(ConsoleReadPolicy, AdminPartition);
        });
    }

    private static RateLimitPartition<string> AdminPartition(HttpContext context)
    {
        var configured = context.RequestServices.GetRequiredService<ServerOptions>().AdminRequestsPerMinute;
        return IpPartition(context, configured > 0 ? configured : 20);
    }

    private static RateLimitPartition<string> IpPartition(HttpContext context, int permitLimit)
    {
        var key = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        });
    }

    public static string RetryAfterHeader(int seconds)
        => seconds.ToString(CultureInfo.InvariantCulture);
}
