using System.Net;
using System.Net.Http.Headers;

namespace FastTranslation.Core.Tests;

/// <summary>只在进程内记录请求并返回指定应答，避免账号和笔记的契约测试使用不同的传输替身。</summary>
internal sealed class AccountHttpStub(HttpStatusCode status, string body, Exception? failure = null) : HttpMessageHandler
{
    public Uri? LastUri { get; private set; }
    public string LastMethod { get; private set; } = string.Empty;
    public string LastBody { get; private set; } = string.Empty;
    public AuthenticationHeaderValue? LastAuthorization { get; private set; }
    public string? LastDeviceHeader { get; private set; }
    public string? LastSpeechTerms { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LastUri = request.RequestUri;
        LastMethod = request.Method.Method;
        LastAuthorization = request.Headers.Authorization;
        LastDeviceHeader = request.Headers.TryGetValues("X-FT-Device", out var deviceValues)
            ? deviceValues.FirstOrDefault()
            : null;
        LastSpeechTerms = request.Headers.TryGetValues("X-FT-Speech-Terms", out var terms) ? terms.Single() : null;
        LastBody = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);
        if (failure is not null) throw failure;
        return new HttpResponseMessage(status) { Content = new StringContent(body) };
    }
}
