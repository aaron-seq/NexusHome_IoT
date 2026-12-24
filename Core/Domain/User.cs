using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace NexusHome.IoT.Core.Domain;

public class User : BaseEntity
{
    /// <summary>
    /// Stands before the hash of a password that an administrator chose. An API version that does
    /// not know it refuses the password, instead of giving the account full access.
    /// </summary>
    public const string TemporaryPasswordPrefix = "temporary:";

    [Required]
    [StringLength(100)]
    public string Username { get; set; } = string.Empty;

    [Required]
    [StringLength(255)]
    [EmailAddress]
    public string Email { get; set; } = string.Empty;

    // Two changes at the same moment, each checked against the old password, must not both count.
    [ConcurrencyCheck]
    [Required]
    [JsonIgnore]
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>The account can do nothing until its owner has replaced the temporary password.</summary>
    [NotMapped]
    [JsonIgnore]
    public bool MustChangePassword => PasswordHash.StartsWith(TemporaryPasswordPrefix, StringComparison.Ordinal);

    /// <summary>Fingerprint of the password, which ties a <see cref="UserSession"/> to it.</summary>
    [NotMapped]
    [JsonIgnore]
    public string PasswordStamp => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(PasswordHash)));

    [Required]
    [StringLength(50)]
    public string Role { get; set; } = "User";

    public string? Preferences { get; set; } // JSON user preferences

    public DateTime? LastLoginAt { get; set; }
}
