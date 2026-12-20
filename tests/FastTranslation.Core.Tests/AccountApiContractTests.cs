using System.Net;
using FastTranslation.Core.Account;
using FastTranslation.Core.Notes;
using Xunit;

namespace FastTranslation.Core.Tests;

public sealed class AccountApiContractTests
{
    [Fact]
    public async Task Server_quotes_reach_the_speech_gate_without_inferring_a_price_from_the_plan()
    {
        using var http = new HttpClient(new AccountHttpStub(HttpStatusCode.OK,
            """{"standardSpeechCharsPerSecond":50,"liveSpeechCharsPerSecond":150}"""));
        var account = new AccountApiClient(http, "https://api.example.com");
        var result = await account.GetUsageAsync("access-1", CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(50, result.Value!.StandardSpeechCharsPerSecond);
        Assert.Equal(150, result.Value.LiveSpeechCharsPerSecond);
    }

    [Theory]
    [InlineData("""{"newSpeechTerms":true,"liveSpeechCharsPerSecond":150}""")]
    [InlineData("""{"newSpeechTerms":true,"standardSpeechCharsPerSecond":50,"liveSpeechCharsPerSecond":0}""")]
    public async Task A_new_order_without_a_valid_quote_cannot_be_used_for_payment(string json)
    {
        using var http = new HttpClient(new AccountHttpStub(HttpStatusCode.OK, json));
        var account = new AccountApiClient(http, "https://api.example.com");

        var result = await account.GetCurrentOrderAsync("access-1", CancellationToken.None);

        Assert.Equal(AccountErrorCode.InvalidResponse, result.Error?.Code);
        Assert.Null(result.Value);
    }

    [Fact]
    public async Task Checkout_declares_support_and_displays_only_the_orders_own_terms()
    {
        var handler = new AccountHttpStub(HttpStatusCode.OK,
            """
            {"newSpeechTerms":true,"plan":"standard","cycle":"monthly","status":"pending_payment",
             "standardSpeechCharsPerSecond":37,"liveSpeechCharsPerSecond":150}
            """);
        using var http = new HttpClient(handler);
        var account = new AccountApiClient(http, "https://api.example.com");

        var result = await account.CreateOrderAsync("access-1", "standard", "monthly", CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.True(result.Value!.NewSpeechTerms);
        Assert.Equal(37, result.Value.StandardSpeechCharsPerSecond);
        Assert.Equal(150, result.Value.LiveSpeechCharsPerSecond);
        using var body = System.Text.Json.JsonDocument.Parse(handler.LastBody);
        Assert.Equal(2, body.RootElement.GetProperty("speechTermsVersion").GetInt32());

        await account.GetCurrentOrderAsync("access-1", CancellationToken.None);
        Assert.Equal("2", handler.LastSpeechTerms);
        await account.GetOrderAsync("access-1", result.Value.Id, CancellationToken.None);
        Assert.Equal("2", handler.LastSpeechTerms);
        await account.SubmitOrderAsync("access-1", result.Value.Id, "wechat", "5200000000001", CancellationToken.None);
        Assert.Equal("2", handler.LastSpeechTerms);
        await account.GetUsageAsync("access-1", CancellationToken.None);
        Assert.Null(handler.LastSpeechTerms);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"error":"subscription_required"}""", AccountErrorCode.AccountDisabled, AccountErrorCode.SubscriptionRequired)]
    [InlineData(HttpStatusCode.Forbidden, """{"error":"credentials_invalid"}""", AccountErrorCode.InvalidCredentials, AccountErrorCode.AccountDisabled)]
    [InlineData(HttpStatusCode.Unauthorized, """{"error":"kind_invalid"}""", AccountErrorCode.Unauthorized, AccountErrorCode.InvalidResponse)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"error":42}""", AccountErrorCode.RateLimited, AccountErrorCode.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, "[]", AccountErrorCode.Unauthorized, AccountErrorCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadGateway, "not json", AccountErrorCode.Server, AccountErrorCode.Server)]
    [InlineData(HttpStatusCode.OK, "null", AccountErrorCode.InvalidResponse, AccountErrorCode.InvalidResponse)]
    [InlineData(HttpStatusCode.OK, "{", AccountErrorCode.InvalidResponse, AccountErrorCode.InvalidResponse)]
    public async Task Each_client_maps_only_its_own_error_codes_before_falling_back_to_status(
        HttpStatusCode status, string body, AccountErrorCode accountError, AccountErrorCode notesError)
    {
        using var http = new HttpClient(new AccountHttpStub(status, body));
        var account = new AccountApiClient(http, "https://api.example.com");
        var notes = new NotesApiClient(http, "https://api.example.com");

        var profile = await account.GetProfileAsync("account-example", CancellationToken.None);
        var shelf = await notes.ListAsync("notes-example", null, null, 10, 0, CancellationToken.None);

        Assert.Equal(accountError, profile.Error?.Code);
        Assert.Equal(notesError, shelf.Error?.Code);
    }

    [Fact]
    public async Task Device_and_bearer_headers_remain_request_scoped_across_clients()
    {
        var handler = new AccountHttpStub(HttpStatusCode.OK, "{}");
        using var http = new HttpClient(handler);
        var account = new AccountApiClient(http, "https://api.example.com");
        var notes = new NotesApiClient(http, "https://api.example.com");

        await account.GetDevicesAsync("account-example", "  device-example  ", CancellationToken.None);
        Assert.Equal("device-example", handler.LastDeviceHeader);
        Assert.Equal("Bearer account-example", handler.LastAuthorization?.ToString());

        await notes.ListAsync("notes-example", null, null, 10, 0, CancellationToken.None);
        Assert.Null(handler.LastDeviceHeader);
        Assert.Equal("Bearer notes-example", handler.LastAuthorization?.ToString());

        await account.RequestVerificationCodeAsync("reader@example.com", CancellationToken.None);
        Assert.Null(handler.LastAuthorization);
        Assert.Null(handler.LastDeviceHeader);
        Assert.Equal("""{"email":"reader@example.com"}""", handler.LastBody);
    }
}
