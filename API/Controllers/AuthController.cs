using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Options;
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
    private const string SessionClaim = "session";

    // Stands in for the hash of an account that does not exist.
    private static readonly string NoAccountHash =
        BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString(), workFactor: 12);

    private readonly SmartHomeDbContext _context;
    private readonly JwtAuthenticationSettings _jwtSettings;
    private readonly PartitionedRateLimiter<string> _accountLimiter;
    private readonly TimeProvider _clock;
    private readonly ILogger<AuthController> _logger;

    public AuthController(
        SmartHomeDbContext context,
        IOptions<JwtAuthenticationSettings> jwtSettings,
        PartitionedRateLimiter<string> accountLimiter,
        TimeProvider clock,
        ILogger<AuthController> logger)
    {
        _context = context;
        _jwtSettings = jwtSettings.Value;
        _accountLimiter = accountLimiter;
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
        var user = await _context.Users
            .FirstOrDefaultAsync(u => u.Username == request.Username);

        // By id where possible, because the database may match several spellings of a name.
        if (OutOfAttempts(user == null ? $"name {request.Username}" : $"id {user.Id}"))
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

        var session = new UserSession { Id = Guid.NewGuid(), User = user, PasswordStamp = Hash(user.PasswordHash) };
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
                && session.PasswordStamp == Hash(session.User.PasswordHash)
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
    /// Ends the sign-in behind the refresh cookie. Its last access token stays valid until it expires.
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
    /// Changes the signed-in user's own password, renews this sign-in's refresh cookie and ends the others.
    /// Access tokens issued earlier stay valid until they expire.
    /// </summary>
    // Plain [Authorize] because the fallback policy shuts out the Technician and Device roles.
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

        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(request.NewPassword, workFactor: 12);
        user.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _context.SaveChangesAsync();

        // From here no session matches the password, so none can be refreshed. Keep this one,
        // with a new token, so that a copy of the old one is useless too.
        if (Guid.TryParse(User.FindFirst(SessionClaim)?.Value, out var sessionId)
            && await _context.UserSessions.FindAsync(sessionId) is { } session)
        {
            session.PasswordStamp = Hash(user.PasswordHash);
            var refreshToken = RenewRefreshToken(session);
            // Fails only if the session was refreshed or ended just now. Then the user signs in again.
            if (await TrySaveAsync())
            {
                SetRefreshCookie(refreshToken);
            }
        }

        _logger.LogInformation("User {UserId} changed their password", user.Id);
        return NoContent();
    }

    private bool VerifyPassword(string inputPassword, string storedHash)
    {
        if (string.IsNullOrEmpty(storedHash))
        {
            return false;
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
            Expiration = expiration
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
