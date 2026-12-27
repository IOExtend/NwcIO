using System.Runtime.InteropServices;

namespace NwcIO.Tests;

/// <summary>The short 8.3 spelling Windows gives a path, for tests of names that reach one entry two ways.</summary>
internal static class ShortPaths
{
    /// <summary>The short spelling of an existing path, or null where it has none other than its own.</summary>
    internal static string? Of(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var buffer = new char[32_768];
        uint length = GetShortPathName(path, buffer, (uint)buffer.Length);
        if (length == 0 || length >= buffer.Length) return null;
        string shortPath = new(buffer, 0, (int)length);
        return string.Equals(Path.GetFileName(shortPath), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ? null : shortPath;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, uint length);
}
