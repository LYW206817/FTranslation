using System.Net;
using System.Net.Http.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Domain;
using FastTranslation.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class OrderReceiptTests
{
    [Fact]
    public async Task Confirm_rejects_invalid_or_unauthorized_classification_before_fulfillment()
    {
        using var factory = new ServerFactory();
        using var client = factory.CreateClient();
        var order = Submit(factory, 1234);
        var path = $"/api/v1/admin/orders/{order.Id}/confirm";
        using var forbidden = await client.PostAsync(path + "?receipt=paid", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        client.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        foreach (var value in new[] { "", "PAID", "other", "paid&receipt=test" })
        {
            using var invalid = await client.PostAsync(path + "?receipt=" + value, null);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("receipt_invalid", (await invalid.Content.ReadFromJsonAsync<ErrorResponse>())?.Error);
        }
        Assert.Equal(OrderStatus.PendingReview, factory.Services.GetRequiredService<OrderStore>().Find(order.Id)?.Status);
        Assert.Equal(PlanTier.Free, factory.Services.GetRequiredService<AccountStore>().FindUserById(order.UserId)?.Plan);
    }

    [Fact]
    public async Task Receipts_follow_Beijing_confirmation_day_and_survive_deletion_and_restart_once()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 15, 59, 59, TimeSpan.Zero).ToUnixTimeSeconds());
        using var factory = new ServerFactory { Clock = clock };
        using var client = factory.CreateClient();
        var accounts = factory.Services.GetRequiredService<AccountStore>();
        client.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        var first = Submit(factory, 1234);
        var next = Submit(factory, 567);
        var test = Submit(factory, 500);
        var legacy = Submit(factory, 800);
        var path = $"/api/v1/admin/orders/{first.Id}/confirm";
        (await client.PostAsync(path + "?receipt=paid", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(path + "?receipt=paid", null)).StatusCode);
        (await client.PostAsync($"/api/v1/admin/orders/{test.Id}/confirm?receipt=test", null)).EnsureSuccessStatusCode();
        Assert.Equal(PlanTier.Light, accounts.FindUserById(test.UserId)?.Plan);

        clock.Advance(TimeSpan.FromSeconds(1));
        (await client.PostAsync($"/api/v1/admin/orders/{next.Id}/confirm?receipt=paid", null)).EnsureSuccessStatusCode();
        (await client.PostAsync($"/api/v1/admin/orders/{legacy.Id}/confirm", null)).EnsureSuccessStatusCode();
        var owner = Assert.IsType<UserRecord>(accounts.FindUserById(first.UserId));
        Assert.True(accounts.DeleteUser(owner.Id, owner.Email));
        Assert.Null(factory.Services.GetRequiredService<OrderStore>().Find(first.Id));

        var database = factory.Services.GetRequiredService<ServerDatabase>();
        database.Initialize();
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT first_day FROM order_receipt_coverage";
        Assert.Equal("2026-01-02", command.ExecuteScalar());
        command.CommandText = "SELECT day, paid_cents, unknown_count FROM order_receipt_daily ORDER BY day";
        using var reader = command.ExecuteReader();
        var days = new List<(string Day, long PaidCents, long UnknownCount)>();
        while (reader.Read()) days.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        Assert.Equal([("2026-01-01", 1234L, 0L), ("2026-01-02", 567L, 1L)], days);
    }

    private static OrderRecord Submit(ServerFactory factory, int cents)
    {
        var accounts = factory.Services.GetRequiredService<AccountStore>();
        var orders = factory.Services.GetRequiredService<OrderStore>();
        var now = factory.Services.GetRequiredService<ServerDatabase>().NowUnix;
        var user = accounts.CreateUser($"receipt-{Guid.NewGuid():N}@example.com", "fake-hash", PlanTier.Free);
        var order = Assert.IsType<OrderRecord>(orders.Create(user.Id, PlanTier.Light, "monthly", 30, cents, now));
        Assert.Equal(OrderStore.SubmitResult.Ok, orders.Submit(order.Id, user.Id, "wechat", $"fake-{order.Id}", now));
        return order;
    }
}
