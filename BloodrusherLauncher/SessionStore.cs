using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BloodrusherLauncher;

internal static class SessionStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Bloodrusher", "session.dat");

    public static void Save(string token, string login)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var payload = JsonSerializer.Serialize(new SavedSession(token, login));
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(payload), null, DataProtectionScope.CurrentUser);
        var temporaryPath = FilePath + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, bytes);
            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    public static SavedSession? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<SavedSession>(Encoding.UTF8.GetString(bytes));
        }
        catch
        {
            Clear();
            return null;
        }
    }

    public static void Clear()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); }
        catch { }
    }
}

internal sealed record SavedSession(string Token, string Login);