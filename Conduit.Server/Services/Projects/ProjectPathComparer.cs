namespace Conduit;

/// <summary>Tells project paths apart by case only where the file system does.</summary>
sealed class ProjectPathComparer : IEqualityComparer<string>
{
    public static ProjectPathComparer Instance { get; } = new();

    public bool Equals(string? left, string? right) =>
        GetComparer(left) is var comparer && comparer == GetComparer(right) && comparer.Equals(left, right);

    public int GetHashCode(string path) => GetComparer(path).GetHashCode(path);

    // a Linux server can also reach Windows projects through a WSL drive mount.
    static StringComparer GetComparer(string? path)
        => OperatingSystem.IsLinux() && path is not ['/', 'm', 'n', 't', '/', >= 'a' and <= 'z' or >= 'A' and <= 'Z', '/', ..]
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
}
