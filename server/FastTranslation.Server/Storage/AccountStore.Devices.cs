using System.Globalization;
using FastTranslation.Server.Domain;
using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>同一账号下指纹唯一的设备，时间戳以 Unix 秒计。</summary>
public sealed record DeviceRecord(Guid Id, Guid UserId, string Fingerprint, string Name, long CreatedAt, long LastSeenAt);

/// <summary>登记成功时返回设备，失败时返回错误码。</summary>
public sealed record DeviceResult(bool Succeeded, DeviceRecord? Device, string? Error);

public sealed partial class AccountStore
{
    private const int DeviceNameLimit = 64;
    private const string ActiveDeviceQuery = """
        SELECT id, user_id, fingerprint, name, created_at, last_seen_at
        FROM devices WHERE user_id = $userId AND deleted_at IS NULL
        """;

    /// <summary>登记或恢复同一指纹的设备；新增活跃设备时检查名额。</summary>
    public DeviceResult RegisterDevice(Guid userId, string fingerprint, string name)
    {
        var normalized = fingerprint.Trim();
        var owner = userId.ToString("D");
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var previous = FindRegistration(connection, transaction, owner, normalized);

        // v210: 软删设备复活也要占名额；已活跃的设备在满额时仍可正常登录。
        if (previous is not { IsActive: true }
            && CountActiveDevices(connection, transaction, owner) >= Plans.MaxDevicesPerAccount)
        {
            transaction.Rollback();
            return new DeviceResult(false, null, "device_limit_reached");
        }

        // v143: 网关不带客户端名，空白输入不能抹掉用户已有的设备名。
        var displayName = previous is { } saved && string.IsNullOrWhiteSpace(name)
            ? saved.Name
            : NormalizeDeviceName(name);
        var device = new DeviceRecord(previous?.Id ?? Guid.NewGuid(), userId, normalized, displayName,
            previous?.CreatedAt ?? database.NowUnix, database.NowUnix);

        using var save = connection.CreateCommand();
        save.Transaction = transaction;
        if (previous is null)
        {
            save.CommandText = """
                INSERT INTO devices (id, user_id, fingerprint, name, created_at, last_seen_at)
                VALUES ($id, $userId, $fp, $name, $now, $now)
                """;
            save.Parameters.AddWithValue("$userId", owner);
            save.Parameters.AddWithValue("$fp", normalized);
            save.Parameters.AddWithValue("$now", database.NowUnix);
        }
        else
        {
            save.CommandText = "UPDATE devices SET last_seen_at = $now, name = $name, deleted_at = NULL WHERE id = $id";
            save.Parameters.AddWithValue("$now", device.LastSeenAt);
        }

        save.Parameters.AddWithValue("$id", device.Id.ToString("D"));
        save.Parameters.AddWithValue("$name", device.Name);
        save.ExecuteNonQuery();
        transaction.Commit();
        return new DeviceResult(true, device, null);
    }

    /// <summary>网关热路径上用的只读设备查询（避免每次请求都写库）。</summary>
    public DeviceRecord? FindDeviceByFingerprint(Guid userId, string fingerprint)
        => FindActiveDevice(userId, ActiveDeviceQuery + " AND fingerprint = $key", fingerprint.Trim());

    /// <summary>只返回该账号下仍活跃的设备。</summary>
    public DeviceRecord? FindDevice(Guid userId, Guid deviceId)
        => FindActiveDevice(userId, ActiveDeviceQuery + " AND id = $key", deviceId.ToString("D"));

    /// <summary>账号页的设备列表，最近登记的排在前面。</summary>
    public IReadOnlyList<DeviceRecord> ListDevices(Guid userId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = ActiveDeviceQuery + " ORDER BY last_seen_at DESC, created_at DESC";
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));

        using var reader = command.ExecuteReader();
        var devices = new List<DeviceRecord>();
        while (reader.Read()) devices.Add(ReadDevice(reader));
        return devices;
    }

    /// <summary>
    /// 移除一台设备。同一设备上的 refresh token 必须一起吊销：否则它只是从列表里
    /// 消失，旧设备仍能续期，下一次翻译又会把名额占回来。
    /// <para>
    /// v129: 设备行改软删除，usage_daily 保留。硬删会级联清掉设备级日用量，用户用同一
    /// 指纹重新登录就得到一台「今天没用过」的新设备，免费档单设备日限可无限重置。
    /// 重新注册同一指纹时 <see cref="RegisterDevice"/> 会复活这一行。
    /// </para>
    /// </summary>
    public bool DeleteDevice(Guid userId, Guid deviceId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$deviceId", deviceId.ToString("D"));
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));

        // 先确认设备归属，不能用别人的设备标识吊销会话。
        command.CommandText = "SELECT 1 FROM devices WHERE id = $deviceId AND user_id = $userId";
        if (command.ExecuteScalar() is null)
        {
            transaction.Rollback();
            return false;
        }

        command.CommandText = """
            UPDATE refresh_tokens SET revoked_at = $now
            WHERE user_id = $userId AND device_id = $deviceId AND revoked_at IS NULL
            """;
        var now = command.Parameters.AddWithValue("$now", database.NowUnix);
        command.ExecuteNonQuery();

        command.CommandText = """
            UPDATE devices SET deleted_at = $now WHERE id = $deviceId AND user_id = $userId AND deleted_at IS NULL
            """;
        now.Value = database.NowUnix;
        if (command.ExecuteNonQuery() == 0)
        {
            transaction.Rollback();
            return false;
        }

        transaction.Commit();
        return true;
    }

    private DeviceRecord? FindActiveDevice(Guid userId, string query, string key)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = query;
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadDevice(reader) : null;
    }

    // 登记查询保留软删行的标识与创建时间，重新登录仍沿用原设备的日用量。
    private static (Guid Id, string Name, long CreatedAt, bool IsActive)? FindRegistration(
        SqliteConnection connection, SqliteTransaction transaction, string owner, string fingerprint)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, name, created_at, deleted_at FROM devices
            WHERE user_id = $userId AND fingerprint = $fp
            """;
        command.Parameters.AddWithValue("$userId", owner);
        command.Parameters.AddWithValue("$fp", fingerprint);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? (Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3))
            : null;
    }

    private static DeviceRecord ReadDevice(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetInt64(4),
        reader.GetInt64(5));

    private static int CountActiveDevices(SqliteConnection connection, SqliteTransaction transaction, string owner)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM devices WHERE user_id = $userId AND deleted_at IS NULL";
        command.Parameters.AddWithValue("$userId", owner);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string NormalizeDeviceName(string? name)
    {
        var value = (name ?? string.Empty).Trim();
        return value.Length <= DeviceNameLimit ? value : value[..DeviceNameLimit];
    }
}
