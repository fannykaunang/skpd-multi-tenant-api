using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using MySqlConnector;
using skpd_multi_tenant_api.Options;

namespace skpd_multi_tenant_api.Services;

public interface IOtpService
{
    Task<string> GenerateAndStoreAsync(
        MySqlConnection connection,
        string email,
        string type = "login",
        CancellationToken ct = default);

    Task<bool> VerifyAsync(
        MySqlConnection connection,
        string email,
        string code,
        string type = "login",
        CancellationToken ct = default);
}

public sealed class OtpService(IOptions<OtpOptions> options, TimeProvider timeProvider) : IOtpService
{
    private readonly OtpOptions _options = options.Value;
    private readonly byte[] _hashKey = Encoding.UTF8.GetBytes(options.Value.HashKey);

    public async Task<string> GenerateAndStoreAsync(
        MySqlConnection connection,
        string email,
        string type = "login",
        CancellationToken ct = default)
    {
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var codeHash = HashCode(code);
        var expiresAt = timeProvider.GetUtcNow().UtcDateTime.AddMinutes(_options.ExpiryMinutes);

        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using (var invalidate = connection.CreateCommand())
        {
            invalidate.Transaction = transaction;
            invalidate.CommandText = @"
                UPDATE otp_codes
                SET is_used = 1
                WHERE email = @email
                  AND type = @type
                  AND is_used = 0";
            invalidate.Parameters.AddWithValue("@email", email);
            invalidate.Parameters.AddWithValue("@type", type);
            await invalidate.ExecuteNonQueryAsync(ct);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = @"
                INSERT INTO otp_codes
                    (email, code, type, expires_at, is_used, failed_attempts, created_at)
                VALUES
                    (@email, @codeHash, @type, @expiresAt, 0, 0, UTC_TIMESTAMP())";
            insert.Parameters.AddWithValue("@email", email);
            insert.Parameters.AddWithValue("@codeHash", codeHash);
            insert.Parameters.AddWithValue("@type", type);
            insert.Parameters.AddWithValue("@expiresAt", expiresAt);
            await insert.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return code;
    }

    public async Task<bool> VerifyAsync(
        MySqlConnection connection,
        string email,
        string code,
        string type = "login",
        CancellationToken ct = default)
    {
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        long otpId = 0;
        string storedHash = string.Empty;
        DateTime expiresAt = default;
        int failedAttempts = 0;
        var found = false;

        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = @"
                SELECT id, code, expires_at, failed_attempts
                FROM otp_codes
                WHERE email = @email
                  AND type = @type
                  AND is_used = 0
                ORDER BY id DESC
                LIMIT 1
                FOR UPDATE";
            select.Parameters.AddWithValue("@email", email);
            select.Parameters.AddWithValue("@type", type);

            await using var reader = await select.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                found = true;
                otpId = reader.GetInt64("id");
                storedHash = reader.GetString("code");
                expiresAt = reader.GetDateTime("expires_at");
                failedAttempts = reader.GetInt32("failed_attempts");
            }
        }

        if (!found)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        if (expiresAt <= timeProvider.GetUtcNow().UtcDateTime || failedAttempts >= _options.MaxAttempts)
        {
            await MarkUsedAsync(connection, transaction, otpId, ct);
            await transaction.CommitAsync(ct);
            return false;
        }

        if (!FixedTimeEquals(storedHash, HashCode(code)))
        {
            await using var failed = connection.CreateCommand();
            failed.Transaction = transaction;
            failed.CommandText = @"
                UPDATE otp_codes
                SET failed_attempts = failed_attempts + 1,
                    is_used = CASE WHEN failed_attempts + 1 >= @maxAttempts THEN 1 ELSE 0 END
                WHERE id = @id AND is_used = 0";
            failed.Parameters.AddWithValue("@maxAttempts", _options.MaxAttempts);
            failed.Parameters.AddWithValue("@id", otpId);
            await failed.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            return false;
        }

        await using var consume = connection.CreateCommand();
        consume.Transaction = transaction;
        consume.CommandText = "UPDATE otp_codes SET is_used = 1 WHERE id = @id AND is_used = 0";
        consume.Parameters.AddWithValue("@id", otpId);
        var consumed = await consume.ExecuteNonQueryAsync(ct) == 1;
        await transaction.CommitAsync(ct);
        return consumed;
    }

    private string HashCode(string code)
    {
        using var hmac = new HMACSHA256(_hashKey);
        return $"hmac-sha256:{Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(code))).ToLowerInvariant()}";
    }

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    private static async Task MarkUsedAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        long otpId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE otp_codes SET is_used = 1 WHERE id = @id";
        command.Parameters.AddWithValue("@id", otpId);
        await command.ExecuteNonQueryAsync(ct);
    }
}
