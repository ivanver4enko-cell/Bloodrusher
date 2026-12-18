using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BloodrusherApi;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["Urls"] ?? "http://0.0.0.0:25998");
builder.Services.AddSingleton<Store>();
var app = builder.Build();
var store = app.Services.GetRequiredService<Store>();
await store.InitializeAsync();

app.MapGet("/health", () => Results.Ok(new { service = "Bloodrusher API", status = "ok" }));

app.MapPost("/api/auth/register", async (RegisterRequest request) =>
{
    var login = (request.Login ?? "").Trim();
    if (!Regex.IsMatch(login, "^[A-Za-z0-9_.-]{3,32}$"))
        return (IResult)Results.BadRequest(new { error = "Логин: 3–32 символа, латиница, цифры, точка, дефис или подчёркивание." });
    if (string.IsNullOrEmpty(request.Password) || request.Password.Length < 10 || request.Password.Length > 128)
        return (IResult)Results.BadRequest(new { error = "Пароль должен содержать от 10 до 128 символов." });
    var token = await store.RegisterAsync(login, request.Password);
    return token is null ? (IResult)Results.Conflict(new { error = "Этот логин уже занят." })
        : Results.Ok(new { accessToken = token, login });
});

app.MapPost("/api/auth/login", async (LoginRequest request) =>
{
    var login = (request.Login ?? "").Trim();
    if (login.Length is < 3 or > 32 || string.IsNullOrEmpty(request.Password))
        return (IResult)Results.BadRequest(new { error = "Проверьте логин и пароль." });
    var token = await store.LoginAsync(login, request.Password);
    return token is null ? (IResult)Results.Unauthorized() : Results.Ok(new { accessToken = token, login });
});

app.MapPost("/api/auth/logout", async (HttpContext context) =>
{
    var token = ReadBearer(context);
    if (token is null) return (IResult)Results.Unauthorized();
    await store.RevokeSessionAsync(token);
    return Results.Ok(new { success = true });
});

app.MapGet("/api/profiles", async (HttpContext context) =>
{
    var account = await store.ValidateSessionAsync(ReadBearer(context));
    return account is null ? (IResult)Results.Unauthorized() : Results.Ok(await store.GetProfilesAsync(account.Value));
});

app.MapPost("/api/profiles", async (HttpContext context, CreateProfileRequest request) =>
{
    var account = await store.ValidateSessionAsync(ReadBearer(context));
    if (account is null) return (IResult)Results.Unauthorized();
    var nickname = (request.Nickname ?? "").Trim();
    if (!Regex.IsMatch(nickname, "^[A-Za-z0-9_]{3,16}$"))
        return (IResult)Results.BadRequest(new { error = "Ник должен содержать 3–16 латинских букв, цифр или подчёркиваний." });
    var profile = await store.CreateProfileAsync(account.Value, nickname);
    return profile is null ? (IResult)Results.Conflict(new { error = "Этот игровой ник уже занят." }) : Results.Ok(profile);
});

app.MapPost("/api/tickets", async (HttpContext context, CreateTicketRequest request) =>
{
    var account = await store.ValidateSessionAsync(ReadBearer(context));
    if (account is null) return (IResult)Results.Unauthorized();
    var ticket = await store.CreateTicketAsync(account.Value, request.ProfileId);
    return ticket is null ? (IResult)Results.NotFound(new { error = "Игровой профиль не найден." }) : Results.Ok(ticket);
});

app.MapPost("/internal/v1/tickets/consume", async (HttpContext context, ConsumeTicketRequest request) =>
{
    var expected = builder.Configuration["Bloodrusher:ServerKey"] ?? "";
    var supplied = context.Request.Headers["X-Bloodrusher-Server-Key"].FirstOrDefault() ?? "";
    if (expected.Length < 32 || !FixedEquals(expected, supplied)) return (IResult)Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(request.Ticket) || request.Ticket.Length > 128
        || !Regex.IsMatch(request.Nickname ?? "", "^[A-Za-z0-9_]{3,16}$"))
        return (IResult)Results.BadRequest(new { valid = false });
    var profile = await store.ConsumeTicketAsync(request.Ticket, request.Nickname!);
    return profile is null ? (IResult)Results.Ok(new { valid = false })
        : Results.Ok(new { valid = true, profileId = profile.Id, nickname = profile.Nickname });
});

app.Run();

static string? ReadBearer(HttpContext context)
{
    var header = context.Request.Headers["Authorization"].FirstOrDefault();
    return header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? header["Bearer ".Length..].Trim() : null;
}
static bool FixedEquals(string a, string b)
{
    var x = Encoding.UTF8.GetBytes(a); var y = Encoding.UTF8.GetBytes(b);
    return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
}
public sealed record RegisterRequest(string? Login, string? Password);
public sealed record LoginRequest(string? Login, string? Password);
public sealed record CreateProfileRequest(string? Nickname);
public sealed record CreateTicketRequest(Guid ProfileId);
public sealed record ConsumeTicketRequest(string? Ticket, string? Nickname);