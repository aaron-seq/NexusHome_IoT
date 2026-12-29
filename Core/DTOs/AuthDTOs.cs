using System.ComponentModel.DataAnnotations;
using System.Text;

namespace NexusHome.IoT.Core.DTOs;

public class LoginRequestDto
{
    [StringLength(100)]
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class ChangePasswordRequestDto
{
    public const int MinimumPasswordLength = 12;

    [Required]
    public string CurrentPassword { get; set; } = string.Empty;

    [Required]
    [MinLength(MinimumPasswordLength)]
    [PasswordBytes]
    public string NewPassword { get; set; } = string.Empty;
}

/// <summary>BCrypt ignores everything after 72 bytes, so a longer password would be weaker than it looks.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class PasswordBytesAttribute() : ValidationAttribute($"The field {{0}} must not be longer than {Maximum} bytes in UTF-8.")
{
    public const int Maximum = 72;

    public override bool IsValid(object? value) => value is not string password || Encoding.UTF8.GetByteCount(password) <= Maximum;
}

public class LoginResponseDto
{
    public string Token { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public DateTime Expiration { get; set; }

    /// <summary>The password is temporary. Until it is changed, every other request gets 403.</summary>
    public bool MustChangePassword { get; set; }
}

public class CreateAccountRequestDto
{
    /// <summary>Must differ from every other user name in more than upper and lower case</summary>
    [Required]
    [RegularExpression(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,49}\z", ErrorMessage =
        "The user name must have 1 to 50 letters (a to z), digits or . _ - and start with a letter or digit.")]
    public string Username { get; set; } = string.Empty;

    /// <summary>Until the account has replaced it with its own password, it can do nothing else</summary>
    [Required]
    [MinLength(ChangePasswordRequestDto.MinimumPasswordLength)]
    [PasswordBytes]
    public string TemporaryPassword { get; set; } = string.Empty;

    /// <summary>User or Administrator</summary>
    [AllowedValues("User", "Administrator")]
    public string Role { get; set; } = "User";
}

public class UpdateAccountRequestDto
{
    /// <summary>False disables the account and ends its sign-ins. Leave out to keep it as it is</summary>
    public bool? IsActive { get; set; }

    /// <summary>User or Administrator. Leave out to keep it as it is</summary>
    [AllowedValues(null, "User", "Administrator")]
    public string? Role { get; set; }
}

public record AccountDto(int Id, string Username, string Role, bool IsActive, bool MustChangePassword, DateTime CreatedAt);
