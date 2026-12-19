namespace KHost.Plugins.AppleMusic.Control;

/// <summary>A level a fade still owes Music, kept where neither a Music nor a KHost restart loses
/// it: Music remembers its own volume, so a relaunch after KHost closed mid-fade would otherwise
/// read that 0 as the level the host chose.</summary>
/// <remarks>Implementations may throw; the controller logs it and carries on.</remarks>
internal interface IPendingLevel
{
    /// <summary>1 to 100, or null when nothing is owed.</summary>
    int? Read();

    /// <summary>Null (or 0) clears the record.</summary>
    void Write(int? level);
}

/// <summary>Remembers nothing: a controller built without a record.</summary>
internal sealed class NoPendingLevel : IPendingLevel
{
    public int? Read() => null;

    public void Write(int? level)
    {
    }
}

/// <summary>One number in a small file in the user's local app data: not the plugin folder (an
/// update replaces that) and not the host's settings (a plugin cannot write them).</summary>
internal sealed class PendingLevelFile(string path) : IPendingLevel
{
    public string Path { get; } = path;

    /// <summary>Null where the OS names no local app data folder.</summary>
    public static PendingLevelFile? ForThisUser()
    {
        var root = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);

        return string.IsNullOrWhiteSpace(root)
            ? null
            : new PendingLevelFile(System.IO.Path.Combine(root, "KHost.Plugins.AppleMusic", "pending-level.txt"));
    }

    /// <summary>A file that does not parse is no record: a guess at a level is worse than the one
    /// Music reports.</summary>
    public int? Read()
    {
        if (!File.Exists(Path))
            return null;

        return int.TryParse(File.ReadAllText(Path).Trim(), out var level) && level is > 0 and <= 100
            ? level
            : null;
    }

    /// <summary>Written beside the record and moved over it, so a crash mid-write leaves the old
    /// record or the new one, never half of either.</summary>
    public void Write(int? level)
    {
        if (level is not (> 0 and <= 100))
        {
            File.Delete(Path);
            return;
        }

        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);

        var temporary = Path + ".tmp";
        File.WriteAllText(temporary, level.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temporary, Path, overwrite: true);
    }
}
