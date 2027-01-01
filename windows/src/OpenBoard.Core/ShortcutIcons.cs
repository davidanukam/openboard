using System.Runtime.InteropServices;

namespace OpenBoard.Core;

public static partial class ShortcutIcons
{
    // Without an explicit identity Explorer can keep the launching shortcut's original
    // icon for the entire process, ignoring subsequent WM_SETICON messages.
    internal const string AppId = "OpenBoard.App";
    private static string? launchingShortcut;

    public static void InitializeTaskbar()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Setting an explicit ID replaces the startup title that holds the shortcut path.
        launchingShortcut = LaunchingShortcut();
        _ = SetCurrentProcessExplicitAppUserModelID(AppId);
    }

    public static void Refresh(string icon)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } exe) return;
        if (launchingShortcut is { } shortcut) Update(shortcut, exe, icon);
        RefreshFolders(ShortcutFolders(), exe, icon);
    }

    // Include a shortcut outside the standard folders without searching the user's drive.
    private static unsafe string? LaunchingShortcut()
    {
        const uint titleIsLinkName = 0x800;
        StartupInfo info = default;
        GetStartupInfoW(&info);
        if ((info.Flags & titleIsLinkName) == 0) return null;
        var path = Marshal.PtrToStringUni(info.Title);
        return path is not null && Path.IsPathFullyQualified(path) && path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            ? path : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error;
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial void GetStartupInfoW(StartupInfo* info);

    private static string? PinsFolder()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return roaming.Length == 0 ? null : Path.Combine(roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
    }

    public static void MatchExistingPins(string icon)
    {
        if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } exe && PinsFolder() is { } pins)
            RefreshFolders([pins], exe, icon);
    }

    internal static IEnumerable<string> ShortcutFolders()
    {
        foreach (var location in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
        {
            var root = Environment.GetFolderPath(location);
            if (root.Length == 0) continue;
            yield return root;
            foreach (var folder in Subfolders(root)) yield return folder;
        }
        yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (PinsFolder() is { } pins) yield return pins;
    }

    internal static IEnumerable<string> Subfolders(string root)
    {
        if (!Directory.Exists(root)) yield break;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        string[] folders;
        try { folders = Directory.GetDirectories(root, "*", options); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var folder in folders) yield return folder;
    }

    internal static int RefreshFolders(IEnumerable<string> folders, string exe, string icon)
    {
        var updated = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            if (string.IsNullOrEmpty(folder) || !seen.Add(folder) || !Directory.Exists(folder)) continue;
            var folderUpdated = 0;
            try
            {
                foreach (var path in Directory.EnumerateFiles(folder, "*.lnk"))
                {
                    if (Update(path, exe, icon)) folderUpdated++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (folderUpdated > 0)
            {
                updated += folderUpdated;
                NotifyDirectory(folder);
            }
        }
        return updated;
    }

    private static string NormalizePath(string value)
    {
        if (value.Length == 0) return value;
        var expanded = Environment.ExpandEnvironmentVariables(value);
        try { return Path.GetFullPath(expanded); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return expanded; }
    }

    private static unsafe void NotifyDirectory(string folder)
    {
        const int updateDir = 0x1000;
        const uint pathW = 5;
        fixed (char* dir = folder)
            SHChangeNotify(updateDir, pathW, (nint)dir, 0);
    }

    private static bool ManagedIcon(string current, string exe, string icon)
    {
        if (current.Length == 0 || NormalizePath(current).Equals(NormalizePath(exe), StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(Path.GetDirectoryName(NormalizePath(current)), Path.GetDirectoryName(NormalizePath(icon)), StringComparison.OrdinalIgnoreCase))
            return false;
        var name = Path.GetFileName(current);
        return Enum.GetValues<AppIconStyle>().Any(style => Enum.GetValues<AppIconLook>().Any(look =>
            name.Equals(AppIconArt.FileName(style, look), StringComparison.OrdinalIgnoreCase)));
    }

    // IShellLinkW and IPersistFile via their COM slots to support NativeAOT without a runtime wrapper.
    internal static unsafe bool Update(string path, string exe, string icon)
    {
        if (!File.Exists(path)) return false;
        var clsid = new Guid("00021401-0000-0000-C000-000000000046");
        var shellLink = new Guid("000214F9-0000-0000-C000-000000000046");
        var persistFile = new Guid("0000010B-0000-0000-C000-000000000046");
        const uint inProcServer = 1, readWrite = 2, rawPath = 4;
        const int getPath = 3, getIconLocation = 16, setIconLocation = 17, load = 5, save = 6;
        nint link = 0, file = 0;
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                return false;
            if (CoCreateInstance(ref clsid, 0, inProcServer, ref shellLink, out link) != 0 ||
                Marshal.QueryInterface(link, ref persistFile, out file) != 0) return false;
            var shell = *(nint**)link;
            var persist = *(nint**)file;
            fixed (char* name = path, location = icon)
            {
                if (((delegate* unmanaged[Stdcall]<nint, char*, uint, int>)persist[load])(file, name, readWrite) != 0)
                    return false;
                const int capacity = 1024;
                char* buffer = stackalloc char[capacity];
                if (((delegate* unmanaged[Stdcall]<nint, char*, int, nint, uint, int>)shell[getPath])
                    (link, buffer, capacity, 0, rawPath) != 0 ||
                    !NormalizePath(exe).Equals(NormalizePath(new string(buffer)), StringComparison.OrdinalIgnoreCase)) return false;

                int index = 0;
                if (((delegate* unmanaged[Stdcall]<nint, char*, int, int*, int>)shell[getIconLocation])
                    (link, buffer, capacity, &index) != 0 || index != 0) return false;
                var current = new string(buffer);
                if (!ManagedIcon(current, exe, icon)) return false;
                var changed = SetMissingAppId(link);
                if (!NormalizePath(current).Equals(NormalizePath(icon), StringComparison.OrdinalIgnoreCase))
                {
                    if (((delegate* unmanaged[Stdcall]<nint, char*, int, int>)shell[setIconLocation])(link, location, 0) != 0)
                        return false;
                    changed = true;
                }
                if (!changed || ((delegate* unmanaged[Stdcall]<nint, char*, int, int>)persist[save])(file, name, 1) != 0) return false;
                const int updateItem = 0x2000;
                const uint pathW = 5;
                SHChangeNotify(updateItem, pathW, (nint)name, 0);
                return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException) { return false; }
        finally
        {
            if (file != 0) Marshal.Release(file);
            if (link != 0) Marshal.Release(link);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Id; }

    // PROPVARIANT on x64 and ARM64. The string is borrowed only during SetValue.
    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant { public ushort Type, Reserved1, Reserved2, Reserved3; public nint Data, Extra; }

    private static unsafe bool SetMissingAppId(nint link)
    {
        var propertyStore = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        if (Marshal.QueryInterface(link, ref propertyStore, out var store) != 0) return false;
        try
        {
            const int getValue = 5, setValue = 6;
            var methods = *(nint**)store;
            var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
            PropVariant current = default;
            if (((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)methods[getValue])(store, &key, &current) < 0)
                return false;
            // Preserve an identity supplied by an installer or a custom launcher.
            if (current.Type != 0)
            {
                PropVariantClear(&current);
                return false;
            }
            fixed (char* id = AppId)
            {
                var value = new PropVariant { Type = 31 /* VT_LPWSTR */, Data = (nint)id };
                return ((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)methods[setValue])(store, &key, &value) >= 0;
            }
        }
        finally { Marshal.Release(store); }
    }

    [LibraryImport("ole32.dll")]
    private static unsafe partial int PropVariantClear(PropVariant* value);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string id);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(ref Guid clsid, nint outer, uint context, ref Guid iid, out nint result);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
