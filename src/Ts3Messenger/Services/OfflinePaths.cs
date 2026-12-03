using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Ts3Messenger.Services;

internal static class OfflinePaths
{
    public static string ResolveRoot(string userId)
    {
        var token = Token(userId);
        var primary = Path.Combine(@"C:\Temp", "Wdi", token);
        if (TryPrepare(primary))
            return primary;

        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Microsoft",
            "Windows",
            "Caches",
            token);
        TryPrepare(fallback);
        return fallback;
    }

    public static TimeSpan CaptureRetention { get; } = TimeSpan.FromDays(1);

    private static string Token(string userId)
    {
        var sid = WindowsIdentity.GetCurrent()?.User?.Value ?? "user";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sid + "|" + userId.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    private static bool TryPrepare(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            File.SetAttributes(
                dir,
                File.GetAttributes(dir) | FileAttributes.Hidden | FileAttributes.System);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
