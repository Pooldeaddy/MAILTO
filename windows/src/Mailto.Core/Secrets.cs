using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Mailto.Core;

public interface ISecretStore
{
    string? Get(string key);
    /// <summary>null borra la entrada.</summary>
    void Set(string key, string? value);
}

public sealed class MemorySecrets : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _d = new();
    public string? Get(string key) => _d.GetValueOrDefault(key);
    public void Set(string key, string? value) { if (value is null) _d.TryRemove(key, out _); else _d[key] = value; }
}

/// <summary>
/// Un fichero por secreto, cifrado con DPAPI para el usuario de Windows. Se prefiere al Administrador de credenciales
/// porque este limita cada entrada a 2560 bytes y los tokens de Microsoft suelen superarlos.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecrets : ISecretStore
{
    private readonly string _dir;
    private readonly Lock _gate = new();
    private static readonly byte[] Entropy = "com.mosaicosoluciones.mailto"u8.ToArray();

    public DpapiSecrets(string directory) { _dir = Path.Combine(directory, "Credenciales"); Directory.CreateDirectory(_dir); }

    private string PathFor(string key) => Path.Combine(_dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32] + ".bin");

    public string? Get(string key)
    {
        lock (_gate)
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(PathFor(key)), Entropy, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is IOException or CryptographicException) { return null; }
    }

    public void Set(string key, string? value)
    {
        lock (_gate)
        {
            var path = PathFor(key);
            if (value is null) { File.Delete(path); return; }
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
            File.Move(tmp, path, overwrite: true);
        }
    }
}
