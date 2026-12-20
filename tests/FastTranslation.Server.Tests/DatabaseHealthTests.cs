using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FastTranslation.Server.Api;
using FastTranslation.Server.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FastTranslation.Server.Tests;

public sealed class DatabaseHealthTests : IDisposable
{
    private const string Diagnostics = "/api/v1/admin/diagnostics";
    private readonly ManualTimeProvider _clock = new(1_800_000_000);
    private readonly ServerFactory _factory;
    private readonly ServerDatabase _db;
    private readonly HttpClient _admin;
    private readonly string _directory;

    public DatabaseHealthTests()
    {
        _factory = new ServerFactory { Clock = _clock };
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Add(AdminEndpoints.HeaderName, ServerFactory.AdminToken);
        _db = _factory.Services.GetRequiredService<ServerDatabase>();
        using var connection = _db.Open();
        _directory = connection.DataSource + ".health";
    }

    [Fact]
    public async Task Only_admin_sees_capacity_and_missing_samples_are_not_zero()
    {
        using var guest = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync(Diagnostics)).StatusCode);
        var health = await HealthAsync();
        Assert.True(health.GetProperty("freeBytes").GetInt64() > 0);
        Assert.True(health.GetProperty("capacityBytes").GetInt64() >= health.GetProperty("freeBytes").GetInt64());
        Assert.Empty(health.GetProperty("backups").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, health.GetProperty("tables").ValueKind);
        Assert.Equal(JsonValueKind.Null, health.GetProperty("writes").GetProperty("p95Milliseconds").ValueKind);
        Assert.DoesNotContain(_directory, health.GetRawText());
    }

    [Fact]
    public async Task A_changed_transaction_counts_once_and_rollback_and_reads_do_not_count()
    {
        using var connection = _db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE sample(id INTEGER PRIMARY KEY)";
        command.ExecuteNonQuery();
        command.CommandText = "INSERT INTO sample DEFAULT VALUES";
        command.ExecuteNonQuery();
        using (var tx = connection.BeginTransaction())
        {
            command.Transaction = tx;
            command.ExecuteNonQuery();
            command.ExecuteNonQuery();
            tx.Commit();
        }
        using (var tx = connection.BeginTransaction())
        {
            command.Transaction = tx;
            command.ExecuteNonQuery();
            tx.Rollback();
        }
        command.Transaction = null;
        command.CommandText = "SELECT COUNT(*) FROM sample";
        Assert.Equal(3L, command.ExecuteScalar());
        _clock.Advance(TimeSpan.FromSeconds(10));
        var writes = (await HealthAsync()).GetProperty("writes");
        Assert.Equal(2, writes.GetProperty("writeCount").GetInt32());
        Assert.Equal(2, writes.GetProperty("samples").GetInt32());
        Assert.Equal(0.2, writes.GetProperty("writesPerSecond").GetDouble(), 4);
        Assert.True(writes.GetProperty("p95Milliseconds").GetDouble() > 0);
        _clock.Advance(TimeSpan.FromSeconds(50));
        writes = (await HealthAsync()).GetProperty("writes");
        Assert.Equal(0, writes.GetProperty("writeCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, writes.GetProperty("p95Milliseconds").ValueKind);
    }

    [Fact]
    public async Task A_contention_timeout_is_counted_once_and_does_not_hide_other_sql_errors()
    {
        using var primary = _db.Open();
        using var other = _db.Open();
        other.DefaultTimeout = 1;
        using (var tx = primary.BeginTransaction())
        {
            var error = Assert.Throws<SqliteException>(() => other.BeginTransaction());
            Assert.True(error.SqliteErrorCode is 5 or 6);
        }
        using var command = other.CreateCommand();
        command.CommandText = "INSERT INTO nonexistent_table VALUES (1)";
        Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
        var writes = (await HealthAsync()).GetProperty("writes");
        Assert.Equal(1, writes.GetProperty("lockWaits").GetInt32());
        Assert.Equal(1, writes.GetProperty("lockFailures").GetInt32());
        Assert.Equal(2, writes.GetProperty("failures").GetInt32());
        Assert.Equal(0, writes.GetProperty("writeCount").GetInt32());
    }

    [Fact]
    public async Task A_retried_lock_is_observed_even_after_the_write_succeeds()
    {
        using var primary = _db.Open();
        using var tx = primary.BeginTransaction();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Task.Run(() =>
        {
            using var other = _db.Open();
            other.DefaultTimeout = 4;
            ready.SetResult();
            using var second = other.BeginTransaction();
            second.Commit();
        });
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(400);
        tx.Rollback();
        await pending;
        var writes = (await HealthAsync()).GetProperty("writes");
        Assert.Equal(1, writes.GetProperty("lockWaits").GetInt32());
        Assert.Equal(0, writes.GetProperty("lockFailures").GetInt32());
        Assert.Equal(0, writes.GetProperty("failures").GetInt32());
    }

    [Fact]
    public async Task Site_events_are_one_write_each_and_diagnostics_do_not_generate_writes()
    {
        using var site = _factory.CreateClient();
        site.DefaultRequestHeaders.Add("Origin", "http://localhost");
        site.DefaultRequestHeaders.UserAgent.ParseAdd("ExampleBrowser/1.0");
        var visitor = Guid.NewGuid();
        foreach (var kind in new[] { "view", "download", "download" })
        {
            using var result = await site.PostAsJsonAsync("/api/v1/site/events",
                new { visitor, kind, source = "direct", device = "windows" });
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        }
        var first = await HealthAsync();
        var second = await HealthAsync();
        Assert.Equal(3, first.GetProperty("writes").GetProperty("writeCount").GetInt64());
        Assert.Equal(3, second.GetProperty("writes").GetProperty("writeCount").GetInt64());
        Assert.DoesNotContain(visitor.ToString(), second.GetRawText());
    }

    [Fact]
    public async Task Missing_table_statistics_do_not_hide_a_valid_backup_or_reuse_older_table_sizes()
    {
        Directory.CreateDirectory(_directory);
        WriteSnapshot(0, _clock.Unix - 600, 8192);
        File.WriteAllText(Path.Combine(_directory, "ft-db-1.json"),
            JsonSerializer.Serialize(new { unix = _clock.Unix, bytes = 16384, tables = (string?)null }));
        var health = await HealthAsync();
        Assert.Equal(JsonValueKind.Null, health.GetProperty("tables").ValueKind);
        Assert.Equal(1, health.GetProperty("backups").GetArrayLength());
        Assert.Equal(16384, health.GetProperty("backups")[0].GetProperty("bytes").GetInt64());
    }

    [Fact]
    public async Task Snapshot_growth_keeps_sign_skips_gaps_and_reports_latest_table_sizes()
    {
        Directory.CreateDirectory(_directory);
        var day = (long)TimeSpan.FromDays(1).TotalSeconds;
        WriteSnapshot(0, _clock.Unix - 3 * day, 16384);
        WriteSnapshot(1, _clock.Unix - day, 12288);
        WriteSnapshot(2, _clock.Unix, 8192);
        File.WriteAllText(Path.Combine(_directory, "ft-db-3.json"), "{");
        var health = await HealthAsync();
        var history = health.GetProperty("backups");
        Assert.Equal(3, history.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, history[1].GetProperty("growthBytes").ValueKind);
        Assert.Equal(-4096, history[2].GetProperty("growthBytes").GetInt64());
        Assert.Equal(8192, health.GetProperty("tables")[0].GetProperty("bytes").GetInt64());
        Assert.False(health.GetProperty("backupOverdue").GetBoolean());
        _clock.Advance(TimeSpan.FromHours(37));
        Assert.True((await HealthAsync()).GetProperty("backupOverdue").GetBoolean());
    }

    private void WriteSnapshot(int slot, long unix, long bytes) =>
        File.WriteAllText(Path.Combine(_directory, $"ft-db-{slot}.json"),
            JsonSerializer.Serialize(new { unix, bytes, tables = new[] { new { name = "users", bytes } } }));

    private async Task<JsonElement> HealthAsync()
    {
        using var response = await _admin.GetAsync(Diagnostics);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return result.GetProperty("database").GetProperty("health");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            foreach (var f in Directory.EnumerateFiles(_directory, "ft-db-*.json")) File.Delete(f);
            Directory.Delete(_directory);
        }
        _admin.Dispose();
        _factory.Dispose();
    }
}
