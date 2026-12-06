using System.Security.Cryptography;
using System.Text;
using AuthService;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var databasePath = Path.Combine(builder.Environment.ContentRootPath, "auth.db");
var connectionString = builder.Configuration.GetConnectionString("Auth")
    ?? $"Data Source={databasePath}";

builder.Services.AddDbContext<AuthDbContext>(options =>
    options.UseSqlite(connectionString));
builder.Services.AddSingleton<IPasswordHasher<AuthUser>, PasswordHasher<AuthUser>>();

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

static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();

static string IssueToken()
{
    return Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
}

static string HashToken(string token) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

static string? GetBearerToken(HttpRequest request)
{
    var authHeader = request.Headers.Authorization.ToString();
    return authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? authHeader["Bearer ".Length..].Trim()
        : null;
}

static async Task<(string Token, DateTimeOffset ExpiresAt)> CreateSessionAsync(
    AuthDbContext database,
    AuthUser user,
    CancellationToken cancellationToken)
{
    var token = IssueToken();
    var expiresAt = DateTimeOffset.UtcNow.AddDays(30);
    database.Sessions.Add(new AuthSession
    {
        TokenHash = HashToken(token),
        UserId = user.UserId,
        ExpiresAt = expiresAt
    });
    await database.SaveChangesAsync(cancellationToken);
    return (token, expiresAt);
}

await using (var scope = app.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
    await database.Database.EnsureCreatedAsync();
    await database.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS "Sessions" (
            "TokenHash" TEXT NOT NULL CONSTRAINT "PK_Sessions" PRIMARY KEY,
            "UserId" TEXT NOT NULL,
            "ExpiresAt" TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS "IX_Sessions_UserId"
            ON "Sessions" ("UserId");
        """);

    const string demoEmail = "test@gmail.com";
    var normalizedDemoEmail = NormalizeEmail(demoEmail);
    if (!await database.Users.AnyAsync(user => user.NormalizedEmail == normalizedDemoEmail))
    {
        var demoUser = new AuthUser
        {
            UserId = Guid.NewGuid().ToString(),
            Email = demoEmail,
            NormalizedEmail = normalizedDemoEmail,
            Name = "Donut Demo",
            HasActiveCart = false,
            PasswordHash = string.Empty
        };
        demoUser.PasswordHash = new PasswordHasher<AuthUser>()
            .HashPassword(demoUser, "Test123");
        database.Users.Add(demoUser);
        await database.SaveChangesAsync();
    }
}

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "AuthService" }));

app.MapPost("/auth/register", async (
    RegisterRequest request,
    AuthDbContext database,
    IPasswordHasher<AuthUser> passwordHasher,
    CancellationToken cancellationToken) =>
{
    var email = request.Email?.Trim() ?? string.Empty;
    var name = request.Name?.Trim() ?? string.Empty;
    var password = request.Password ?? string.Empty;

    if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
    {
        return Results.BadRequest(new { message = "E-mail cím és jelszó megadása kötelező." });
    }

    var normalizedEmail = NormalizeEmail(email);
    if (await database.Users.AnyAsync(
            user => user.NormalizedEmail == normalizedEmail,
            cancellationToken))
    {
        return Results.Conflict(new { message = "Ezzel az e-mail címmel már létezik fiók." });
    }

    var newUser = new AuthUser
    {
        UserId = Guid.NewGuid().ToString(),
        Email = email,
        NormalizedEmail = normalizedEmail,
        Name = string.IsNullOrWhiteSpace(name) ? email.Split('@').First() : name,
        HasActiveCart = false,
        PasswordHash = string.Empty
    };
    newUser.PasswordHash = passwordHasher.HashPassword(newUser, password);
    database.Users.Add(newUser);

    try
    {
        await database.SaveChangesAsync(cancellationToken);
    }
    catch (DbUpdateException exception)
        when (exception.InnerException is SqliteException
            { SqliteExtendedErrorCode: 1555 or 2067 })
    {
        return Results.Conflict(new { message = "Ezzel az e-mail címmel már létezik fiók." });
    }

    var session = await CreateSessionAsync(database, newUser, cancellationToken);

    return Results.Ok(new
    {
        token = session.Token,
        expiresAt = session.ExpiresAt,
        user = new
        {
            userId = newUser.UserId,
            email = newUser.Email,
            name = newUser.Name,
            hasActiveCart = newUser.HasActiveCart
        }
    });
});

app.MapPost("/auth/login", async (
    LoginRequest request,
    AuthDbContext database,
    IPasswordHasher<AuthUser> passwordHasher,
    CancellationToken cancellationToken) =>
{
    var email = request.Email?.Trim() ?? string.Empty;
    var password = request.Password ?? string.Empty;
    var normalizedEmail = NormalizeEmail(email);

    var existingUser = await database.Users.SingleOrDefaultAsync(
        user => user.NormalizedEmail == normalizedEmail,
        cancellationToken);
    if (existingUser is null)
    {
        return Results.Unauthorized();
    }

    var verification = passwordHasher.VerifyHashedPassword(
        existingUser,
        existingUser.PasswordHash,
        password);
    if (verification == PasswordVerificationResult.Failed)
    {
        return Results.Unauthorized();
    }

    if (verification == PasswordVerificationResult.SuccessRehashNeeded)
    {
        existingUser.PasswordHash = passwordHasher.HashPassword(existingUser, password);
        await database.SaveChangesAsync(cancellationToken);
    }

    var session = await CreateSessionAsync(database, existingUser, cancellationToken);

    return Results.Ok(new
    {
        token = session.Token,
        expiresAt = session.ExpiresAt,
        user = new
        {
            userId = existingUser.UserId,
            email = existingUser.Email,
            name = existingUser.Name,
            hasActiveCart = existingUser.HasActiveCart
        }
    });
});

app.MapGet("/auth/me", async (
    HttpRequest httpRequest,
    AuthDbContext database,
    CancellationToken cancellationToken) =>
{
    var token = GetBearerToken(httpRequest);
    if (string.IsNullOrWhiteSpace(token))
        return Results.Unauthorized();

    var tokenHash = HashToken(token);
    var session = await database.Sessions.SingleOrDefaultAsync(
        candidate => candidate.TokenHash == tokenHash,
        cancellationToken);
    if (session is null)
        return Results.Unauthorized();

    if (session.ExpiresAt <= DateTimeOffset.UtcNow)
    {
        database.Sessions.Remove(session);
        await database.SaveChangesAsync(cancellationToken);
        return Results.Unauthorized();
    }

    var user = await database.Users.SingleOrDefaultAsync(
        candidate => candidate.UserId == session.UserId,
        cancellationToken);
    if (user is null)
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

app.MapPost("/auth/logout", async (
    HttpRequest httpRequest,
    AuthDbContext database,
    CancellationToken cancellationToken) =>
{
    var token = GetBearerToken(httpRequest);
    if (string.IsNullOrWhiteSpace(token))
        return Results.NoContent();

    var tokenHash = HashToken(token);
    var session = await database.Sessions.SingleOrDefaultAsync(
        candidate => candidate.TokenHash == tokenHash,
        cancellationToken);
    if (session is not null)
    {
        database.Sessions.Remove(session);
        await database.SaveChangesAsync(cancellationToken);
    }

    return Results.NoContent();
});

app.Run();

record RegisterRequest(string? Email, string? Password, string? Name);
record LoginRequest(string? Email, string? Password);