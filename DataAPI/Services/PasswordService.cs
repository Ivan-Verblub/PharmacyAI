using DataAPI.Models;
using Microsoft.AspNetCore.Identity;

namespace DataAPI.Services;

/// <summary>
/// Хеширование паролей (PBKDF2 из ASP.NET Core Identity, с солью и итерациями).
/// </summary>
public class PasswordService
{
    private static readonly AppUser HashOwner = new();
    private readonly PasswordHasher<AppUser> _hasher = new();

    public string Hash(string password) => _hasher.HashPassword(HashOwner, password);

    /// <summary>Проверяет пароль. <paramref name="needsRehash"/> — хеш устарел и его стоит пересчитать.</summary>
    public bool Verify(string hash, string password, out bool needsRehash)
    {
        needsRehash = false;

        if (string.IsNullOrEmpty(hash) || string.IsNullOrEmpty(password))
        {
            return false;
        }

        try
        {
            var result = _hasher.VerifyHashedPassword(HashOwner, hash, password);
            needsRehash = result == PasswordVerificationResult.SuccessRehashNeeded;
            return result != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
