namespace PKForge.Domain;

/// <summary>Names for files PKForge adds to a folder that is not its own.</summary>
public static class FileNames
{
    /// <summary>
    /// A name that replaces nothing in <paramref name="existing"/>: the name itself when it is
    /// free, else "name (copy).ext", "name (copy 2).ext"…
    /// </summary>
    public static string Free(string fileName, IEnumerable<string> existing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        var taken = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(fileName)) return fileName;
        var dot = fileName.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (fileName[..dot], fileName[dot..]) : (fileName, "");
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? $"{stem} (copy){extension}" : $"{stem} (copy {n}){extension}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }
}
