using KHost.Abstractions.Services;

namespace KHost.Plugins.AppleMusic;

/// <summary>Names the settings class the host binds and serves as IOptions to this plugin.</summary>
public sealed class AppleMusicPlugin : IPlugin<AppleMusicSettings>;
