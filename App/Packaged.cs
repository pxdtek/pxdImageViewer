using System.Runtime.InteropServices;

namespace pxdImageViewer.App;

/// <summary>Whether this copy runs as an MSIX package (the Microsoft Store build). The zip build never is.</summary>
internal static class Packaged
{
    private static readonly Lazy<bool> Is = new(Check);

    public static bool IsPackaged => Is.Value;

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref int length, IntPtr name);

    private static bool Check()
    {
        if (Environment.GetEnvironmentVariable("PXDVIEW_FAKE_PACKAGED") == "1")
            return true;   // renders of the Store look
        if (!OperatingSystem.IsWindowsVersionAtLeast(8))
            return false;
        try
        {
            var length = 0;
            return GetCurrentPackageFullName(ref length, IntPtr.Zero) == 122;   // 15700 = not packaged
        }
        catch
        {
            return false;
        }
    }
}
