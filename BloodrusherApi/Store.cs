using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace BloodrusherApi;

public sealed class Store
{
    private readonly string _connectionString = "Data Source=data/bloodrusher.db;Cache=Shared";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory("data");
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS accounts (
                id TEXT PRIMARY KEY,
                login TEXT NOT NULL COLLATE NOCASE UNIQUE,
                password_salt TEXT NOT NULL,
                password_hash TEXT NOT NULL,
                created_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS sessions (
                token_hash TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                expires_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sessions_account ON sessions(account_id);
            CREATE TABLE IF NOT EXISTS profiles (
                id TEXT PRIMARY KEY,
                account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
                nickname TEXT NOT NULL COLLATE NOCASE UNIQUE,
                created_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_profiles_account ON profiles(account_id);
            CREATE TABLE IF NOT EXISTS tickets (
                token_hash TEXT PRIMARY KEY,
                profile_id TEXT NOT NULL REFERENCES profiles(id) ON DELETE CASCADE,
                nickname TEXT NOT NULL COLLATE NOCASE,
                expires_at INTEGER NOT NULL,
                consumed_at INTEGER NULL
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string?> RegisterAsync(string login, string password)
    {
        var id = Guid.NewGuid();
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = HashPassword(password, salt);
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO accounts(id,login,password_salt,password_hash,created_at) VALUES($id,$login,$salt,$hash,$now)";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.Parameters.AddWithValue("$login", login);
            command.Parameters.AddWithValue("$salt", Convert.ToBase64String(salt));
            command.Parameters.AddWithValue("$hash", Convert.ToBase64String(hash));
            command.Parameters.AddWithValue("$now", Now());
            await command.ExecuteNonQueryAsync();
            return await CreateSessionAsync(connection, id);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return null;
        }
    }

    public async Task<string?> LoginAsync(string login, string password)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,password_salt,password_hash FROM accounts WHERE login=$login COLLATE NOCASE";
        command.Parameters.AddWithValue("$login", login);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;

        var accountId = Guid.Parse(reader.GetString(0));
        var salt = Convert.FromBase64String(reader.GetString(1));
        var expected = Convert.FromBase64String(reader.GetString(2));
        if (!CryptographicOperations.FixedTimeEquals(HashPassword(password, salt), expected))
            return null;
        await reader.DisposeAsync();
        return await CreateSessionAsync(connection, accountId);
    }

    public async Task<Guid?> ValidateSessionAsync(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT account_id FROM sessions WHERE token_hash=$hash AND expires_at>$now";
        command.Parameters.AddWithValue("$hash", HashToken(token));
        command.Parameters.AddWithValue("$now", Now());
        var value = await command.ExecuteScalarAsync();
        return value is string id && Guid.TryParse(id, out var guid) ? guid : null;
    }

    public async Task RevokeSessionAsync(string token)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sessions WHERE token_hash=$hash";
        command.Parameters.AddWithValue("$hash", HashToken(token));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<List<ProfileDto>> GetProfilesAsync(Guid accountId)
    {
        var list = new List<ProfileDto>();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,nickname,created_at FROM profiles WHERE account_id=$account ORDER BY created_at";
        command.Parameters.AddWithValue("$account", accountId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            list.Add(new ProfileDto(Guid.Parse(reader.GetString(0)), reader.GetString(1),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2))));
        return list;
    }

    public async Task<ProfileDto?> CreateProfileAsync(Guid accountId, string nickname)
    {
        var id = Guid.NewGuid();
        var now = Now();
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO profiles(id,account_id,nickname,created_at) VALUES($id,$account,$nickname,$now)";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.Parameters.AddWithValue("$account", accountId.ToString("D"));
            command.Parameters.AddWithValue("$nickname", nickname);
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync();
            return new ProfileDto(id, nickname, DateTimeOffset.FromUnixTimeSeconds(now));
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            return null;
        }
    }

    public async Task<TicketDto?> CreateTicketAsync(Guid accountId, Guid profileId)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT nickname FROM profiles WHERE id=$id AND account_id=$account";
        query.Parameters.AddWithValue("$id", profileId.ToString("D"));
        query.Parameters.AddWithValue("$account", accountId.ToString("D"));
        var nickname = await query.ExecuteScalarAsync() as string;
        if (nickname is null) return null;

        var token = CreateRandomToken();
        var expires = Now() + 90;
        await using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO tickets(token_hash,profile_id,nickname,expires_at,consumed_at) VALUES($hash,$profile,$nickname,$expires,NULL)";
        insert.Parameters.AddWithValue("$hash", HashToken(token));
        insert.Parameters.AddWithValue("$profile", profileId.ToString("D"));
        insert.Parameters.AddWithValue("$nickname", nickname);
        insert.Parameters.AddWithValue("$expires", expires);
        await insert.ExecuteNonQueryAsync();
        return new TicketDto(token, DateTimeOffset.FromUnixTimeSeconds(expires));
    }

    public async Task<ProfileDto?> ConsumeTicketAsync(string token, string nickname)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        try
        {
            await using var query = connection.CreateCommand();
            query.Transaction = (SqliteTransaction)transaction;
            query.CommandText = """
                SELECT p.id,p.nickname,t.expires_at,t.consumed_at
                FROM tickets t JOIN profiles p ON p.id=t.profile_id
                WHERE t.token_hash=$hash
                """;
            query.Parameters.AddWithValue("$hash", HashToken(token));
            await using var reader = await query.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                await reader.DisposeAsync();
                await transaction.RollbackAsync();
                return null;
            }

            var profileId = Guid.Parse(reader.GetString(0));
            var storedNickname = reader.GetString(1);
            var expiresAt = reader.GetInt64(2);
            var alreadyConsumed = !reader.IsDBNull(3);
            await reader.DisposeAsync();

            if (alreadyConsumed || expiresAt <= Now()
                || !storedNickname.Equals(nickname, StringComparison.OrdinalIgnoreCase))
            {
                await using var consumeBad = connection.CreateCommand();
                consumeBad.Transaction = (SqliteTransaction)transaction;
                consumeBad.CommandText = "UPDATE tickets SET consumed_at=$now WHERE token_hash=$hash AND consumed_at IS NULL";
                consumeBad.Parameters.AddWithValue("$now", Now());
                consumeBad.Parameters.AddWithValue("$hash", HashToken(token));
                await consumeBad.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
                return null;
            }

            await using var consume = connection.CreateCommand();
            consume.Transaction = (SqliteTransaction)transaction;
            consume.CommandText = "UPDATE tickets SET consumed_at=$now WHERE token_hash=$hash AND consumed_at IS NULL";
            consume.Parameters.AddWithValue("$now", Now());
            consume.Parameters.AddWithValue("$hash", HashToken(token));
            var changed = await consume.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
            return changed == 1
                ? new ProfileDto(profileId, storedNickname, DateTimeOffset.UtcNow)
                : null;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    private static async Task<string> CreateSessionAsync(SqliteConnection connection, Guid accountId)
    {
        var token = CreateRandomToken();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO sessions(token_hash,account_id,expires_at) VALUES($hash,$account,$expires)";
        command.Parameters.AddWithValue("$hash", HashToken(token));
        command.Parameters.AddWithValue("$account", accountId.ToString("D"));
        command.Parameters.AddWithValue("$expires", Now() + 60 * 60 * 24 * 30);
        await command.ExecuteNonQueryAsync();
        return token;
    }

    private static byte[] HashPassword(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 310_000, HashAlgorithmName.SHA256, 32);

    private static string CreateRandomToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

public sealed record ProfileDto(Guid Id, string Nickname, DateTimeOffset CreatedAt);
public sealed record TicketDto(string Ticket, DateTimeOffset ExpiresAt);