using System.Reflection;
using System.Text.Json;

namespace KHost.Plugins.AppleMusic.Tests;

public class ManifestTests
{
    private static JsonElement Manifest()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "KHost.Plugins.AppleMusic", "manifest.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void EverySetting_HasAMatchingProperty()
    {
        var properties = typeof(AppleMusicSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var keys = Manifest().GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("key").GetString()!).ToList();

        Assert.All(keys, key => Assert.Contains(key, properties));
        Assert.Equal(properties.Count, keys.Count);
    }

    [Fact]
    public void Defaults_MatchTheSettingsClass()
    {
        var defaults = new AppleMusicSettings();

        foreach (var setting in Manifest().GetProperty("settings").EnumerateArray())
        {
            if (!setting.TryGetProperty("default", out var value))
                continue;

            var property = typeof(AppleMusicSettings).GetProperty(
                setting.GetProperty("key").GetString()!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!;

            Assert.Equal(value.GetBoolean(), (bool)property.GetValue(defaults)!);
        }
    }

    [Fact]
    public void Version_MatchesTheAssembly()
    {
        var assembly = typeof(AppleMusicPlugin).Assembly.GetName().Version!;

        Assert.Equal($"{assembly.Major}.{assembly.Minor}.{assembly.Build}", Manifest().GetProperty("version").GetString());
    }

    [Fact]
    public void Author_IsMichaelRiddle()
        => Assert.Equal("Michael Riddle", Manifest().GetProperty("author").GetString());
}
