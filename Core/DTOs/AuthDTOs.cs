using System.ComponentModel.DataAnnotations;
using System.Text;

namespace NexusHome.IoT.Core.DTOs;

public class LoginRequestDto
{
    [StringLength(100)]
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class ChangePasswordRequestDto : IValidatableObject
{
    public const int MinimumPasswordLength = 12;

    // BCrypt ignores everything after this, so a longer password would be weaker than it looks.
    private const int MaximumPasswordBytes = 72;

    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    [MinLength(MinimumPasswordLength)]
    public string NewPassword { get; set; } = string.Empty;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Encoding.UTF8.GetByteCount(NewPassword) > MaximumPasswordBytes)
        {
            yield return new ValidationResult(
                $"The new password must not be longer than {MaximumPasswordBytes} bytes in UTF-8.", [nameof(NewPassword)]);
        }
    }
}

public class LoginResponseDto
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public DateTime Expiration { get; set; }
}
