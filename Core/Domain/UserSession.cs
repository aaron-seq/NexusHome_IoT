using System.ComponentModel.DataAnnotations;

namespace NexusHome.IoT.Core.Domain;

/// <summary>
/// One sign-in of a user. It lasts as long as its refresh token is renewed in time.
/// </summary>
public class UserSession
{
    public Guid Id { get; set; }

    public int UserId { get; set; }

    public User User { get; set; } = null!;

    /// <summary>
    /// Hash of the only refresh token that still works. Two requests cannot both
    /// replace it, because the database rejects the second change.
    /// </summary>
    [ConcurrencyCheck]
    [StringLength(64)]
    public string RefreshTokenHash { get; set; } = string.Empty;

    /// <summary>
    /// Fingerprint of the password the user signed in with. The session ends
    /// when it no longer matches the user's password.
    /// </summary>
    [StringLength(64)]
    public string PasswordStamp { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }
}
