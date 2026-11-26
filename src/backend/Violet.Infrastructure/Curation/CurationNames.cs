namespace Violet.Infrastructure.Curation;

/// <summary>The rule shared by collection names and manual tag names, whether they come from curation or a capture.</summary>
public static class CurationNames
{
    /// <summary>Longest name after trimming.</summary>
    public const int MaxChars = 256;

    /// <summary>Trims a name and returns null when it is blank, longer than <see cref="MaxChars"/>, or contains NUL.</summary>
    public static string? Normalize(string? name) => name?.Trim() is { Length: > 0 and <= MaxChars } trimmed && !trimmed.Contains('\0')
        ? trimmed : null;
}
