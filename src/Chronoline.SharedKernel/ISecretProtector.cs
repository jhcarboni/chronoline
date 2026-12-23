namespace Chronoline.SharedKernel;

/// <summary>
/// Encrypts and decrypts sensitive values (such as callback authentication
/// header values) stored at rest.
/// </summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string protectedValue);
}

/// <summary>
/// No-op protector intended only for unit tests that do not exercise
/// encryption directly.
/// </summary>
public sealed class PassThroughSecretProtector : ISecretProtector
{
    public string Protect(string plaintext) => plaintext;
    public string Unprotect(string protectedValue) => protectedValue;
}
