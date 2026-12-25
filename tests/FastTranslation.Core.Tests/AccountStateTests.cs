using FastTranslation.Core.Account;
using Xunit;

namespace FastTranslation.Core.Tests;

public class AccountSessionStoreTests
{
    private static AccountSession Sample(DateTimeOffset expires) => new(
        "access", "refresh", expires, new AccountProfile(Guid.NewGuid(), "a@b.test", "light", 50000, null));

    [Fact]
    public void Legacy_login_without_a_verified_service_is_not_sent_to_a_different_server()
    {
        var secrets = new InMemorySecretStore();
        var legacy = new StoredSession("example", "test-only", 0, Guid.NewGuid(), "a@example.invalid", "free");
        var json = System.Text.Json.JsonSerializer.Serialize(legacy);
        secrets.SaveSecret(AccountSessionStore.SecretName, json);
        Assert.Null(new AccountSessionStore(secrets).Load());
        Assert.Equal(json, secrets.LoadSecret(AccountSessionStore.SecretName));
    }

    [Fact]
    public void Login_is_bound_to_the_service_including_port_and_path()
    {
        var secrets = new InMemorySecretStore();
        var session = Sample(DateTimeOffset.UtcNow.AddMinutes(20));
        new AccountSessionStore(secrets, "https://a.invalid/tenant/").Save(session);

        Assert.Null(new AccountSessionStore(secrets, "https://b.invalid/tenant").Load());
        Assert.Null(new AccountSessionStore(secrets, "https://a.invalid:8443/tenant").Load());
        Assert.Null(new AccountSessionStore(secrets, "https://a.invalid/Tenant").Load());
        Assert.Equal(session.Profile.Id, new AccountSessionStore(secrets, "https://a.invalid/tenant").Load()?.UserId);
    }

    [Fact]
    public void Round_trips_through_the_secret_store()
    {
        var secrets = new InMemorySecretStore();
        var store = new AccountSessionStore(secrets);
        var session = Sample(DateTimeOffset.UtcNow.AddMinutes(20));

        store.Save(session);
        var loaded = store.Load();

        Assert.NotNull(loaded);
        Assert.Equal("access", loaded!.AccessToken);
        Assert.Equal("refresh", loaded.RefreshToken);
        Assert.Equal(session.Profile.Id, loaded.UserId);
        Assert.Equal("light", loaded.Plan);
        Assert.Equal(session.ExpiresAt.ToUnixTimeSeconds(), loaded.ExpiresAtUnix);
    }

    [Fact]
    public void Corrupt_blob_reads_as_never_signed_in()
    {
        var secrets = new InMemorySecretStore();
        secrets.SaveSecret(AccountSessionStore.SecretName, "{not json");

        Assert.Null(new AccountSessionStore(secrets).Load());
    }

    [Fact]
    public void Missing_secret_reads_as_never_signed_in() =>
        Assert.Null(new AccountSessionStore(new InMemorySecretStore()).Load());

    [Fact]
    public void Clear_removes_the_secret()
    {
        var secrets = new InMemorySecretStore();
        var store = new AccountSessionStore(secrets);
        store.Save(Sample(DateTimeOffset.UtcNow.AddMinutes(20)));

        store.Clear();

        Assert.Null(store.Load());
        Assert.Null(secrets.LoadSecret(AccountSessionStore.SecretName));
    }

    [Fact]
    public void Expiry_is_pulled_forward_by_a_minute()
    {
        var now = DateTimeOffset.UtcNow;
        var boundary = new StoredSession("a", "r", now.AddSeconds(59).ToUnixTimeSeconds(), Guid.NewGuid(), "e", "free");
        var roomy = new StoredSession("a", "r", now.AddSeconds(61).ToUnixTimeSeconds(), Guid.NewGuid(), "e", "free");

        Assert.True(boundary.IsExpired(now));
        Assert.False(roomy.IsExpired(now));
    }
}

public class DeviceIdentityTests
{
    [Fact]
    public void Reuses_the_id_it_created()
    {
        var secrets = new InMemorySecretStore();

        var first = DeviceIdentity.LoadOrCreate(secrets);
        var second = DeviceIdentity.LoadOrCreate(secrets);

        Assert.Equal(first, second);
        Assert.True(Guid.TryParse(first, out _));
    }

    [Fact]
    public void Replaces_a_corrupt_stored_id()
    {
        var secrets = new InMemorySecretStore();
        secrets.SaveSecret(DeviceIdentity.SecretName, "not-a-guid");

        var id = DeviceIdentity.LoadOrCreate(secrets);

        Assert.True(Guid.TryParse(id, out _));
        Assert.Equal(id, secrets.LoadSecret(DeviceIdentity.SecretName));
    }

    [Fact]
    public void Machine_name_is_never_empty() => Assert.False(string.IsNullOrWhiteSpace(DeviceIdentity.MachineName));
}

public class AccountUsageTests
{
    private static AccountUsage Usage(int usedMonthly, int quotaMonthly, int? usedDaily = null, int? quotaDaily = null) =>
        new(usedMonthly, usedDaily, quotaMonthly, quotaDaily,
            Math.Max(0, quotaMonthly - usedMonthly),
            quotaDaily is { } qd ? Math.Max(0, qd - (usedDaily ?? 0)) : null,
            "2026-10", "2026-10-28");

    [Fact]
    public void Fractions_are_clamped_to_one()
    {
        var usage = Usage(20000, 10000, 5000, 2000);

        Assert.Equal(1.0, usage.MonthlyFraction);
        Assert.Equal(1.0, usage.DailyFraction);
    }

    [Fact]
    public void Paid_plans_have_no_daily_bar()
    {
        var usage = Usage(1000, 200000);

        Assert.False(usage.HasDaily);
        Assert.Equal(0, usage.DailyFraction);
    }

    [Fact]
    public void Zero_quota_never_divides_by_zero()
    {
        var usage = Usage(0, 0, 0, 0);

        Assert.Equal(0, usage.MonthlyFraction);
        Assert.Equal(0, usage.DailyFraction);
    }

    [Fact]
    public void Half_used_month_reads_as_a_half_bar() =>
        Assert.Equal(0.5, Usage(5000, 10000).MonthlyFraction, 3);

    [Theory]
    [InlineData("free", "免费版")]
    [InlineData("light", "Lite")]
    [InlineData("standard", "Pro")]
    [InlineData("max", "Max")]
    [InlineData("weird", "免费版")]
    public void Plan_names_are_user_facing(string plan, string expected) =>
        Assert.Equal(expected, new AccountProfile(Guid.Empty, "e", plan, 0, null).PlanDisplay);

    [Fact]
    public void Error_codes_carry_a_chinese_sentence() =>
        Assert.Contains("网络", new AccountError(AccountErrorCode.Network, "raw").Display);



    [Fact]
    public void Email_format_error_reads_as_a_typo_hint() =>
        Assert.Contains("邮箱", new AccountError(AccountErrorCode.EmailInvalid, "raw").Display);


    [Fact]
    public void Paid_plans_show_an_end_date_and_the_free_plan_does_not()
    {
        var paid = new AccountProfile(Guid.Empty, "e", "light", 50000, null, 1798761600);
        Assert.StartsWith("有效期至 ", paid.ExpiryLine, StringComparison.Ordinal);
        Assert.Null(new AccountProfile(Guid.Empty, "e", "light", 50000, null).ExpiryLine);
        Assert.Null(new AccountProfile(Guid.Empty, "e", "free", 10000, 2000, 1798761600).ExpiryLine);
    }
}
