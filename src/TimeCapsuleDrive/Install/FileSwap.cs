namespace TimeCapsuleDrive.Install;

/// <summary>
/// Replaces program files so that it can be undone. The old file is renamed aside rather than overwritten:
/// Windows allows that even while the file is running or loaded, and it is still there if something fails.
/// </summary>
sealed class FileSwap
{
    const string Mark = ".old-";
    readonly List<(string Path, string Aside)> _replaced = new();

    public void Replace(string path, Action<string> write)
    {
        if (File.Exists(path))
        {
            string aside = NewAsideName(path);
            Move(path, aside);
            _replaced.Add((path, aside)); // before writing: a failed write is undone too
        }
        write(path);
    }

    /// <summary>
    /// Puts the old files back. A file that had no predecessor stays, so that a first installation which
    /// failed can still be removed through "Apps and features".
    /// </summary>
    public void Undo()
    {
        Exception? failed = null;
        foreach (var (path, aside) in Enumerable.Reverse(_replaced))
        {
            try
            {
                if (File.Exists(path)) Move(path, NewAsideName(path));
                Move(aside, path);
            }
            catch (Exception e) { failed = e; }
        }
        _replaced.Clear();
        if (failed != null) throw failed;
    }

    /// <summary>Removes files renamed aside earlier; one that is still in use is left for next time.</summary>
    public static void DeleteLeftovers(string dir)
    {
        try
        {
            foreach (var file in Directory.GetFiles(dir, "*" + Mark + "*"))
                try { File.Delete(file); } catch (Exception) { }
        }
        catch (Exception) { }
    }

    static string NewAsideName(string path) => path + Mark + Guid.NewGuid().ToString("N");

    static void Move(string from, string to)
    {
        // A virus scanner may hold a file for a moment.
        for (int i = 0; ; i++)
        {
            try { File.Move(from, to); return; }
            catch (Exception e) when (i < 10 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
    }
}
