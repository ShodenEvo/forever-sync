using System.IO;
using System.IO.Compression;

namespace ForeverSync;

public static class AccountArchive
{
    public const string WholeFolder = ".forever-sync-whole-wtf-v1";
    const string ArchiveRoot = "WTF/";
    public const long MaxCompressed = 32L * 1024 * 1024;
    const long MaxExpanded = 256L * 1024 * 1024;
    const int MaxEntries = 25000;

    static FileStream LockAccount(string wtf, string account, out string target, out string work)
    {
        if (!GameFolders.IsAccountName(account)) throw new InvalidDataException("Invalid account folder name.");
        bool whole = account == WholeFolder;
        target = whole ? Path.GetFullPath(wtf) : Path.Combine(wtf, "Account", account);
        if (whole && !new DirectoryInfo(target).Name.Equals("WTF", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a WTF folder for a whole-folder sync.");
        work = whole ? Path.Combine(Directory.GetParent(target)!.FullName, ".forever-sync", "whole-wtf")
            : Path.Combine(wtf, ".forever-sync", account);
        GameFolders.EnsurePlainPath(target);
        GameFolders.EnsurePlainPath(work);
        GameFolders.RequireGameClosed(wtf);
        Directory.CreateDirectory(work);
        var path = Path.Combine(work, "sync.lock");
        GameFolders.EnsurePlainPath(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    static string BackupName(string work) => Path.Combine(work,
        "backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);

    static void RecoverPrevious(string previous, string target, string work)
    {
        GameFolders.EnsurePlainPath(previous);
        if (Directory.Exists(previous))
            Directory.Move(previous, Directory.Exists(target) ? BackupName(work) : target);
    }

    public static void PackAccount(string wtf, string account, string archive)
    {
        using var accountLock = LockAccount(wtf, account, out var target, out var work);
        RecoverPrevious(Path.Combine(work, "previous"), target, work);
        Pack(target, archive, account == WholeFolder);
        GameFolders.RequireGameClosed(wtf);
    }

    static void Pack(string source, string archive, bool whole)
    {
        GameFolders.EnsurePlainPath(source);
        int entries = 0, files = 0;
        long size = 0;
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            void AddFolder(DirectoryInfo parent)
            {
                foreach (var item in parent.EnumerateFileSystemInfos())
                {
                    if (whole && parent.FullName == source && item.Name.Equals(".forever-sync", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (++entries > MaxEntries) throw new IOException("This account contains too many files and folders.");
                    if ((item.Attributes & FileAttributes.ReparsePoint) != 0 || !GameFolders.ValidName(item.Name))
                        throw new IOException("This account contains a linked item or an unsupported filename.");
                    var relative = Path.GetRelativePath(source, item.FullName).Replace('\\', '/');
                    if (whole) relative = ArchiveRoot + relative;
                    if (item is DirectoryInfo child)
                    {
                        zip.CreateEntry(relative + "/");
                        AddFolder(child);
                    }
                    else
                    {
                        using var input = File.OpenRead(item.FullName);
                        size += input.Length;
                        if (size > MaxExpanded) throw new IOException("The account exceeds the 256 MiB uncompressed limit.");
                        var entry = zip.CreateEntry(relative, CompressionLevel.Fastest);
                        if (item.LastWriteTime.Year is >= 1980 and <= 2107) entry.LastWriteTime = item.LastWriteTime;
                        using var output = entry.Open();
                        input.CopyTo(output);
                        files++;
                    }
                }
            }
            AddFolder(new DirectoryInfo(source));
        }
        if (files == 0) throw new IOException("This account has no settings files to upload.");
        if (new FileInfo(archive).Length > MaxCompressed) throw new IOException("The settings archive exceeds 32 MiB.");
    }

    static void Unpack(string archive, string stage, bool whole)
    {
        if (new FileInfo(archive).Length > MaxCompressed) throw new InvalidDataException("The download exceeds 32 MiB.");
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("The download contains too many entries.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[81920];
        long total = 0;
        int files = 0;
        foreach (var entry in zip.Entries)
        {
            bool directory = entry.FullName.EndsWith('/');
            string name = directory ? entry.FullName[..^1] : entry.FullName;
            if (whole)
            {
                if (!name.StartsWith(ArchiveRoot, StringComparison.Ordinal))
                    throw new InvalidDataException("This download is not a whole WTF folder snapshot.");
                name = name[ArchiveRoot.Length..];
                if (name.Split('/')[0].Equals(".forever-sync", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download contains Forever Sync recovery files.");
            }
            if (name.Split('/').Any(n => !GameFolders.ValidName(n)) || !seen.Add(name)
                || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("The archive contains an unsupported path or duplicate entry.");
            string output = Path.Combine(stage, name.Replace('/', Path.DirectorySeparatorChar));
            if (directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("The archive contains an invalid folder.");
                Directory.CreateDirectory(output);
                continue;
            }
            if (entry.Length > MaxExpanded - total) throw new InvalidDataException("The download exceeds the expanded size limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using (var input = entry.Open())
            using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                long written = 0;
                int count;
                while ((count = input.Read(buffer)) > 0)
                {
                    written += count;
                    if (written > entry.Length) throw new InvalidDataException("The archive contains an invalid file size.");
                    file.Write(buffer, 0, count);
                }
                if (written != entry.Length) throw new InvalidDataException("The download is incomplete.");
                total += written;
            }
            File.SetLastWriteTimeUtc(output, entry.LastWriteTime.UtcDateTime);
            files++;
        }
        if (files == 0) throw new InvalidDataException("The download contains no settings files.");
    }

    public static string? Restore(string wtf, string account, string archive)
    {
        using var accountLock = LockAccount(wtf, account, out var target, out var work);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string previous = Path.Combine(work, "previous");
        string stage = Path.Combine(work, "staging-" + Guid.NewGuid().ToString("N"));
        string backup = BackupName(work);
        RecoverPrevious(previous, target, work);
        Directory.CreateDirectory(stage);
        try
        {
            Unpack(archive, stage, account == WholeFolder);
            GameFolders.RequireGameClosed(wtf);
            bool existing = Directory.Exists(target);
            if (existing) Directory.Move(target, previous);
            try { Directory.Move(stage, target); }
            catch
            {
                if (existing) Directory.Move(previous, target);
                throw;
            }
            if (!existing) return null;
            try { Directory.Move(previous, backup); }
            catch (IOException) { return previous; }
            catch (UnauthorizedAccessException) { return previous; }
            return backup;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }
}
