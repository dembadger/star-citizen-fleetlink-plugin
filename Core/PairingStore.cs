using System.Security.Cryptography;
using System.Text.Json;

namespace FleetLink.Core;

public sealed class PairingStore(string path)
{
    public PairedMember? Load()
    {
        byte[] encrypted;
        try { encrypted = File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        var bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<PairedMember>(bytes) ?? throw new InvalidDataException("Empty pairing."); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public void Save(PairedMember member)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(member);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temp);
        }
    }

    public void Clear() => File.Delete(path);
}
