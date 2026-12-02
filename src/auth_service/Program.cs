using System.Collections.Concurrent;
using System.Security.Cryptography;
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

var tokensToEmail = new ConcurrentDictionary<string, string>();

static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();

static string IssueToken()
{
    return Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
}

await using (var scope = app.Services.CreateAsyncScope())
{
    var database = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
    await database.Database.EnsureCreatedAsync();

    const string demoEmail = "demo@donuts.app";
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
            .HashPassword(demoUser, "Demo123!");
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

    var token = IssueToken();
    tokensToEmail[token] = normalizedEmail;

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

    var token = IssueToken();
    tokensToEmail[token] = normalizedEmail;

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

app.MapGet("/auth/me", async (
    HttpRequest httpRequest,
    AuthDbContext database,
    CancellationToken cancellationToken) =>
{
    var authHeader = httpRequest.Headers.Authorization.ToString();
    if (string.IsNullOrWhiteSpace(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return Results.Unauthorized();
    }

    var token = authHeader["Bearer ".Length..].Trim();
    if (!tokensToEmail.TryGetValue(token, out var normalizedEmail))
    {
        return Results.Unauthorized();
    }

    var user = await database.Users.SingleOrDefaultAsync(
        candidate => candidate.NormalizedEmail == normalizedEmail,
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

app.Run();

record RegisterRequest(string? Email, string? Password, string? Name);
record LoginRequest(string? Email, string? Password);