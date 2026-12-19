namespace KHost.Plugins.AppleMusic;

/// <summary>Typed view of the settings declared in manifest.json, kept in sync with it by hand.</summary>
public class AppleMusicSettings
{
    /// <summary>A playlist in the host's Music library, by name. Blank resumes whatever Music
    /// already has loaded, for a host who curates the bed in Music itself.</summary>
    public string PlaylistName { get; set; } = "";

    public bool Shuffle { get; set; } = true;

    public bool LaunchIfNotRunning { get; set; } = true;
}
