package ru.bloodrusher.auth;

import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.sun.net.httpserver.Headers;
import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;

import java.io.IOException;
import java.io.InputStream;
import java.net.InetSocketAddress;
import java.nio.charset.StandardCharsets;
import java.time.Instant;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicLong;
import java.util.logging.Level;
import java.util.logging.Logger;
import java.util.regex.Pattern;

/**
 * Small HTTP API hosted inside the Paper plugin process.
 * It deliberately implements the same routes consumed by Bloodrusher Launcher.
 */
final class ApiServer implements AutoCloseable {
    private static final int MAX_BODY_BYTES = 16 * 1024;
    private static final Pattern LOGIN_PATTERN = Pattern.compile("^[A-Za-z0-9_.-]{3,32}$");
    private static final Pattern NICKNAME_PATTERN = Pattern.compile("^[A-Za-z0-9_]{3,16}$");

    private final AuthDatabase database;
    private final String bindAddress;
    private final int port;
    private final int requestsPerMinute;
    private final Logger logger;
    private final ConcurrentHashMap<String, RateWindow> authRequests = new ConcurrentHashMap<>();
    private final AtomicLong requestCounter = new AtomicLong();

    private HttpServer server;
    private ExecutorService executor;

    ApiServer(AuthDatabase database, String bindAddress, int port, int requestsPerMinute, Logger logger) {
        this.database = database;
        this.bindAddress = bindAddress;
        this.port = port;
        this.requestsPerMinute = Math.max(3, Math.min(requestsPerMinute, 120));
        this.logger = logger;
    }

    void start() throws IOException {
        server = HttpServer.create(new InetSocketAddress(bindAddress, port), 64);
        executor = Executors.newFixedThreadPool(8, runnable -> {
            Thread thread = new Thread(runnable, "Bloodrusher-API");
            thread.setDaemon(true);
            return thread;
        });
        server.setExecutor(executor);
        server.createContext("/", this::handle);
        server.start();
    }

    @Override
    public void close() {
        if (server != null) {
            server.stop(1);
            server = null;
        }
        if (executor != null) {
            executor.shutdownNow();
            executor = null;
        }
    }

    private void handle(HttpExchange exchange) {
        try {
            String path = exchange.getRequestURI().getPath();
            String method = exchange.getRequestMethod();

            if ("OPTIONS".equalsIgnoreCase(method)) {
                sendEmpty(exchange, 204);
                return;
            }

            if ("/health".equals(path)) {
                requireMethod(method, "GET");
                sendJson(exchange, 200, Map.of(
                        "service", "Bloodrusher API",
                        "status", "ok"));
                return;
            }

            switch (path) {
                case "/api/auth/register" -> {
                    requireMethod(method, "POST");
                    handleRegister(exchange);
                }
                case "/api/auth/login" -> {
                    requireMethod(method, "POST");
                    handleLogin(exchange);
                }
                case "/api/auth/logout" -> {
                    requireMethod(method, "POST");
                    String token = bearerToken(exchange);
                    if (token == null) {
                        throw new ApiException(401, "Необходимо войти в Bloodrusher ID.");
                    }
                    database.logout(token);
                    sendJson(exchange, 200, Map.of("success", true));
                }
                case "/api/profiles" -> {
                    if ("GET".equalsIgnoreCase(method)) {
                        handleGetProfiles(exchange);
                    } else if ("POST".equalsIgnoreCase(method)) {
                        handleCreateProfile(exchange);
                    } else {
                        throw new ApiException(405, "Метод не поддерживается.");
                    }
                }
                case "/api/tickets" -> {
                    requireMethod(method, "POST");
                    handleCreateTicket(exchange);
                }
                default -> throw new ApiException(404, "Маршрут API не найден.");
            }
        } catch (ApiException exception) {
            safeSendError(exchange, exception.status, exception.getMessage());
        } catch (Exception exception) {
            logger.log(Level.SEVERE, "Bloodrusher API request failed for " + exchange.getRequestURI().getPath(), exception);
            safeSendError(exchange, 500, "Внутренняя ошибка сервера авторизации.");
        } finally {
            exchange.close();
        }
    }

    private void handleRegister(HttpExchange exchange) throws Exception {
        enforceAuthRateLimit(exchange);
        JsonObject body = readJson(exchange);
        String login = readString(body, "login").trim();
        String password = readString(body, "password");

        if (!LOGIN_PATTERN.matcher(login).matches()) {
            throw new ApiException(400, "Логин должен содержать 3–32 символа: латиницу, цифры, точку, дефис или подчёркивание.");
        }
        if (password.length() < 10 || password.length() > 128) {
            throw new ApiException(400, "Пароль должен содержать от 10 до 128 символов.");
        }

        AuthDatabase.AuthResult result = database.register(login, password);
        if (result == null) {
            throw new ApiException(409, "Этот логин уже занят.");
        }

        sendJson(exchange, 201, Map.of("accessToken", result.accessToken(), "login", result.login()));
    }

    private void handleLogin(HttpExchange exchange) throws Exception {
        enforceAuthRateLimit(exchange);
        JsonObject body = readJson(exchange);
        String login = readString(body, "login").trim();
        String password = readString(body, "password");

        if (!LOGIN_PATTERN.matcher(login).matches() || password.isEmpty() || password.length() > 128) {
            throw new ApiException(400, "Проверьте логин и пароль.");
        }

        AuthDatabase.AuthResult result = database.login(login, password);
        if (result == null) {
            throw new ApiException(401, "Неверный логин или пароль.");
        }

        sendJson(exchange, 200, Map.of("accessToken", result.accessToken(), "login", result.login()));
    }

    private void handleGetProfiles(HttpExchange exchange) throws Exception {
        long accountId = requireAccount(exchange);
        List<Map<String, Object>> response = new ArrayList<>();
        for (AuthDatabase.ProfileRecord profile : database.getProfiles(accountId)) {
            response.add(profileJson(profile));
        }
        sendJson(exchange, 200, response);
    }

    private void handleCreateProfile(HttpExchange exchange) throws Exception {
        long accountId = requireAccount(exchange);
        JsonObject body = readJson(exchange);
        String nickname = readString(body, "nickname").trim();

        if (!NICKNAME_PATTERN.matcher(nickname).matches()) {
            throw new ApiException(400, "Ник должен содержать 3–16 латинских букв, цифр или подчёркиваний.");
        }

        AuthDatabase.ProfileRecord profile = database.createProfile(accountId, nickname);
        if (profile == null) {
            throw new ApiException(409, "Этот игровой ник уже занят.");
        }

        sendJson(exchange, 201, profileJson(profile));
    }

    private void handleCreateTicket(HttpExchange exchange) throws Exception {
        long accountId = requireAccount(exchange);
        JsonObject body = readJson(exchange);
        String profileId = readString(body, "profileId");

        try {
            java.util.UUID.fromString(profileId);
        } catch (IllegalArgumentException exception) {
            throw new ApiException(400, "Некорректный идентификатор игрового профиля.");
        }

        AuthDatabase.TicketRecord ticket = database.createTicket(accountId, profileId);
        if (ticket == null) {
            throw new ApiException(404, "Игровой профиль не найден.");
        }

        sendJson(exchange, 201, Map.of(
                "ticket", ticket.ticket(),
                "expiresAt", ticket.expiresAt()));
    }

    private long requireAccount(HttpExchange exchange) throws Exception {
        String token = bearerToken(exchange);
        if (token == null) {
            throw new ApiException(401, "Необходимо войти в Bloodrusher ID.");
        }
        Long accountId = database.validateSession(token);
        if (accountId == null) {
            throw new ApiException(401, "Сессия истекла. Войдите в аккаунт снова.");
        }
        return accountId;
    }

    private void enforceAuthRateLimit(HttpExchange exchange) throws ApiException {
        String address = exchange.getRemoteAddress().getAddress() == null
                ? "unknown"
                : exchange.getRemoteAddress().getAddress().getHostAddress();
        long minute = Instant.now().getEpochSecond() / 60L;
        RateWindow window = authRequests.compute(address, (key, current) ->
                current == null || current.minute() != minute
                        ? new RateWindow(minute, 1)
                        : new RateWindow(minute, current.count() + 1));

        if (requestCounter.incrementAndGet() % 256 == 0) {
            authRequests.entrySet().removeIf(entry -> minute - entry.getValue().minute() > 5);
        }
        if (window.count() > requestsPerMinute) {
            throw new ApiException(429, "Слишком много попыток. Попробуйте позже.");
        }
    }

    private static Map<String, Object> profileJson(AuthDatabase.ProfileRecord profile) {
        Map<String, Object> result = new LinkedHashMap<>();
        result.put("id", profile.id());
        result.put("nickname", profile.nickname());
        result.put("createdAt", profile.createdAt());
        return result;
    }

    private static String bearerToken(HttpExchange exchange) {
        String header = exchange.getRequestHeaders().getFirst("Authorization");
        if (header == null || !header.regionMatches(true, 0, "Bearer ", 0, 7)) {
            return null;
        }
        String token = header.substring(7).trim();
        return token.isEmpty() ? null : token;
    }

    private static JsonObject readJson(HttpExchange exchange) throws IOException, ApiException {
        byte[] bytes;
        try (InputStream input = exchange.getRequestBody()) {
            bytes = input.readNBytes(MAX_BODY_BYTES + 1);
        }
        if (bytes.length > MAX_BODY_BYTES) {
            throw new ApiException(413, "Размер запроса слишком большой.");
        }

        String json = new String(bytes, StandardCharsets.UTF_8);
        try {
            JsonElement element = JsonParser.parseString(json);
            if (!element.isJsonObject()) {
                throw new ApiException(400, "Ожидался JSON-объект.");
            }
            return element.getAsJsonObject();
        } catch (com.google.gson.JsonParseException exception) {
            throw new ApiException(400, "Некорректный JSON-запрос.");
        }
    }

    private static String readString(JsonObject body, String property) throws ApiException {
        JsonElement element = body.get(property);
        if (element == null || element.isJsonNull() || !element.isJsonPrimitive()
                || !element.getAsJsonPrimitive().isString()) {
            throw new ApiException(400, "Отсутствует обязательное поле: " + property + ".");
        }
        return element.getAsString();
    }

    private static void requireMethod(String actual, String expected) throws ApiException {
        if (!expected.equalsIgnoreCase(actual)) {
            throw new ApiException(405, "Метод не поддерживается.");
        }
    }

    private static void sendJson(HttpExchange exchange, int status, Object body) throws IOException {
        byte[] bytes = new com.google.gson.Gson().toJson(body).getBytes(StandardCharsets.UTF_8);
        Headers headers = exchange.getResponseHeaders();
        headers.set("Content-Type", "application/json; charset=utf-8");
        headers.set("Cache-Control", "no-store");
        headers.set("X-Content-Type-Options", "nosniff");
        exchange.sendResponseHeaders(status, bytes.length);
        exchange.getResponseBody().write(bytes);
    }

    private static void sendEmpty(HttpExchange exchange, int status) throws IOException {
        exchange.getResponseHeaders().set("Cache-Control", "no-store");
        exchange.sendResponseHeaders(status, -1);
    }

    private static void safeSendError(HttpExchange exchange, int status, String message) {
        try {
            sendJson(exchange, status, Map.of("error", message));
        } catch (IOException ignored) {
            // The client may have disconnected while the request was being handled.
        }
    }

    private record RateWindow(long minute, int count) { }

    private static final class ApiException extends Exception {
        private final int status;

        private ApiException(int status, String message) {
            super(message);
            this.status = status;
        }
    }
}
