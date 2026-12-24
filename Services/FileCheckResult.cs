namespace ChurchDisplayApp.Services;

/// <summary>A file that was not added, and why.</summary>
public sealed record SkippedFile(string Path, string Reason);

/// <summary>The result of checking files before adding them to the playlist.</summary>
public sealed record FileCheckResult(IReadOnlyList<string> Accepted, IReadOnlyList<SkippedFile> Skipped);
