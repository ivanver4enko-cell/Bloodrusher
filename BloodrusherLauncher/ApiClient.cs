using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace BloodrusherLauncher;

public sealed class ApiClient : IDisposable
{
    public const string BaseUrl = "http://5.231.75.24:25998/";
    private readonly HttpClient _http = new() { BaseAddress = new Uri(BaseUrl), Timeout = TimeSpan.FromSeconds(15) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    public string? AccessToken { get; set; }

    public Task<AuthResponse> RegisterAsync(string login, string password) =>
        SendAsync<AuthResponse>(HttpMethod.Post, "api/auth/register", new { login, password });

    public Task<AuthResponse> LoginAsync(string login, string password) =>
        SendAsync<AuthResponse>(HttpMethod.Post, "api/auth/login", new { login, password });

    public async Task LogoutAsync()
    {
        await SendAsync<JsonElement>(HttpMethod.Post, "api/auth/logout", new { });
    }

    public Task<List<PlayerProfile>> GetProfilesAsync() =>
        SendAsync<List<PlayerProfile>>(HttpMethod.Get, "api/profiles");

    public Task<PlayerProfile> CreateProfileAsync(string nickname) =>
        SendAsync<PlayerProfile>(HttpMethod.Post, "api/profiles", new { nickname });

    public Task<GameTicket> CreateTicketAsync(Guid profileId) =>
        SendAsync<GameTicket>(HttpMethod.Post, "api/tickets", new { profileId });

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (!string.IsNullOrWhiteSpace(AccessToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        if (body is not null)
            request.Content = JsonContent.Create(body);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request);
        }
        catch (TaskCanceledException ex)
        {
            throw new InvalidOperationException(
                "Сервер авторизации не ответил за 15 секунд. Проверьте, что Paper запущен и плагин BloodrusherAuth работает.",
                ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "Не удалось подключиться к серверу авторизации. Убедитесь, что Paper запущен, плагин BloodrusherAuth 0.3.0 включён, а HTTP-порт 25998 доступен.",
                ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                string message = response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                    ? "Сессия истекла или логин/пароль неверны."
                    : $"API вернул ошибку {(int)response.StatusCode}.";
                try
                {
                    using var document = JsonDocument.Parse(text);
                    if (document.RootElement.TryGetProperty("error", out var error))
                        message = error.GetString() ?? message;
                }
                catch { }
                throw new InvalidOperationException(message);
            }

            if (typeof(T) == typeof(JsonElement))
            {
                using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
                return (T)(object)document.RootElement.Clone();
            }
            return JsonSerializer.Deserialize<T>(text, JsonOptions)
                ?? throw new InvalidOperationException("Сервер вернул пустой ответ.");
        }
    }

    public void Dispose() => _http.Dispose();
}

public sealed class AuthResponse
{
    public string AccessToken { get; set; } = "";
    public string Login { get; set; } = "";
}

public sealed class PlayerProfile
{
    public Guid Id { get; set; }
    public string Nickname { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class GameTicket
{
    public string Ticket { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
