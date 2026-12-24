using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Options;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.DTOs; // Changed from Application.DTOs
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Configuration;
using NexusHome.IoT.Infrastructure.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace NexusHome.IoT.API.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
public class AuthController : ControllerBase
{
    private const string RefreshCookie = "nexushome-refresh";
    public const string SessionClaim = "session";

    // Stands in for the hash of an account that does not exist.
    private static readonly string NoAccountHash =
        BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString(), workFactor: 12);

    private readonly SmartHomeDbContext _context;
    private readonly JwtAuthenticationSettings _jwtSettings;
    private readonly PartitionedRateLimiter<string> _accountLimiter;
    private readonly AccountConnections _connections;
    private readonly TimeProvider _clock;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        SmartHomeDbContext context,
        IOptions<JwtAuthenticationSettings> jwtSettings,
        PartitionedRateLimiter<string> accountLimiter,
        AccountConnections connections,
        TimeProvider clock,
        ILogger<AuthController> logger)
    {
        _context = context;
        _jwtSettings = jwtSettings.Value;
        _accountLimiter = accountLimiter;
        _connections = connections;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Signs in. The answer holds a short-lived access token and sets the refresh token as a cookie.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("AttemptLimiter")]
    [HttpPost("login")]
    [ProducesResponseType(typeof(LoginResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<LoginResponseDto>> Login([FromBody] LoginRequestDto request)
    {
        // SQLite compares names by case and SQL Server usually does not, so ask both for any case. The exact
        // spelling comes first, for older SQLite files with two names that differ only in case, and is asked
        // for separately because SQLite's lower() leaves letters such as Ä alone.
        // ponytail: reads every user name. A household has few.
        var name = request.Username.ToLowerInvariant();
        var user = await _context.Users
            .Where(u => u.Username == request.Username || u.Username.ToLower() == name)
            .OrderByDescending(u => u.Username == request.Username)
            .ThenBy(u => u.Id)
            .FirstOrDefaultAsync();

        // Every spelling of a name shares one limit, whether the account exists or not.
        if (OutOfAttempts(user == null ? $"name {name}" : $"id {user.Id}"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        // Every rejected sign-in takes the same path and gets the same answer.
        var passwordMatches = VerifyPassword(request.Password, user?.PasswordHash ?? NoAccountHash);
        if (user is not { IsActive: true } || !passwordMatches)
        {
            _logger.LogWarning("Failed login attempt for user {Username}", request.Username);
            return Unauthorized(new { message = "Invalid credentials" });
        }

        // The in-memory provider has no bulk delete, and forgets everything on a restart anyway.
        if (_context.Database.IsRelational())
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            await _context.UserSessions.Where(s => s.UserId == user.Id && s.ExpiresAt <= now).ExecuteDeleteAsync();
        }

        var session = new UserSession { Id = Guid.NewGuid(), User = user, PasswordStamp = user.PasswordStamp };
        _context.UserSessions.Add(session);
        var refreshToken = RenewRefreshToken(session);
        await _context.SaveChangesAsync();

        return SignedIn(session, refreshToken);
    }

    /// <summary>
    /// Exchanges the refresh cookie for a new access token and a new cookie. Each cookie works once:
    /// using a replaced one ends the sign-in, so browser tabs must take turns.
    /// </summary>
    [AllowAnonymous]
    [Consumes("application/json")]
    [EnableRateLimiting("AttemptLimiter")]
    [HttpPost("refresh")]
    [ProducesResponseType(typeof(LoginResponseDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<LoginResponseDto>> Refresh()
    {
        while (await FindSessionAsync() is { } session)
        {
            var valid = session.RefreshTokenHash == Hash(Request.Cookies[RefreshCookie]!)
                && session.ExpiresAt > _clock.GetUtcNow().UtcDateTime
                && session.PasswordStamp == session.User.PasswordStamp
                && session.User.IsActive;

            if (!valid)
            {
                _context.UserSessions.Remove(session);
                if (!await TrySaveAsync())
                {
                    continue;
                }

                _logger.LogWarning("Ended a sign-in of user {UserId}: its refresh token was replaced or is no longer valid", session.UserId);
                break;
            }

            if (OutOfAttempts($"id {session.UserId}"))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests);
            }

            var refreshToken = RenewRefreshToken(session);
            if (await TrySaveAsync())
            {
                return SignedIn(session, refreshToken);
            }
        }

        Response.Cookies.Delete(RefreshCookie, RefreshCookieOptions());
        return Unauthorized(new { message = "Sign in again" });
    }

    /// <summary>
    /// Ends the sign-in behind the refresh cookie, and with it the access token. Live connections
    /// close when that token would have expired.
    /// </summary>
    [AllowAnonymous]
    [Consumes("application/json")]
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout()
    {
        while (await FindSessionAsync() is { } session)
        {
            _context.UserSessions.Remove(session);
            if (await TrySaveAsync())
            {
                break;
            }
        }

        Response.Cookies.Delete(RefreshCookie, RefreshCookieOptions());
        return NoContent();
    }

    /// <summary>
    /// Changes the signed-in user's own password, renews this sign-in's refresh cookie and ends the others,
    /// with their live connections. The access token stays the same.
    /// </summary>
    // Plain [Authorize] because the fallback policy shuts out the Technician and Device roles,
    // and accounts with a temporary password, which this is for.
    [Authorize]
    [EnableRateLimiting("AttemptLimiter")]
    [HttpPost("change-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequestDto request)
    {
        // Only the token says whose password this is.
        var user = int.TryParse(User.FindFirst("id")?.Value, out var id) ? await _context.Users.FindAsync(id) : null;
        if (user == null)
        {
            return Unauthorized();
        }

        if (OutOfAttempts($"id {user.Id}"))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests);
        }

        if (!VerifyPassword(request.CurrentPassword, user.PasswordHash))
        {
            _logger.LogWarning("Rejected password change for user {UserId}: wrong current password", user.Id);
            // Not 401, which clients read as an expired session.
            ModelState.AddModelError(nameof(request.CurrentPassword), "The current password is wrong.");
            return ValidationProblem(ModelState);
        }

        if (user.MustChangePassword && request.NewPassword == request.CurrentPassword)
        {
            ModelState.AddModelError(nameof(request.NewPassword), "Choose another password than the temporary one.");
            return ValidationProblem(ModelState);
        }

        var passwordHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword, workFactor: 12);
        var sessionId = Guid.Parse(User.FindFirst(SessionClaim)!.Value);
        var checkedStamp = user.PasswordStamp;
        string refreshToken;
        do
        {
            // Since the request was let in, an administrator may have disabled the account,
            // or another request may have changed the password that this one was checked against.
            var session = await _context.UserSessions.Include(s => s.User).SingleOrDefaultAsync(s => s.Id == sessionId);
            if (session?.PasswordStamp != checkedStamp || session.User.PasswordStamp != checkedStamp)
            {
                return Unauthorized();
            }

            // No other session matches the new password, so they all end. This one gets a new refresh token, so
            // that a copy of the old one is useless too. All in one save, because requests are checked meanwhile.
            session.User.PasswordHash = passwordHash;
            session.User.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
            session.PasswordStamp = session.User.PasswordStamp;
            refreshToken = RenewRefreshToken(session);
        }
        while (!await TrySaveAsync());

        _connections.Close(id, exceptSession: sessionId);
        SetRefreshCookie(refreshToken);
        _logger.LogInformation("User {UserId} changed their password", id);
        return NoContent();
    }

    private bool VerifyPassword(string inputPassword, string storedHash)
    {
        if (string.IsNullOrEmpty(storedHash))
        {
            return false;
        }

        if (storedHash.StartsWith(Core.Domain.User.TemporaryPasswordPrefix, StringComparison.Ordinal))
        {
            storedHash = storedHash[Core.Domain.User.TemporaryPasswordPrefix.Length..];
        }

        try
        {
            return BCrypt.Net.BCrypt.Verify(inputPassword, storedHash);
        }
        catch (BCrypt.Net.SaltParseException)
        {
            // A stored value that is not a BCrypt hash means the record predates
            // hashing; reject it rather than falling back to a plaintext compare.
            _logger.LogError("User record contains a password hash that is not a valid BCrypt hash");
            return false;
        }
    }

    private bool OutOfAttempts(string account, [CallerMemberName] string action = "")
    {
        using var lease = _accountLimiter.AttemptAcquire($"{action} {account}");
        return !lease.IsAcquired;
    }

    /// <summary>The session named by the refresh cookie, whether or not the rest of the cookie is right.</summary>
    private async Task<UserSession?> FindSessionAsync()
    {
        // The session id in 32 digits, then the secret.
        var token = Request.Cookies[RefreshCookie];
        return token?.Length > 32 && Guid.TryParseExact(token[..32], "N", out var id)
            ? await _context.UserSessions.Include(s => s.User).SingleOrDefaultAsync(s => s.Id == id)
            : null;
    }

    /// <returns>False if another request changed or ended the session first, so look at it again.</returns>
    private async Task<bool> TrySaveAsync()
    {
        try
        {
            await _context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.ChangeTracker.Clear();
            return false;
        }
    }

    private string RenewRefreshToken(UserSession session)
    {
        var token = $"{session.Id:N}{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}";
        session.RefreshTokenHash = Hash(token);
        session.ExpiresAt = _clock.GetUtcNow().UtcDateTime.AddDays(_jwtSettings.RefreshTokenExpirationDays);
        return token;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private OkObjectResult SignedIn(UserSession session, string refreshToken)
    {
        SetRefreshCookie(refreshToken);

        var expiration = _clock.GetUtcNow().UtcDateTime.AddMinutes(_jwtSettings.ExpirationMinutes);
        return Ok(new LoginResponseDto
        {
            Token = GenerateJwtToken(session, expiration),
            Username = session.User.Username,
            Role = session.User.Role,
            Expiration = expiration,
            MustChangePassword = session.User.MustChangePassword
        });
    }

    private void SetRefreshCookie(string refreshToken)
    {
        var options = RefreshCookieOptions();
        options.MaxAge = TimeSpan.FromDays(_jwtSettings.RefreshTokenExpirationDays);
        Response.Cookies.Append(RefreshCookie, refreshToken, options);
    }

    private CookieOptions RefreshCookieOptions() => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        // Not always, because a home network or localhost may have no HTTPS.
        Secure = Request.IsHttps,
        // Browsers compare the path with its exact case.
        Path = "/api/v1/Auth"
    };

    private string GenerateJwtToken(UserSession session, DateTime expiration)
    {
        var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_jwtSettings.SecretKey));
        var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, session.User.Username),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, session.User.Role),
            new Claim("id", session.User.Id.ToString()),
            new Claim(SessionClaim, session.Id.ToString())
        };

        var token = new JwtSecurityToken(
            issuer: _jwtSettings.Issuer,
            audience: _jwtSettings.Audience,
            claims: claims,
            expires: expiration,
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
