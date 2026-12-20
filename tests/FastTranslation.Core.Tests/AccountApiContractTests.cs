using System.Net;
using FastTranslation.Core.Account;
using FastTranslation.Core.Notes;
using Xunit;

namespace FastTranslation.Core.Tests;

public sealed class AccountApiContractTests
{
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
