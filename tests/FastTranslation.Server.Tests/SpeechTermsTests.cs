using FastTranslation.Server.Domain;
using FastTranslation.Server.Gateway;
using FastTranslation.Server.Storage;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class SpeechTermsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "ft-server-tests", Guid.NewGuid().ToString("N") + ".db");
    private readonly ServerDatabase _database;
    private readonly AccountStore _accounts;
    private readonly OrderStore _orders;

    public SpeechTermsTests()
    {
        _database = new ServerDatabase(_path);
        _database.Initialize();
        _accounts = new AccountStore(_database);
        _orders = new OrderStore(_database);
    }

    public void Dispose() => TestDatabase.Cleanup(_path);

    [Fact]
    public void Upgrade_keeps_existing_cycles_balances_and_unconfirmed_orders_on_their_original_terms()
    {
        var now = _database.NowUnix;
        var active = _accounts.CreateUser("active@example.com", "hash", PlanTier.Standard, now + 100000);
        var expired = _accounts.CreateUser("expired@example.com", "hash", PlanTier.Max, now - 3600);
        var former = _accounts.CreateUser("former@example.com", "hash", PlanTier.Free);
        var fresh = _accounts.CreateUser("fresh@example.com", "hash", PlanTier.Free);
        var pending = _accounts.CreateUser("pending@example.com", "hash", PlanTier.Free);
        var device = _accounts.RegisterDevice(active.Id, "sample", "desktop").Device!;
        Assert.True(_accounts.RecordUsage(active.Id, device.Id, 200, "voice", 1, 1, 1, now, GatewayBuckets.PaidSpeech));
        var before = _accounts.ReadUsage(active.Id, device.Id);
        Confirm(Pending(former.Id, false));
        Assert.True(_accounts.SetPlan(former.Id, PlanTier.Free));
        var order = Pending(pending.Id, false);

        // 仅用本用例的临时库复原旧版表结构。旧行通过正常开通、登记用量和下单产生。
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                ALTER TABLE orders DROP COLUMN new_speech_terms;
                ALTER TABLE users DROP COLUMN speech_terms;
                """;
            command.ExecuteNonQuery();
        }
        _database.Initialize();
        Assert.Equal(active, _accounts.FindUserById(active.Id));
        Assert.Equal(expired, _accounts.FindUserById(expired.Id));
        Assert.Equal(before, _accounts.ReadUsage(active.Id, device.Id));
        Assert.Equal(SpeechTerms.Legacy, Terms(former.Id));
        Assert.Equal(SpeechTerms.NeverSubscribed, Terms(fresh.Id));
        Assert.False(_orders.FindCurrent(pending.Id)!.NewSpeechTerms);
        Confirm(order);
        Assert.Equal(SpeechTerms.Legacy, Terms(pending.Id));

        Confirm(Pending(fresh.Id, true));
        _database.Initialize();
        Assert.Equal(SpeechTerms.Revised, Terms(fresh.Id));
        Assert.Equal(SpeechTerms.Legacy, Terms(pending.Id));
        Assert.Equal(before, _accounts.ReadUsage(active.Id, device.Id));
    }

    [Fact]
    public void A_grant_received_between_order_and_payment_is_not_repriced()
    {
        var user = _accounts.CreateUser("gift@example.com", "hash", PlanTier.Free);
        var order = Pending(user.Id, true);
        Assert.True(_accounts.ExtendPlan(user.Id, PlanTier.Standard, 30, _database.NowUnix));
        Confirm(order);
        Assert.Equal(SpeechTerms.Legacy, Terms(user.Id));
    }

    [Theory]
    [InlineData(PlanTier.Light)]
    [InlineData(PlanTier.Standard)]
    [InlineData(PlanTier.Max)]
    public void Expiry_uses_the_free_rate_without_forgetting_the_paid_entitlement(PlanTier tier)
    {
        var user = _accounts.CreateUser("new@example.com", "hash", PlanTier.Free);
        Confirm(Pending(user.Id, true, tier));
        Assert.Equal(150, Rate(user.Id));
        Assert.True(_accounts.SetPlan(user.Id, tier, _database.NowUnix - 1));
        Assert.Equal(50, Rate(user.Id));
        Confirm(Pending(user.Id, true, tier));
        Assert.Equal(150, Rate(user.Id));
    }

    private int Terms(Guid userId) => _accounts.FindUserById(userId)!.SpeechTermsVersion;

    private int Rate(Guid userId)
    {
        var account = _accounts.FindUserById(userId)!;
        var tier = Entitlement.EffectiveTier(account.Plan, account.PlanExpiresAt, _database.NowUnix);
        return SpeechTerms.Rate(account.SpeechTermsVersion, tier, new SpeechOptions().QuotaCharsPerSecond);
    }

    private Guid Pending(Guid userId, bool revised, PlanTier plan = PlanTier.Standard)
    {
        var now = _database.NowUnix;
        var order = _orders.Create(userId, plan, "monthly", 30, 100, now, revised)!;
        Assert.Equal(OrderStore.SubmitResult.Ok, _orders.Submit(order.Id, userId, "wechat", Guid.NewGuid().ToString("N"), now));
        return order.Id;
    }

    private void Confirm(Guid id) =>
        Assert.Equal(OrderStore.ConfirmResult.Ok, _orders.Confirm(id, _database.NowUnix, "paid"));
}
