using System.Security.Claims;
using DawaiSehat.Care.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DawaiSehat.Care.Features.Auth;

public static class AuthEndpoints
{
    // One message for every login failure (unknown email, wrong password, locked out), so an attacker
    // cannot learn which emails have an account.
    private static IResult InvalidLogin() =>
        Results.Json(new { error = "Invalid email or password." }, statusCode: StatusCodes.Status401Unauthorized);

    private static IResult EmailTaken() =>
        Results.Conflict(new { error = "An account with this email already exists." });

    // PostgreSQL error code for "unique constraint violated".
    private const string UniqueViolation = "23505";

    // A real hash of a throw-away password, made once. Used to spend the same time on unknown emails (see Login).
    private static string? _dummyHash;

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        app.MapPost("/auth/signup", Signup);
        app.MapPost("/auth/login", Login);
        app.MapGet("/me", Me).RequireAuthorization();
    }

    // Never log the email, password, token or phone number in these handlers.
    private static async Task<IResult> Signup(SignupRequest request, UserManager<Caregiver> users)
    {
        var errors = request.Validate();
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var email = request.Email!.Trim();
        var caregiver = new Caregiver
        {
            Id = Guid.NewGuid(),
            UserName = email, // we log in with email, so it doubles as the user name
            Email = email,
            Name = request.Name!.Trim(),
            WhatsappNumber = request.WhatsappNumber!,
        };

        // CreateAsync checks the password rules, hashes the password and saves, all in one call.
        IdentityResult result;
        try
        {
            result = await users.CreateAsync(caregiver, request.Password!);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: UniqueViolation })
        {
            // Two signups with the same email at the same moment both pass Identity's "email free?" check;
            // the unique index in the database stops the second one. Answer the same 409 as the normal case.
            return EmailTaken();
        }

        if (result.Succeeded) return Results.Json(new { id = caregiver.Id }, statusCode: StatusCodes.Status201Created);

        if (result.Errors.Any(e => e.Code is nameof(IdentityErrorDescriber.DuplicateEmail) or nameof(IdentityErrorDescriber.DuplicateUserName)))
            return EmailTaken();

        return Results.ValidationProblem(ToFieldErrors(result.Errors));
    }

    private static Dictionary<string, string[]> ToFieldErrors(IEnumerable<IdentityError> identityErrors) =>
        identityErrors
            .GroupBy(e => FieldFor(e.Code))
            .ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray());

    // Explicit on purpose: an unexpected Identity error must not be shown as an "email" problem.
    private static string FieldFor(string code) => code switch
    {
        "InvalidEmail" or "DuplicateEmail" or "DuplicateUserName" => "email",
        _ when code.StartsWith("Password") => "password",
        _ => "error",
    };

    private static async Task<IResult> Login(
        LoginRequest request, UserManager<Caregiver> users, IPasswordHasher<Caregiver> hasher, JwtTokenFactory tokens)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["credentials"] = ["Email and password are required."] });

        // Too long to be real: same 401 as any failed login, and we never hash a huge password.
        if (request.Password.Length > AuthLimits.MaxPasswordLength || request.Email.Trim().Length > AuthLimits.MaxEmailLength)
            return InvalidLogin();

        var caregiver = await users.FindByEmailAsync(request.Email.Trim());
        if (caregiver is null)
        {
            // Checking a password is slow on purpose. Do the same work for an unknown email, so a fast answer
            // does not reveal "no account". This narrows the timing gap but does not remove it (the database
            // lookup and the lockout update still differ). Known follow-up: rate limiting on /auth/login.
            _dummyHash ??= hasher.HashPassword(new Caregiver(), "dummy-password-for-timing-only");
            hasher.VerifyHashedPassword(new Caregiver(), _dummyHash, request.Password);
            return InvalidLogin();
        }

        // Locked after 5 wrong passwords (see Program.cs). A locked account is refused even with the right password.
        if (await users.IsLockedOutAsync(caregiver)) return InvalidLogin();

        if (!await users.CheckPasswordAsync(caregiver, request.Password))
        {
            await users.AccessFailedAsync(caregiver); // counts the failure, locks the account at the limit
            return InvalidLogin();
        }

        await users.ResetAccessFailedCountAsync(caregiver);
        var token = tokens.Create(caregiver);
        return Results.Ok(new LoginResponse(token.Value, token.ExpiresAt));
    }

    private static async Task<IResult> Me(ClaimsPrincipal principal, UserManager<Caregiver> users)
    {
        // "sub" is the caregiver id we put in the token (JwtTokenFactory).
        var id = principal.FindFirstValue("sub");
        var caregiver = id is null ? null : await users.FindByIdAsync(id);
        return caregiver is null
            ? Results.Unauthorized()
            : Results.Ok(new { id = caregiver.Id, name = caregiver.Name });
    }
}
