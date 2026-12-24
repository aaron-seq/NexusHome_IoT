using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Application.Hubs;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.DTOs;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.API.Controllers;

/// <summary>
/// The accounts of the household. Changes take effect with the next request of the account.
/// </summary>
[Authorize(Policy = "AdminAccess")]
[ApiController]
[Route("api/v1/[controller]")]
public class AccountsController(
    SmartHomeDbContext context,
    AccountConnections connections,
    TimeProvider clock,
    ILogger<AccountsController> logger) : ControllerBase
{
    private const string Administrator = "Administrator";

    /// <summary>
    /// List all accounts by user name
    /// </summary>
    [HttpGet]
    public async Task<IEnumerable<AccountDto>> GetAccountsAsync() =>
        (await context.Users.AsNoTracking().OrderBy(u => u.Username).ToListAsync()).Select(ToDto);

    /// <summary>
    /// Add an account. Whoever signs in with the temporary password must choose their own first
    /// </summary>
    /// <response code="201">Returns the new account</response>
    /// <response code="409">There is an account with this user name, in upper or lower case</response>
    [HttpPost]
    [EnableRateLimiting("AttemptLimiter")]
    [ProducesResponseType(typeof(AccountDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<AccountDto>> CreateAccountAsync([FromBody] CreateAccountRequestDto request)
    {
        var passwordHash = Core.Domain.User.TemporaryPasswordPrefix
            + BCrypt.Net.BCrypt.HashPassword(request.TemporaryPassword, workFactor: 12);

        return await OneAtATimeAsync<ActionResult<AccountDto>>(async () =>
        {
            // SQLite compares names by case, so its unique index would accept Anna next to anna.
            var name = request.Username.ToLowerInvariant();
            if (await context.Users.AnyAsync(u => u.Username.ToLower() == name))
            {
                return Refused("The user name is taken", $"There is an account called {request.Username} already.");
            }

            var user = new User
            {
                Username = request.Username,
                // Nothing sends email, but the column must have a unique value.
                Email = $"{request.Username}@household.invalid",
                PasswordHash = passwordHash,
                Role = request.Role,
                CreatedAt = clock.GetUtcNow().UtcDateTime
            };
            context.Users.Add(user);
            await context.SaveChangesAsync();
            logger.LogInformation("User {AdministratorId} created account {UserId} with the role {Role}", CallerId, user.Id, user.Role);
            return StatusCode(StatusCodes.Status201Created, ToDto(user));
        });
    }

    /// <summary>
    /// Enable or disable an account, or change its role
    /// </summary>
    /// <response code="200">Returns the account as it is now</response>
    /// <response code="404">There is no such account</response>
    /// <response code="409">Nobody else could manage the accounts afterwards. Nothing was changed</response>
    [HttpPatch("{id:int}")]
    [ProducesResponseType(typeof(AccountDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AccountDto>> UpdateAccountAsync(int id, [FromBody] UpdateAccountRequestDto request)
    {
        if (request is { IsActive: null, Role: null })
        {
            ModelState.AddModelError(string.Empty, "Send isActive, role or both.");
            return ValidationProblem(ModelState);
        }

        var result = await OneAtATimeAsync<ActionResult<AccountDto>>(async () =>
        {
            var user = await context.Users.FindAsync(id);
            if (user == null)
            {
                return NotFound();
            }

            var isActive = request.IsActive ?? user.IsActive;
            var role = request.Role ?? user.Role;
            // Nobody has proved yet that they can sign in to an account whose password is temporary.
            if (!(isActive && role == Administrator)
                && user is { IsActive: true, Role: Administrator }
                && !await context.Users.AnyAsync(u => u.Id != id && u.IsActive && u.Role == Administrator
                    && !u.PasswordHash.StartsWith(Core.Domain.User.TemporaryPasswordPrefix)))
            {
                return Refused("The last administrator must stay",
                    "Nobody else could manage the accounts. Another administrator must have signed in and chosen a password first.");
            }

            var staysActive = user.IsActive && isActive;
            user.IsActive = isActive;
            user.Role = role;
            user.UpdatedAt = clock.GetUtcNow().UtcDateTime;
            await context.SaveChangesAsync();

            if (!staysActive)
            {
                // Otherwise enabling the account again would bring its old sign-ins back. When enabling, too, because
                // a sign-in that was checked just before the account was disabled may have been stored just after.
                var sessions = context.UserSessions.Where(s => s.UserId == id);
                if (context.Database.IsRelational())
                {
                    await sessions.ExecuteDeleteAsync();
                }
                else
                {
                    context.UserSessions.RemoveRange(sessions);
                    await context.SaveChangesAsync();
                }
            }

            logger.LogInformation("User {AdministratorId} changed account {UserId}: active {IsActive}, role {Role}", CallerId, id, isActive, role);
            return ToDto(user);
        });

        if (result.Value is { IsActive: false })
        {
            connections.Close(id);
        }

        return result;
    }

    private string? CallerId => User.FindFirst("id")?.Value;

    private ObjectResult Refused(string title, string detail) =>
        Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);

    /// <summary>
    /// Runs a change that is only right if no other account changes meanwhile, such as the last administrator leaving.
    /// </summary>
    // ponytail: locks every account for a moment. A household has few.
    private Task<T> OneAtATimeAsync<T>(Func<Task<T>> change) =>
        // SQL Server connections retry, which needs the whole transaction in one block.
        context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            context.ChangeTracker.Clear();
            // The in-memory provider has no transactions.
            await using var transaction = context.Database.IsRelational()
                ? await context.Database.BeginTransactionAsync()
                : null;
            if (transaction != null)
            {
                await context.Users.ExecuteUpdateAsync(row => row.SetProperty(u => u.IsActive, u => u.IsActive));
            }

            var result = await change();
            if (transaction != null)
            {
                await transaction.CommitAsync();
            }

            return result;
        });

    private static AccountDto ToDto(User user) =>
        new(user.Id, user.Username, user.Role, user.IsActive, user.MustChangePassword, user.CreatedAt);
}
