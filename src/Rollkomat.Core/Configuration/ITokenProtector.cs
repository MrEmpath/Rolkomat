namespace Rollkomat.Core.Configuration;

/// <summary>
/// Protects and unprotects sensitive local values (such as the LM Studio API Bearer Token)
/// so secrets are never persisted in plaintext on disk or inside tracked repository files.
/// </summary>
public interface ITokenProtector
{
    /// <summary>
    /// Encrypts plaintext into a Base64 representation bound to the current OS user.
    /// Returns an empty string when input is null or empty.
    /// </summary>
    string Protect(string plaintext);

    /// <summary>
    /// Decrypts a Base64-encoded protected string back into plaintext.
    /// Returns an empty string when input is null or empty.
    /// </summary>
    string Unprotect(string protectedBase64);
}
