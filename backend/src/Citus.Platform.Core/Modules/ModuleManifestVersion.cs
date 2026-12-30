namespace Citus.Platform.Core.Modules;

/// <summary>Semantic version (three numeric segments) used by module manifests.</summary>
public readonly record struct ModuleManifestVersion(int Major, int Minor, int Patch) : IComparable<ModuleManifestVersion>
{
    private static readonly System.Text.RegularExpressions.Regex Pattern =
        new(@"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool TryParse(string? value, out ModuleManifestVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var match = Pattern.Match(value.Trim());
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["major"].Value, out var major)
            || !int.TryParse(match.Groups["minor"].Value, out var minor)
            || !int.TryParse(match.Groups["patch"].Value, out var patch))
        {
            return false;
        }

        version = new ModuleManifestVersion(major, minor, patch);
        return true;
    }

    public static bool TryParse(string value) => TryParse(value, out _);

    public int CompareTo(ModuleManifestVersion other)
    {
        var major = Major.CompareTo(other.Major);
        if (major != 0) return major;
        var minor = Minor.CompareTo(other.Minor);
        if (minor != 0) return minor;
        return Patch.CompareTo(other.Patch);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}
