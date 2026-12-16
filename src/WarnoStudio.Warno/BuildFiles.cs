using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

internal static class BuildFiles
{
    internal const string Marker = "warnostudio-project.txt";
    internal static string Owner(ModProject project) =>
        Guid.TryParseExact(project.Id,"N",out _) ? $"Created by WARNO Studio for project {project.Id}" :
        throw new InvalidDataException("Invalid project ID.");

    internal static bool Owned(string path, ModProject project)
    {
        var marker = Path.Combine(path,Marker);
        return Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)
            && File.Exists(marker) && File.ReadAllText(marker).Trim() == Owner(project);
    }

    internal static void RequireAvailable(string path, ModProject project)
    {
        if (Directory.Exists(path) && !Owned(path,project))
            throw new InvalidOperationException($"Cannot replace {path}. Ownership by this project could not be verified. Choose a new name.");
    }

    internal static string Relative(string path)
    {
        var parts = path.Replace('\\','/').Split('/');
        if (parts.Length < 2 || !path.EndsWith(".ndf",StringComparison.OrdinalIgnoreCase) ||
            !(parts[0].Equals("GameData",StringComparison.OrdinalIgnoreCase) || parts[0].Equals("CommonData",StringComparison.OrdinalIgnoreCase)) ||
            parts.Any(p=>p.Length==0 || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars())>=0))
            throw new InvalidDataException($"Invalid SDK data path: {path}");
        return string.Join('/',parts);
    }

    internal static string DataFile(string root,string relative)
    {
        var path=root;
        foreach(var part in Relative(relative).Split('/'))
        {
            path=Path.Combine(path,part);
            if ((Directory.Exists(path)||File.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Linked data path: {path}");
        }
        return path;
    }
}

// Keep the previous directories on the same volume until the whole build succeeds.
internal sealed class OutputTransaction : IDisposable
{
    private readonly Stack<(string Path,string? Backup)> saved = new();
    private bool committed;
    public void Reserve(string path,bool copy=false)
    {
        string? backup=null;
        if(Directory.Exists(path))
        {
            backup=path+".warnostudio-backup-"+Guid.NewGuid().ToString("N");
            Directory.Move(path,backup);
        }
        saved.Push((path,backup));
        if(copy && backup!=null) CopyTree(backup,path);
    }
    private static void CopyTree(string source,string target)
    {
        Directory.CreateDirectory(target);
        foreach(var entry in Directory.EnumerateFileSystemEntries(source))
        {
            var dest=Path.Combine(target,Path.GetFileName(entry));
            var attrs=File.GetAttributes(entry);
            if(attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Linked SDK entry: {entry}");
            if(attrs.HasFlag(FileAttributes.Directory)) CopyTree(entry,dest);
            else File.Copy(entry,dest);
        }
    }
    public void Commit() => committed=true;
    public void Dispose()
    {
        foreach(var (path,backup) in saved)
        {
            if(!committed)
            {
                if(Directory.Exists(path)) Directory.Move(path,path+".warnostudio-incomplete-"+Guid.NewGuid().ToString("N"));
                if(backup!=null) Directory.Move(backup,path);
            }
            else if(backup!=null)
            {
                try { Directory.Delete(backup,true); }
                catch(IOException) { /* Preserve a locked backup. */ }
                catch(UnauthorizedAccessException) { }
            }
        }
    }
}
