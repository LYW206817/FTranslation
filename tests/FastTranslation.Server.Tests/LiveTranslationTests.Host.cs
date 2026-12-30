using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public abstract partial class LiveTranslationTestBase(LiveTranslationTestBase.SpeechHost fixture)
    : IClassFixture<LiveTranslationTestBase.SpeechHost>
{
    private protected Task<LiveFactory> FreshFactoryAsync() => fixture.NextAsync();

    // xUnit 在同一类内串行，三个类各用一份宿主。只有默认配置、按账号隔离的协议用例可复用。
    // 预算、全库断言、结算、故障注入和特殊配置仍显式 new LiveFactory()。
    public sealed class SpeechHost : IDisposable
    {
        private readonly RequestTracker _requests = new();
        private LiveFactory? _factory;

        internal async Task<LiveFactory> NextAsync()
        {
            if (_factory is null)
            {
                _factory = new LiveFactory
                {
                    ConfigureTrial = builder => builder.ConfigureTestServices(services =>
                        services.AddSingleton<IStartupFilter>(_requests)),
                };
            }
            else
            {
                await _requests.DrainAsync();
                _factory.ResetSession();
            }
            return _factory;
        }

        public void Dispose() => _factory?.Dispose();
    }

    // 客户端收到 finished 时服务端仍可能在收尾。等整个请求管线退出后再更换套接字和上游响应。
    private sealed class RequestTracker : IStartupFilter
    {
        private readonly Lock _lock = new();
        private int _count;
        private TaskCompletionSource? _idle;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, invoke) =>
            {
                lock (_lock)
                {
                    if (_count++ == 0) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                try
                {
                    await invoke(context);
                }
                finally
                {
                    lock (_lock)
                    {
                        if (--_count == 0) _idle!.TrySetResult();
                    }
                }
            });
            next(app);
        };

        internal Task DrainAsync()
        {
            lock (_lock)
            {
                return _idle?.Task.WaitAsync(TimeSpan.FromSeconds(8)) ?? Task.CompletedTask;
            }
        }
    }
}
