using Microsoft.Extensions.Options;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using skpd_multi_tenant_api.Models;
using skpd_multi_tenant_api.Options;
using MySqlConnector;
using System.Data;

namespace skpd_multi_tenant_api.Services;

public interface IAuthService
{
    Task<LoginResult> LoginAsync(
        LoginRequest request,
        int? tenantSkpdId,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken = default);

    Task<LoginResult> VerifyOtpAndLoginAsync(
        VerifyOtpRequest request,
        int? tenantSkpdId,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken = default);

    Task<LoginResponse?> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default);

    Task<bool> LogoutAsync(
        string refreshToken,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken = default);
}

public sealed class AuthService(
    IMySqlConnectionFactory connectionFactory,
    IOptions<JwtOptions> jwtOptions,
    IOptions<RefreshTokenCompatibilityOptions> refreshTokenCompatibilityOptions,
    TimeProvider timeProvider,
    IOtpService otpService,
    IEmailService emailService) : IAuthService
{
    private readonly JwtOptions _jwtOptions = jwtOptions.Value;
    private readonly RefreshTokenCompatibilityOptions _refreshTokenCompatibilityOptions =
        refreshTokenCompatibilityOptions.Value;
    const string DummyHash = "$2a$11$abcdefghijklmnopqrstuv123456789012345678901234";

    public async Task<LoginResult> LoginAsync(
        LoginRequest request,
        int? tenantSkpdId,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            await connectionFactory.CreateOpenConnectionAsync(cancellationToken);

        // 1️⃣ Rate limit per IP
        await using (var rateCmd = connection.CreateCommand())
        {
            rateCmd.CommandText = @"
            SELECT COUNT(*) FROM login_attempts_ip
            WHERE ip_address = @ip
              AND attempt_time > (UTC_TIMESTAMP() - INTERVAL 1 MINUTE)";
            rateCmd.Parameters.AddWithValue("@ip", ipAddress);

            var count = Convert.ToInt32(
                await rateCmd.ExecuteScalarAsync(cancellationToken));

            if (count >= 10)
                return LoginResult.Invalid();
        }

        // 2️⃣ Fetch user
        await using var command = connection.CreateCommand();
        command.CommandText = @"
        SELECT id, skpd_id, username, email, password_hash,
               is_active, failed_login_attempt,
               lockout_until, last_failed_login, last_login
        FROM users
        WHERE (username = @identity OR email = @identity)
          AND deleted_at IS NULL
        LIMIT 1;";
        command.Parameters.AddWithValue("@identity", request.UsernameOrEmail);

        AuthUser? user = null;

        await using (var reader =
            await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                user = new AuthUser
                {
                    Id = reader.GetInt64("id"),
                    SkpdId = reader.IsDBNull("skpd_id")
                        ? null
                        : reader.GetInt32("skpd_id"),
                    Username = reader.GetString("username"),
                    Email = reader.GetString("email"),
                    PasswordHash = reader.GetString("password_hash"),
                    IsActive = reader.GetBoolean("is_active"),
                    FailedLoginAttempt = reader.GetInt32("failed_login_attempt"),
                    LockoutUntil = reader.IsDBNull("lockout_until")
                        ? null
                        : reader.GetDateTime("lockout_until")
                };
            }
        }

        // 3️⃣ Constant-time protection
        var hashToVerify = user?.PasswordHash ?? DummyHash;
        var passwordValid =
            BCrypt.Net.BCrypt.Verify(request.Password, hashToVerify);

        if (user == null)
        {
            await InsertLoginAttempt(connection, null, ipAddress, userAgent, false, "user_not_found", cancellationToken);
            await InsertAuditLog(connection,
                null, tenantSkpdId, request.UsernameOrEmail,
                ipAddress, userAgent, "failed", "invalid_credentials",
                cancellationToken);

            return LoginResult.Invalid();
        }

        if (!passwordValid)
        {
            await HandleFailedLogin(connection, user, cancellationToken);
            await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, false, "invalid_password", cancellationToken);
            await InsertAuditLog(connection,
                user.Id, user.SkpdId, request.UsernameOrEmail,
                ipAddress, userAgent, "failed", "invalid_password",
                cancellationToken);

            return LoginResult.Invalid();
        }

        if (!user.IsActive)
        {
            await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, false, "account_inactive", cancellationToken);
            return LoginResult.Invalid();
        }

        if (user.LockoutUntil.HasValue &&
            user.LockoutUntil > DateTime.UtcNow)
        {
            await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, false, "account_locked", cancellationToken);
            await InsertAuditLog(connection,
                user.Id, user.SkpdId, request.UsernameOrEmail,
                ipAddress, userAgent, "locked", "account_locked",
                cancellationToken);

            return LoginResult.Locked();
        }

        if (tenantSkpdId.HasValue &&
            user.SkpdId != tenantSkpdId)
        {
            await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, false, "tenant_mismatch", cancellationToken);
            return LoginResult.Invalid();
        }

        // 4️⃣ Credentials valid → send OTP
        var otpCode = await otpService.GenerateAndStoreAsync(
            connection, user.Email, "login", cancellationToken);

        await emailService.SendOtpAsync(user.Email, otpCode, cancellationToken);

        await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, true, "otp_sent", cancellationToken);
        await InsertAuditLog(connection,
            user.Id, user.SkpdId, request.UsernameOrEmail,
            ipAddress, userAgent, "otp_sent", "credentials_valid",
            cancellationToken);

        return LoginResult.OtpSent(user.Email);
    }

    public async Task<LoginResult> VerifyOtpAndLoginAsync(
        VerifyOtpRequest request,
        int? tenantSkpdId,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            await connectionFactory.CreateOpenConnectionAsync(cancellationToken);

        // Rate limit
        await using (var rateCmd = connection.CreateCommand())
        {
            rateCmd.CommandText = @"
            SELECT COUNT(*) FROM login_attempts_ip
            WHERE ip_address = @ip
              AND attempt_time > (UTC_TIMESTAMP() - INTERVAL 1 MINUTE)";
            rateCmd.Parameters.AddWithValue("@ip", ipAddress);

            var count = Convert.ToInt32(
                await rateCmd.ExecuteScalarAsync(cancellationToken));

            if (count >= 10)
                return LoginResult.Invalid();
        }

        // Fetch user by username or email first to get real email
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
        SELECT id, skpd_id, username, email, password_hash,
               is_active, failed_login_attempt,
               lockout_until, last_failed_login, last_login
        FROM users
        WHERE (username = @identity OR email = @identity)
          AND deleted_at IS NULL
        LIMIT 1;";
        cmd.Parameters.AddWithValue("@identity", request.UsernameOrEmail);

        AuthUser? user = null;

        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                user = new AuthUser
                {
                    Id = reader.GetInt64("id"),
                    SkpdId = reader.IsDBNull("skpd_id")
                        ? null
                        : reader.GetInt32("skpd_id"),
                    Username = reader.GetString("username"),
                    Email = reader.GetString("email"),
                    PasswordHash = reader.GetString("password_hash"),
                    IsActive = reader.GetBoolean("is_active"),
                    FailedLoginAttempt = reader.GetInt32("failed_login_attempt"),
                    LockoutUntil = reader.IsDBNull("lockout_until")
                        ? null
                        : reader.GetDateTime("lockout_until")
                };
            }
        }

        if (user == null || !user.IsActive)
        {
            await InsertLoginAttempt(connection, request.UsernameOrEmail, ipAddress, userAgent, false, "user_not_found", cancellationToken);
            return LoginResult.Invalid();
        }

        if (tenantSkpdId.HasValue && user.SkpdId != tenantSkpdId)
        {
            await InsertLoginAttempt(connection, request.UsernameOrEmail, ipAddress, userAgent, false, "tenant_mismatch", cancellationToken);
            return LoginResult.Invalid();
        }

        // Verify OTP code
        var otpValid = await otpService.VerifyAsync(
            connection, user.Email, request.Code, "login", cancellationToken);

        if (!otpValid)
        {
            await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, false, "invalid_otp", cancellationToken);
            await InsertAuditLog(connection,
                user.Id, user.SkpdId, request.UsernameOrEmail,
                ipAddress, userAgent, "failed", "invalid_otp",
                cancellationToken);
            return LoginResult.Invalid();
        }

        // OTP valid → issue tokens
        await ResetFailedLogin(connection, user.Id, cancellationToken);
        await LoadUserRolesAsync(connection, user, cancellationToken);
        await LoadUserPermissionsAsync(connection, user, cancellationToken);

        var response = await CreateTokensAndStoreRefreshTokenAsync(
            connection, user, cancellationToken);

        await InsertLoginAttempt(connection, user.Email, ipAddress, userAgent, true, null, cancellationToken);
        await InsertAuditLog(connection,
            user.Id, user.SkpdId, request.UsernameOrEmail,
            ipAddress, userAgent, "success", "authenticated",
            cancellationToken);

        return LoginResult.Success(response);
    }

    public async Task<LoginResponse?> RefreshTokenAsync(
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var refreshTokenHash = HashRefreshToken(refreshToken);
        var allowLegacyPlaintext = IsLegacyPlaintextCompatibilityEnabled();

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $@"
            SELECT rt.id AS token_id, rt.user_id, rt.expires_at, rt.revoked,
                   u.id, u.skpd_id, u.username, u.email, u.password_hash,
                   u.is_active, u.failed_login_attempt, u.lockout_until
            FROM refresh_tokens rt
            JOIN users u ON u.id = rt.user_id
            WHERE {(allowLegacyPlaintext ? "(rt.token = @tokenHash OR rt.token = @legacyToken)" : "rt.token = @tokenHash")}
              AND u.deleted_at IS NULL
            ORDER BY (rt.token = @tokenHash) DESC
            LIMIT 1
            FOR UPDATE";
        cmd.Parameters.AddWithValue("@tokenHash", refreshTokenHash);
        if (allowLegacyPlaintext)
            cmd.Parameters.AddWithValue("@legacyToken", refreshToken);

        long tokenId = 0;
        AuthUser? user = null;
        DateTime expiresAt = default;
        bool revoked = false;
        var found = false;

        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                found = true;
                tokenId = reader.GetInt64("token_id");
                expiresAt = reader.GetDateTime("expires_at");
                revoked = reader.GetBoolean("revoked");

                user = new AuthUser
                {
                    Id = reader.GetInt64("id"),
                    SkpdId = reader.IsDBNull(reader.GetOrdinal("skpd_id"))
                        ? null
                        : reader.GetInt32("skpd_id"),
                    Username = reader.GetString("username"),
                    Email = reader.GetString("email"),
                    PasswordHash = reader.GetString("password_hash"),
                    IsActive = reader.GetBoolean("is_active"),
                    FailedLoginAttempt = reader.GetInt32("failed_login_attempt"),
                    LockoutUntil = reader.IsDBNull(reader.GetOrdinal("lockout_until"))
                        ? null
                        : reader.GetDateTime("lockout_until")
                };
            }
        }

        if (!found || user is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        if (revoked || expiresAt < timeProvider.GetUtcNow().UtcDateTime || !user.IsActive)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await using var revokeCmd = connection.CreateCommand();
        revokeCmd.Transaction = transaction;
        revokeCmd.CommandText = "UPDATE refresh_tokens SET revoked = 1 WHERE id = @id AND revoked = 0";
        revokeCmd.Parameters.AddWithValue("@id", tokenId);
        if (await revokeCmd.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await LoadUserRolesAsync(connection, user, cancellationToken, transaction);
        await LoadUserPermissionsAsync(connection, user, cancellationToken, transaction);
        var response = await CreateTokensAndStoreRefreshTokenAsync(
            connection,
            user,
            cancellationToken,
            transaction);

        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    public async Task<bool> LogoutAsync(
        string refreshToken,
        string ipAddress,
        string userAgent,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(refreshToken))
            return false;

        await using var connection = await connectionFactory.CreateOpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var refreshTokenHash = HashRefreshToken(refreshToken);
        var allowLegacyPlaintext = IsLegacyPlaintextCompatibilityEnabled();

        long tokenId = 0;
        long userId = 0;
        int? skpdId = null;
        string identity = string.Empty;
        bool revoked = false;
        var found = false;

        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = $@"
                SELECT rt.id, rt.revoked, u.id AS user_id, u.skpd_id, u.username
                FROM refresh_tokens rt
                INNER JOIN users u ON u.id = rt.user_id
                WHERE {(allowLegacyPlaintext ? "(rt.token = @tokenHash OR rt.token = @legacyToken)" : "rt.token = @tokenHash")}
                ORDER BY (rt.token = @tokenHash) DESC
                LIMIT 1
                FOR UPDATE";
            select.Parameters.AddWithValue("@tokenHash", refreshTokenHash);
            if (allowLegacyPlaintext)
                select.Parameters.AddWithValue("@legacyToken", refreshToken);

            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                found = true;
                tokenId = reader.GetInt64("id");
                revoked = reader.GetBoolean("revoked");
                userId = reader.GetInt64("user_id");
                skpdId = reader.IsDBNull("skpd_id") ? null : reader.GetInt32("skpd_id");
                identity = reader.GetString("username");
            }
        }

        if (!found)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        if (!revoked)
        {
            await using var revoke = connection.CreateCommand();
            revoke.Transaction = transaction;
            revoke.CommandText = @"
                UPDATE refresh_tokens
                SET revoked = 1
                WHERE id = @id AND revoked = 0";
            revoke.Parameters.AddWithValue("@id", tokenId);
            await revoke.ExecuteNonQueryAsync(cancellationToken);

            await using var audit = connection.CreateCommand();
            audit.Transaction = transaction;
            audit.CommandText = @"
                INSERT INTO audit_logs
                    (user_id, skpd_id, action, event_type, status, reason, identity,
                     entity_type, entity_id, ip_address, user_agent, created_at)
                VALUES
                    (@userId, @skpdId, 'LOGOUT', 'auth.logout', 'success', 'refresh_token_revoked', @identity,
                     'refresh_token', @tokenId, @ip, @userAgent, UTC_TIMESTAMP())";
            audit.Parameters.AddWithValue("@userId", userId);
            audit.Parameters.AddWithValue("@skpdId", skpdId.HasValue ? (object)skpdId.Value : DBNull.Value);
            audit.Parameters.AddWithValue("@identity", identity);
            audit.Parameters.AddWithValue("@tokenId", tokenId);
            audit.Parameters.AddWithValue("@ip", ipAddress);
            audit.Parameters.AddWithValue("@userAgent", userAgent);
            await audit.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return !revoked;
    }

    private async Task LoadUserRolesAsync(
        MySqlConnection connection,
        AuthUser user,
        CancellationToken cancellationToken,
        MySqlTransaction? transaction = null)
    {
        await using var roleCommand = connection.CreateCommand();
        roleCommand.Transaction = transaction;
        roleCommand.CommandText = @"
        SELECT r.name
        FROM roles r
        JOIN user_roles ur ON ur.role_id = r.id
        WHERE ur.user_id = @userId
          AND (r.skpd_id = @skpdId OR r.skpd_id IS NULL);";

        roleCommand.Parameters.AddWithValue("@userId", user.Id);
        roleCommand.Parameters.AddWithValue("@skpdId", user.SkpdId);

        await using var reader = await roleCommand.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            user.Roles.Add(reader.GetString("name"));
        }
    }

    private async Task LoadUserPermissionsAsync(
        MySqlConnection connection,
        AuthUser user,
        CancellationToken cancellationToken,
        MySqlTransaction? transaction = null)
    {
        await using var permCmd = connection.CreateCommand();
        permCmd.Transaction = transaction;
        permCmd.CommandText = @"
        SELECT DISTINCT p.name
        FROM permissions p
        JOIN role_permissions rp ON rp.permission_id = p.id
        JOIN roles r ON r.id = rp.role_id
        JOIN user_roles ur ON ur.role_id = r.id
        WHERE ur.user_id = @userId
          AND (r.skpd_id = @skpdId OR r.skpd_id IS NULL);";

        permCmd.Parameters.AddWithValue("@userId", user.Id);
        permCmd.Parameters.AddWithValue("@skpdId", user.SkpdId);

        await using var reader = await permCmd.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            user.Permissions.Add(reader.GetString("name"));
        }
    }

    private async Task<LoginResponse> CreateTokensAndStoreRefreshTokenAsync(
        MySqlConnection connection,
        AuthUser user,
        CancellationToken cancellationToken,
        MySqlTransaction? transaction = null)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var accessTokenExpiry = now.AddMinutes(_jwtOptions.ExpiryMinutes);
        var refreshTokenExpiry = now.AddDays(_jwtOptions.RefreshTokenExpiryDays);
        var refreshToken = GenerateRefreshToken();

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(JwtRegisteredClaimNames.UniqueName, user.Username),
            new("skpd_id", user.SkpdId?.ToString() ?? string.Empty),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        foreach (var role in user.Roles)
        {
            claims.Add(new Claim("role", role));
        }

        foreach (var permission in user.Permissions)
        {
            claims.Add(new Claim("permission", permission));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtOptions.SecretKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(
            issuer: _jwtOptions.Issuer,
            audience: _jwtOptions.Audience,
            claims: claims,
            expires: accessTokenExpiry,
            signingCredentials: creds);

        await using var insertRefreshTokenCommand = connection.CreateCommand();
        insertRefreshTokenCommand.Transaction = transaction;
        insertRefreshTokenCommand.CommandText = @"INSERT INTO refresh_tokens (user_id, token, expires_at, revoked)
                                                 VALUES (@userId, @token, @expiresAt, 0)";
        insertRefreshTokenCommand.Parameters.AddWithValue("@userId", user.Id);
        insertRefreshTokenCommand.Parameters.AddWithValue("@token", HashRefreshToken(refreshToken));
        insertRefreshTokenCommand.Parameters.AddWithValue("@expiresAt", refreshTokenExpiry);
        await insertRefreshTokenCommand.ExecuteNonQueryAsync(cancellationToken);

        return new LoginResponse
        {
            AccessToken = new JwtSecurityTokenHandler().WriteToken(jwt),
            ExpiresAtUtc = accessTokenExpiry,
            RefreshToken = refreshToken,
            RefreshTokenExpiresAtUtc = refreshTokenExpiry,
            SkpdId = user.SkpdId,
            Username = user.Username
        };
    }

    private static string GenerateRefreshToken()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
    }

    internal static string HashRefreshToken(string refreshToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken));
        return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    internal bool IsLegacyPlaintextCompatibilityEnabled() =>
        timeProvider.GetUtcNow() < _refreshTokenCompatibilityOptions.PlaintextCompatibilityCutoffUtc;

    private async Task HandleFailedLogin(MySqlConnection connection, AuthUser user, CancellationToken ct)
    {
        var newCount = user.FailedLoginAttempt + 1;
        DateTime? lockout = null;

        if (newCount >= 5 && newCount < 10)
            lockout = DateTime.UtcNow.AddMinutes(15);
        else if (newCount >= 10 && newCount < 20)
            lockout = DateTime.UtcNow.AddHours(1);
        else if (newCount >= 20)
            lockout = DateTime.UtcNow.AddHours(24);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
        UPDATE users
        SET failed_login_attempt = @count,
            last_failed_login = UTC_TIMESTAMP(),
            lockout_until = @lockout
        WHERE id = @id";

        cmd.Parameters.AddWithValue("@count", newCount);
        cmd.Parameters.AddWithValue("@lockout", lockout);
        cmd.Parameters.AddWithValue("@id", user.Id);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task ResetFailedLogin(MySqlConnection connection, long userId, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
        UPDATE users
        SET failed_login_attempt = 0,
            lockout_until = NULL,
            last_login = UTC_TIMESTAMP()
        WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", userId);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertLoginAttempt(
        MySqlConnection connection,
        string? email,
        string ipAddress,
        string userAgent,
        bool success,
        string? failureReason,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
        INSERT INTO login_attempts_ip (email, ip_address, user_agent, success, failure_reason, attempt_time)
        VALUES (@email, @ip, @ua, @success, @reason, UTC_TIMESTAMP())";
        cmd.Parameters.AddWithValue("@email", (object?)email ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ip", ipAddress);
        cmd.Parameters.AddWithValue("@ua", userAgent);
        cmd.Parameters.AddWithValue("@success", success ? 1 : 0);
        cmd.Parameters.AddWithValue("@reason", (object?)failureReason ?? DBNull.Value);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task InsertAuditLog(
        MySqlConnection connection,
        long? userId,
        int? skpdId,
        string identity,
        string ip,
        string userAgent,
        string status,
        string reason,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
        INSERT INTO audit_logs
        (user_id, skpd_id, action, event_type, status, reason, identity,
         entity_type, entity_id, ip_address, user_agent, created_at)
        VALUES
        (@uid, @skpd, @action, @eventType, @status, @reason, @identity,
         NULL, NULL, @ip, @ua, UTC_TIMESTAMP())";

        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@skpd", skpdId);
        cmd.Parameters.AddWithValue("@action", "LOGIN_ATTEMPT");
        cmd.Parameters.AddWithValue("@eventType", "auth.login");
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@reason", reason);
        cmd.Parameters.AddWithValue("@identity", identity);
        cmd.Parameters.AddWithValue("@ip", ip);
        cmd.Parameters.AddWithValue("@ua", userAgent);

        await cmd.ExecuteNonQueryAsync(ct);
    }
}
