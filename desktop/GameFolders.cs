using System.Diagnostics;
using System.IO;

namespace ForeverSync;

public static class GameFolders
{
    public static string? Resolve(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection) || !Directory.Exists(selection)) return null;
        var folder = new DirectoryInfo(selection);
        IEnumerable<string> candidates = folder.Name.Equals("WTF", StringComparison.OrdinalIgnoreCase)
            ? [folder.FullName]
            : [Path.Combine(folder.FullName, "_forever_", "WTF"), Path.Combine(folder.FullName, "WTF")];
        foreach (var path in candidates)
        {
            var versionFolder = Directory.GetParent(path)!;
            bool freshInstall = versionFolder.Name.Equals("_forever_", StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(versionFolder.FullName, "Wow.exe"));
            if (Directory.Exists(Path.Combine(path, "Account")) || File.Exists(Path.Combine(path, "Config.wtf")) || freshInstall)
            {
                EnsurePlainPath(Path.Combine(path, "Account"));
                return path;
            }
        }
        return null;
    }

    public static string? Detect(string? previous)
    {
        var roots = new List<string?> { previous, @"E:\Games\World of Warcraft" };
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            foreach (var parent in new[] { "Games", "Program Files (x86)", "Program Files", "" })
                roots.Add(Path.Combine(drive.RootDirectory.FullName, parent, "World of Warcraft", "_forever_"));
        }
        foreach (var root in roots)
        {
            try { if (Resolve(root) is string wtf) return wtf; }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return null;
    }

    public static IEnumerable<string> Accounts(string wtf)
    {
        var folder = Path.Combine(wtf, "Account");
        EnsurePlainPath(folder);
        if (!Directory.Exists(folder)) yield break;
        foreach (var dir in new DirectoryInfo(folder).EnumerateDirectories())
            if ((dir.Attributes & FileAttributes.ReparsePoint) == 0 && IsAccountName(dir.Name))
                yield return dir.Name;
    }

    public static bool IsAccountName(string name) => ValidName(name) &&
        !name.Equals("SavedVariables", StringComparison.OrdinalIgnoreCase);

    public static bool ValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".."
            || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$")
            && !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]));
    }

    public static void EnsurePlainPath(string path)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent)
        {
            try
            {
                if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked files or folders cannot be synced. Choose a normal game folder.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static void RequireGameClosed(string wtf)
    {
        if (GameRunning(wtf, true))
            throw new IOException("Close WoW Forever so it finishes saving your settings, then try again.");
    }

    public static bool GameRunning(string wtf) => GameRunning(wtf, false);

    static bool GameRunning(string wtf, bool blockUnknown)
    {
        var game = Directory.GetParent(wtf)!.FullName + Path.DirectorySeparatorChar;
        foreach (var name in new[] { "Wow", "WowClassic", "Wow-64", "WowClassicT" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? executable;
                    try { executable = process.MainModule?.FileName; }
                    catch (InvalidOperationException) { continue; }
                    catch (System.ComponentModel.Win32Exception) { executable = null; }
                    if (executable == null ? blockUnknown : executable.StartsWith(game, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        return false;
    }
}
