using System.Reflection;

namespace Ts3Messenger.Services;

internal static class AppVersion
{
    public static string Label => Format(Assembly.GetExecutingAssembly().GetName().Version);

    public static string ProductTitle => $"TS3 Messenger {Label}";

    private static string Format(Version? version)
    {
        if (version == null)
            return "v?";
        return $"v{version.Major}.{version.Minor}.{version.Build}";
    }
}