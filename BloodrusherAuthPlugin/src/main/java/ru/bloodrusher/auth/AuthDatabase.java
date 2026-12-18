package ru.bloodrusher.auth;

import javax.crypto.SecretKeyFactory;
import javax.crypto.spec.PBEKeySpec;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.security.SecureRandom;
import java.sql.Connection;
import java.sql.DriverManager;
import java.sql.PreparedStatement;
import java.sql.ResultSet;
import java.sql.SQLException;
import java.sql.Statement;
import java.time.Instant;
import java.util.ArrayList;
import java.util.Base64;
import java.util.List;
import java.util.UUID;

/**
 * Persistent account, profile, session and one-time ticket storage.
 * All mutating methods are synchronized because this is a small, single-server
 * authentication service and SQLite writes should be serialized.
 */
final class AuthDatabase {
    private static final int PASSWORD_ITERATIONS = 210_000;
    private static final int PASSWORD_KEY_BITS = 256;
    private static final int SALT_BYTES = 16;
    private static final int TOKEN_BYTES = 32;

    private final Path databasePath;
    private final int sessionDays;
    private final int ticketSeconds;
    private final SecureRandom random = new SecureRandom();

    AuthDatabase(Path databasePath, int sessionDays, int ticketSeconds) {
        this.databasePath = databasePath;
        this.sessionDays = Math.max(1, Math.min(sessionDays, 365));
        this.ticketSeconds = Math.max(15, Math.min(ticketSeconds, 600));
    }

    synchronized void initialize() throws IOException, SQLException {
        Path parent = databasePath.toAbsolutePath().getParent();
        if (parent != null) {
            Files.createDirectories(parent);
        }

        try (Connection connection = openConnection();
             Statement statement = connection.createStatement()) {
            statement.execute("PRAGMA journal_mode=WAL");
            statement.execute("""
                CREATE TABLE IF NOT EXISTS accounts (
                    account_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    login TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    password_salt BLOB NOT NULL,
                    password_hash BLOB NOT NULL,
                    created_at TEXT NOT NULL
                )
                """);
            statement.execute("""
                CREATE TABLE IF NOT EXISTS profiles (
                    profile_id TEXT PRIMARY KEY,
                    account_id INTEGER NOT NULL,
                    nickname TEXT NOT NULL COLLATE NOCASE UNIQUE,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY(account_id) REFERENCES accounts(account_id) ON DELETE CASCADE
                )
                """);
            statement.execute("""
                CREATE TABLE IF NOT EXISTS sessions (
                    token_hash TEXT PRIMARY KEY,
                    account_id INTEGER NOT NULL,
                    expires_at INTEGER NOT NULL,
                    FOREIGN KEY(account_id) REFERENCES accounts(account_id) ON DELETE CASCADE
                )
                """);
            statement.execute("""
                CREATE TABLE IF NOT EXISTS tickets (
                    ticket_hash TEXT PRIMARY KEY,
                    profile_id TEXT NOT NULL,
                    nickname TEXT NOT NULL COLLATE NOCASE,
                    expires_at INTEGER NOT NULL,
                    FOREIGN KEY(profile_id) REFERENCES profiles(profile_id) ON DELETE CASCADE
                )
                """);
            statement.execute("CREATE INDEX IF NOT EXISTS idx_profiles_account ON profiles(account_id)");
            statement.execute("CREATE INDEX IF NOT EXISTS idx_sessions_expiry ON sessions(expires_at)");
            statement.execute("CREATE INDEX IF NOT EXISTS idx_tickets_expiry ON tickets(expires_at)");
        }
    }

    synchronized AuthResult register(String login, String password) throws SQLException {
        byte[] salt = randomBytes(SALT_BYTES);
        byte[] passwordHash = hashPassword(password, salt);
        String createdAt = Instant.now().toString();

        try (Connection connection = openConnection()) {
            connection.setAutoCommit(false);
            try {
                long accountId;
                try (PreparedStatement insert = connection.prepareStatement(
                        "INSERT INTO accounts(login, password_salt, password_hash, created_at) VALUES(?, ?, ?, ?)")) {
                    insert.setString(1, login);
                    insert.setBytes(2, salt);
                    insert.setBytes(3, passwordHash);
                    insert.setString(4, createdAt);
                    insert.executeUpdate();
                }

                try (Statement query = connection.createStatement();
                     ResultSet result = query.executeQuery("SELECT last_insert_rowid()")) {
                    if (!result.next()) {
                        throw new SQLException("Could not read the new account ID");
                    }
                    accountId = result.getLong(1);
                }

                String token = createSession(connection, accountId);
                connection.commit();
                return new AuthResult(token, login);
            } catch (SQLException exception) {
                connection.rollback();
                if (isUniqueViolation(exception)) {
                    return null;
                }
                throw exception;
            }
        }
    }

    synchronized AuthResult login(String login, String password) throws SQLException {
        try (Connection connection = openConnection()) {
            long accountId;
            byte[] salt;
            byte[] expectedHash;
            try (PreparedStatement query = connection.prepareStatement(
                    "SELECT account_id, password_salt, password_hash FROM accounts WHERE login = ? COLLATE NOCASE")) {
                query.setString(1, login);
                try (ResultSet result = query.executeQuery()) {
                    if (!result.next()) {
                        return null;
                    }
                    accountId = result.getLong("account_id");
                    salt = result.getBytes("password_salt");
                    expectedHash = result.getBytes("password_hash");
                }
            }

            byte[] actualHash = hashPassword(password, salt);
            if (!MessageDigest.isEqual(expectedHash, actualHash)) {
                return null;
            }

            connection.setAutoCommit(false);
            String token = createSession(connection, accountId);
            connection.commit();
            return new AuthResult(token, login);
        }
    }

    synchronized Long validateSession(String accessToken) throws SQLException {
        if (accessToken == null || accessToken.isBlank()) {
            return null;
        }

        String tokenHash = sha256Hex(accessToken);
        long now = Instant.now().getEpochSecond();
        try (Connection connection = openConnection();
             PreparedStatement query = connection.prepareStatement(
                     "SELECT account_id FROM sessions WHERE token_hash = ? AND expires_at > ?")) {
            query.setString(1, tokenHash);
            query.setLong(2, now);
            try (ResultSet result = query.executeQuery()) {
                return result.next() ? result.getLong("account_id") : null;
            }
        }
    }

    synchronized void logout(String accessToken) throws SQLException {
        if (accessToken == null || accessToken.isBlank()) {
            return;
        }
        try (Connection connection = openConnection();
             PreparedStatement delete = connection.prepareStatement("DELETE FROM sessions WHERE token_hash = ?")) {
            delete.setString(1, sha256Hex(accessToken));
            delete.executeUpdate();
        }
    }

    synchronized List<ProfileRecord> getProfiles(long accountId) throws SQLException {
        List<ProfileRecord> profiles = new ArrayList<>();
        try (Connection connection = openConnection();
             PreparedStatement query = connection.prepareStatement(
                     "SELECT profile_id, nickname, created_at FROM profiles WHERE account_id = ? ORDER BY created_at ASC")) {
            query.setLong(1, accountId);
            try (ResultSet result = query.executeQuery()) {
                while (result.next()) {
                    profiles.add(new ProfileRecord(
                            result.getString("profile_id"),
                            result.getString("nickname"),
                            result.getString("created_at")));
                }
            }
        }
        return profiles;
    }

    synchronized ProfileRecord createProfile(long accountId, String nickname) throws SQLException {
        String id = UUID.randomUUID().toString();
        String createdAt = Instant.now().toString();
        try (Connection connection = openConnection();
             PreparedStatement insert = connection.prepareStatement(
                     "INSERT INTO profiles(profile_id, account_id, nickname, created_at) VALUES(?, ?, ?, ?)")) {
            insert.setString(1, id);
            insert.setLong(2, accountId);
            insert.setString(3, nickname);
            insert.setString(4, createdAt);
            insert.executeUpdate();
            return new ProfileRecord(id, nickname, createdAt);
        } catch (SQLException exception) {
            if (isUniqueViolation(exception)) {
                return null;
            }
            throw exception;
        }
    }

    synchronized TicketRecord createTicket(long accountId, String profileId) throws SQLException {
        try (Connection connection = openConnection()) {
            ProfileRecord profile;
            try (PreparedStatement query = connection.prepareStatement(
                    "SELECT profile_id, nickname, created_at FROM profiles WHERE profile_id = ? AND account_id = ?")) {
                query.setString(1, profileId);
                query.setLong(2, accountId);
                try (ResultSet result = query.executeQuery()) {
                    if (!result.next()) {
                        return null;
                    }
                    profile = new ProfileRecord(
                            result.getString("profile_id"),
                            result.getString("nickname"),
                            result.getString("created_at"));
                }
            }

            long now = Instant.now().getEpochSecond();
            long expiresAt = now + ticketSeconds;
            try (PreparedStatement cleanup = connection.prepareStatement("DELETE FROM tickets WHERE expires_at <= ?")) {
                cleanup.setLong(1, now);
                cleanup.executeUpdate();
            }

            String ticket = newOpaqueToken();
            try (PreparedStatement insert = connection.prepareStatement(
                    "INSERT INTO tickets(ticket_hash, profile_id, nickname, expires_at) VALUES(?, ?, ?, ?)")) {
                insert.setString(1, sha256Hex(ticket));
                insert.setString(2, profile.id());
                insert.setString(3, profile.nickname());
                insert.setLong(4, expiresAt);
                insert.executeUpdate();
            }
            return new TicketRecord(ticket, Instant.ofEpochSecond(expiresAt).toString());
        }
    }

    synchronized ProfileRecord consumeTicket(String ticket, String nickname) throws SQLException {
        if (ticket == null || ticket.isBlank() || nickname == null || nickname.isBlank()) {
            return null;
        }

        String ticketHash = sha256Hex(ticket);
        long now = Instant.now().getEpochSecond();
        try (Connection connection = openConnection()) {
            connection.setAutoCommit(false);
            try {
                ProfileRecord profile = null;
                try (PreparedStatement query = connection.prepareStatement("""
                        SELECT p.profile_id, p.nickname, p.created_at
                        FROM tickets t
                        INNER JOIN profiles p ON p.profile_id = t.profile_id
                        WHERE t.ticket_hash = ? AND t.nickname = ? COLLATE NOCASE AND t.expires_at > ?
                        """)) {
                    query.setString(1, ticketHash);
                    query.setString(2, nickname);
                    query.setLong(3, now);
                    try (ResultSet result = query.executeQuery()) {
                        if (result.next()) {
                            profile = new ProfileRecord(
                                    result.getString("profile_id"),
                                    result.getString("nickname"),
                                    result.getString("created_at"));
                        }
                    }
                }

                if (profile == null) {
                    connection.commit();
                    return null;
                }

                try (PreparedStatement delete = connection.prepareStatement(
                        "DELETE FROM tickets WHERE ticket_hash = ? AND expires_at > ?")) {
                    delete.setString(1, ticketHash);
                    delete.setLong(2, now);
                    if (delete.executeUpdate() != 1) {
                        connection.rollback();
                        return null;
                    }
                }

                connection.commit();
                return profile;
            } catch (SQLException exception) {
                connection.rollback();
                throw exception;
            }
        }
    }

    private String createSession(Connection connection, long accountId) throws SQLException {
        long now = Instant.now().getEpochSecond();
        try (PreparedStatement cleanup = connection.prepareStatement("DELETE FROM sessions WHERE expires_at <= ?")) {
            cleanup.setLong(1, now);
            cleanup.executeUpdate();
        }

        String token = newOpaqueToken();
        long expiresAt = now + sessionDays * 24L * 60L * 60L;
        try (PreparedStatement insert = connection.prepareStatement(
                "INSERT INTO sessions(token_hash, account_id, expires_at) VALUES(?, ?, ?)")) {
            insert.setString(1, sha256Hex(token));
            insert.setLong(2, accountId);
            insert.setLong(3, expiresAt);
            insert.executeUpdate();
        }
        return token;
    }

    private Connection openConnection() throws SQLException {
        Connection connection = DriverManager.getConnection("jdbc:sqlite:" + databasePath.toAbsolutePath());
        try (Statement statement = connection.createStatement()) {
            statement.execute("PRAGMA foreign_keys=ON");
            statement.execute("PRAGMA busy_timeout=5000");
        }
        return connection;
    }

    private byte[] hashPassword(String password, byte[] salt) {
        PBEKeySpec spec = new PBEKeySpec(password.toCharArray(), salt, PASSWORD_ITERATIONS, PASSWORD_KEY_BITS);
        try {
            return SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(spec).getEncoded();
        } catch (Exception exception) {
            throw new IllegalStateException("Password hashing is unavailable", exception);
        } finally {
            spec.clearPassword();
        }
    }

    private String newOpaqueToken() {
        return Base64.getUrlEncoder().withoutPadding().encodeToString(randomBytes(TOKEN_BYTES));
    }

    private byte[] randomBytes(int size) {
        byte[] bytes = new byte[size];
        random.nextBytes(bytes);
        return bytes;
    }

    private static String sha256Hex(String value) {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(value.getBytes(java.nio.charset.StandardCharsets.UTF_8));
            StringBuilder output = new StringBuilder(digest.length * 2);
            for (byte item : digest) {
                output.append(String.format("%02x", item));
            }
            return output.toString();
        } catch (NoSuchAlgorithmException exception) {
            throw new IllegalStateException("SHA-256 is unavailable", exception);
        }
    }

    private static boolean isUniqueViolation(SQLException exception) {
        SQLException current = exception;
        while (current != null) {
            String message = current.getMessage();
            if (current.getErrorCode() == 19 || (message != null && message.toLowerCase().contains("unique constraint"))) {
                return true;
            }
            current = current.getNextException();
        }
        return false;
    }

    record AuthResult(String accessToken, String login) { }
    record ProfileRecord(String id, String nickname, String createdAt) { }
    record TicketRecord(String ticket, String expiresAt) { }
}
