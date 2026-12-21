using System.IO;
using System.Security.Cryptography;
using System.Text;
using Kitecue.Core;

namespace Kitecue.Windows;

/// <summary>
/// User-scoped Windows DPAPI credential storage. Each provider key is isolated in its own encrypted blob.
/// Never stores plaintext keys on disk or in config files.
/// </summary>
public sealed class DpapiCredentialStore : ICredentialStore
{
    private readonly string _secretsDir;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Kitecue.Dpapi.v1");

    public DpapiCredentialStore(string? baseDataDir = null)
    {
        var root = baseDataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kitecue");
        _secretsDir = Path.Combine(root, "secrets");
        Directory.CreateDirectory(_secretsDir);
    }

    public void SaveSecret(string keyName, string secret)
    {
        var path = GetSecretPath(keyName);
        byte[] plain = Encoding.UTF8.GetBytes(secret);
        byte[] cipher = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
        Array.Clear(plain);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, cipher);
            File.Move(temp, path, overwrite:true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public string? ReadSecret(string keyName)
    {
        var path = GetSecretPath(keyName);
        if (!File.Exists(path)) return null;
        try
        {
            byte[] cipher = File.ReadAllBytes(path);
            byte[] plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain);
            }
        }
        catch
        {
            return null;
        }
    }

    public bool DeleteSecret(string keyName)
    {
        var path = GetSecretPath(keyName);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public bool HasSecret(string keyName) => File.Exists(GetSecretPath(keyName));

    private string GetSecretPath(string keyName)
    {
        string safe = string.Concat(keyName.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-'));
        if (string.IsNullOrWhiteSpace(safe)) throw new ArgumentException("Invalid secret key name.", nameof(keyName));
        return Path.Combine(_secretsDir, $"{safe}.dpapi");
    }
}
