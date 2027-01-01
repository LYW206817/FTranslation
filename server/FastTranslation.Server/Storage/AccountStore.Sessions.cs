using Microsoft.Data.Sqlite;

namespace FastTranslation.Server.Storage;

/// <summary>一条 refresh token 属于哪个账号、哪台设备（旧令牌没有设备）。</summary>
public sealed record RefreshTokenOwner(Guid UserId, Guid? DeviceId, Guid? SessionId);

/// <summary>改密时重新发令牌应继承端来源，只有主动注册和登录才计入登录次数。</summary>
public enum SessionEntry { Login, Register, PasswordChange }

/// <summary>验证码的用途、尝试次数与有效期，时间戳以 Unix 秒计。</summary>
public sealed record VerificationRecord(string CodeHash, long ExpiresAt, int Attempts, long LastSentAt, string Purpose);

public sealed partial class AccountStore
{
    /// <summary>保存不带登录链标识的刷新令牌，兼容旧设备记录。</summary>
    public void SaveRefreshToken(Guid userId, string tokenHash, long expiresAt, Guid? deviceId = null)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO refresh_tokens (id, user_id, device_id, token_hash, created_at, expires_at, revoked_at)
            VALUES ($id, $userId, $deviceId, $hash, $now, $expiresAt, NULL)
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        command.Parameters.AddWithValue("$deviceId", (object?)deviceId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", tokenHash);
        command.Parameters.AddWithValue("$now", database.NowUnix);
        command.Parameters.AddWithValue("$expiresAt", expiresAt);
        command.ExecuteNonQuery();
    }

    /// <summary>仅为仍有效的账号、密码与设备创建登录链。</summary>
    public bool CreateSession(UserRecord user, Guid deviceId, Guid sessionId, string tokenHash, long expiresAt,
        string? clientKind = null, SessionEntry entry = SessionEntry.Login)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var now = database.NowUnix;
        // 登录校验后的并发改密或移除设备不能拿着旧快照创建有效会话。
        command.CommandText = """
            INSERT INTO refresh_tokens (id, user_id, device_id, session_id, token_hash, created_at, expires_at, client_kind)
            SELECT $id, u.id, d.id, $session, $hash, $now, $expires, $kind
            FROM users u JOIN devices d ON d.user_id = u.id
            WHERE u.id = $user AND d.id = $device AND u.disabled = 0 AND d.deleted_at IS NULL
              AND u.password_hash = $password
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$user", user.Id.ToString("D"));
        command.Parameters.AddWithValue("$device", deviceId.ToString("D"));
        command.Parameters.AddWithValue("$session", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$kind", (object?)clientKind ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", tokenHash);
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$expires", expiresAt);
        command.Parameters.AddWithValue("$password", user.PasswordHash);
        if (command.ExecuteNonQuery() != 1) return false;
        if (clientKind == ExtensionStatsStore.ClientKind && entry != SessionEntry.PasswordChange)
            ExtensionStatsStore.RecordLogin(command, user.Id, now, entry == SessionEntry.Register);
        transaction.Commit();
        return true;
    }

    /// <summary>返回这条登录链当前绑定的有效设备。</summary>
    public Guid? FindSessionDevice(Guid userId, Guid sessionId)
        => FindSession(userId, sessionId)?.DeviceId;

    // 设备和端来源都取自同一个仍有效的会话，避免同一指纹或用户在多个端登录时串账。
    internal (Guid DeviceId, string? ClientKind)? FindSession(Guid userId, Guid sessionId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.id, r.client_kind FROM refresh_tokens r JOIN devices d ON d.id = r.device_id
            JOIN users u ON u.id = r.user_id
            WHERE r.session_id = $session AND u.id = $user AND r.revoked_at IS NULL
              AND r.expires_at > $now AND u.disabled = 0 AND d.deleted_at IS NULL
            """;
        command.Parameters.AddWithValue("$user", userId.ToString("D"));
        command.Parameters.AddWithValue("$session", sessionId.ToString("D"));
        command.Parameters.AddWithValue("$now", database.NowUnix);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || !Guid.TryParse(reader.GetString(0), out var deviceId)) return null;
        return (deviceId, reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    /// <summary>一次性消费刷新令牌。</summary>
    public RefreshTokenOwner? ConsumeRefreshToken(string tokenHash) => ExchangeRefreshToken(tokenHash, null, 0);

    /// <summary>在同一事务内作废旧令牌并写入同一登录链的替代令牌。</summary>
    public RefreshTokenOwner? RotateRefreshToken(string tokenHash, string replacementHash, long expiresAt)
        => ExchangeRefreshToken(tokenHash, replacementHash, expiresAt);

    /// <summary>吊销账号下所有尚未吊销的刷新令牌，返回受影响行数。</summary>
    public int RevokeAllRefreshTokens(Guid userId)
    {
        using var connection = database.Open();
        return RevokeAllRefreshTokens(connection, null, userId);
    }

    /// <summary>只吊销指定登录链的刷新令牌，不影响同账号其他设备的会话。</summary>
    public int RevokeSessionRefreshTokens(Guid userId, Guid sessionId)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE refresh_tokens SET revoked_at = $now WHERE user_id = $user AND session_id = $session AND revoked_at IS NULL";
        command.Parameters.AddWithValue("$now", database.NowUnix);
        command.Parameters.AddWithValue("$user", userId.ToString("D"));
        command.Parameters.AddWithValue("$session", sessionId.ToString("D"));
        return command.ExecuteNonQuery();
    }

    /// <summary>新验证码覆盖同一邮箱的旧验证码，同时归零尝试次数。</summary>
    public void SaveVerificationCode(string email, string codeHash, long expiresAt, long sentAt, string purpose)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO email_verifications (email, code_hash, expires_at, attempts, last_sent_at, purpose)
            VALUES ($email, $hash, $expiresAt, 0, $sentAt, $purpose)
            ON CONFLICT(email) DO UPDATE SET
                code_hash = excluded.code_hash,
                expires_at = excluded.expires_at,
                attempts = 0,
                last_sent_at = excluded.last_sent_at,
                purpose = excluded.purpose
            """;
        command.Parameters.AddWithValue("$email", NormalizeEmail(email));
        command.Parameters.AddWithValue("$hash", codeHash);
        command.Parameters.AddWithValue("$expiresAt", expiresAt);
        command.Parameters.AddWithValue("$sentAt", sentAt);
        command.Parameters.AddWithValue("$purpose", purpose);
        command.ExecuteNonQuery();
    }

    /// <summary>按邮箱读取最近的验证码记录，用途和有效期由调用方校验。</summary>
    public VerificationRecord? FindVerificationCode(string email)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT code_hash, expires_at, attempts, last_sent_at, purpose FROM email_verifications WHERE email = $email";
        command.Parameters.AddWithValue("$email", NormalizeEmail(email));

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new VerificationRecord(
            reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetString(4));
    }

    /// <summary>累计该邮箱当前验证码的尝试次数，不创建新记录。</summary>
    public void IncrementVerificationAttempts(string email)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE email_verifications SET attempts = attempts + 1 WHERE email = $email";
        command.Parameters.AddWithValue("$email", NormalizeEmail(email));
        command.ExecuteNonQuery();
    }

    /// <summary>删除该邮箱当前的验证码，重复删除无副作用。</summary>
    public void DeleteVerificationCode(string email)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM email_verifications WHERE email = $email";
        command.Parameters.AddWithValue("$email", NormalizeEmail(email));
        command.ExecuteNonQuery();
    }

    private RefreshTokenOwner? ExchangeRefreshToken(string tokenHash, string? replacementHash, long expiresAt)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: false);

        var owner = ReadTokenOwner(connection, transaction, tokenHash, consume: replacementHash is null);
        if (owner is null)
        {
            transaction.Rollback();
            return null;
        }

        if (replacementHash is not null && owner.SessionId is null)
        {
            return null;
        }

        using (var revoke = connection.CreateCommand())
        {
            revoke.Transaction = transaction;
            revoke.CommandText = "UPDATE refresh_tokens SET revoked_at = $now WHERE token_hash = $hash";
            revoke.Parameters.AddWithValue("$hash", tokenHash);
            revoke.Parameters.AddWithValue("$now", database.NowUnix);
            revoke.ExecuteNonQuery();
        }

        if (replacementHash is not null)
        {
            using var replace = connection.CreateCommand();
            replace.Transaction = transaction;
            // v200: 设备移除或改密必须排在整个轮换前或后，否则会漏掉尚未写入的替代凭据。
            replace.CommandText = """
                INSERT INTO refresh_tokens (id, user_id, device_id, session_id, token_hash, created_at, expires_at, client_kind)
                SELECT $id, user_id, device_id, session_id, $newHash, $now, $expires, client_kind
                FROM refresh_tokens WHERE token_hash = $oldHash
                """;
            replace.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("D"));
            replace.Parameters.AddWithValue("$newHash", replacementHash);
            replace.Parameters.AddWithValue("$oldHash", tokenHash);
            replace.Parameters.AddWithValue("$now", database.NowUnix);
            replace.Parameters.AddWithValue("$expires", expiresAt);
            replace.ExecuteNonQuery();
        }

        transaction.Commit();
        return owner;
    }

    private RefreshTokenOwner? ReadTokenOwner(
        SqliteConnection connection, SqliteTransaction transaction, string tokenHash, bool consume)
    {
        using var select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT user_id, device_id, session_id FROM refresh_tokens
            WHERE token_hash = $hash AND revoked_at IS NULL AND expires_at > $now
              AND ($consume = 1 OR EXISTS (
                  SELECT 1 FROM users u JOIN devices d ON d.user_id = u.id
                  WHERE u.id = refresh_tokens.user_id AND d.id = refresh_tokens.device_id
                    AND u.disabled = 0 AND d.deleted_at IS NULL))
            """;
        select.Parameters.AddWithValue("$hash", tokenHash);
        select.Parameters.AddWithValue("$now", database.NowUnix);
        select.Parameters.AddWithValue("$consume", consume ? 1 : 0);

        using var reader = select.ExecuteReader();
        if (!reader.Read() || !Guid.TryParse(reader.GetString(0), out var userId))
        {
            return null;
        }

        return new RefreshTokenOwner(
            userId,
            reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
            reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)));
    }

    private int RevokeAllRefreshTokens(SqliteConnection connection, SqliteTransaction? transaction, Guid userId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE refresh_tokens SET revoked_at = $now WHERE user_id = $userId AND revoked_at IS NULL";
        command.Parameters.AddWithValue("$userId", userId.ToString("D"));
        command.Parameters.AddWithValue("$now", database.NowUnix);
        return command.ExecuteNonQuery();
    }
}
