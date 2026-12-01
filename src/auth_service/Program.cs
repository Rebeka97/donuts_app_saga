using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod();
    });
});

var app = builder.Build();

app.UseCors();

var usersByEmail = new ConcurrentDictionary<string, UserRecord>(StringComparer.OrdinalIgnoreCase);
var tokensToEmail = new ConcurrentDictionary<string, string>();

static string HashPassword(string password)
{
    var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(password));
    return Convert.ToHexString(bytes);
}

static string IssueToken(string email)
{
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    return token;
}

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "AuthService" }));

app.MapPost("/auth/register", (RegisterRequest request) =>
{
    var email = request.Email?.Trim() ?? string.Empty;
    var name = request.Name?.Trim() ?? string.Empty;
    var password = request.Password ?? string.Empty;

    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
    {
        return Results.BadRequest(new { message = "E-mail cím és jelszó megadása kötelező." });
    }

    var newUser = new UserRecord(
        UserId: Guid.NewGuid().ToString(),
        Email: email,
        Name: string.IsNullOrWhiteSpace(name) ? email.Split('@').First() : name,
        HasActiveCart: false,
        PasswordHash: HashPassword(password)
    );

    if (!usersByEmail.TryAdd(email, newUser))
    {
        return Results.Conflict(new { message = "Ezzel az e-mail címmel már létezik fiók." });
    }

    var token = IssueToken(email);
    tokensToEmail[token] = email;

    return Results.Ok(new
    {
        token,
        user = new
        {
            userId = newUser.UserId,
            email = newUser.Email,
            name = newUser.Name,
            hasActiveCart = newUser.HasActiveCart
        }
    });
});

app.MapPost("/auth/login", (LoginRequest request) =>
{
    var email = request.Email?.Trim() ?? string.Empty;
    var password = request.Password ?? string.Empty;

    if (!usersByEmail.TryGetValue(email, out var existingUser))
    {
        return Results.Unauthorized();
    }

    if (!string.Equals(existingUser.PasswordHash, HashPassword(password), StringComparison.Ordinal))
    {
        return Results.Unauthorized();
    }

    var token = IssueToken(email);
    tokensToEmail[token] = email;

    return Results.Ok(new
    {
        token,
        user = new
        {
            userId = existingUser.UserId,
            email = existingUser.Email,
            name = existingUser.Name,
            hasActiveCart = existingUser.HasActiveCart
        }
    });
});

app.MapGet("/auth/me", (HttpRequest httpRequest) =>
{
    var authHeader = httpRequest.Headers.Authorization.ToString();
    if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return Results.Unauthorized();
    }

    var token = authHeader["Bearer ".Length..].Trim();
    if (!tokensToEmail.TryGetValue(token, out var email) || !usersByEmail.TryGetValue(email, out var user))
    {
        return Results.Unauthorized();
    }

    return Results.Ok(new
    {
        userId = user.UserId,
        email = user.Email,
        name = user.Name,
        hasActiveCart = user.HasActiveCart
    });
});

app.Run();

record RegisterRequest(string? Email, string? Password, string? Name);
record LoginRequest(string? Email, string? Password);
record UserRecord(string UserId, string Email, string Name, bool HasActiveCart, string PasswordHash);