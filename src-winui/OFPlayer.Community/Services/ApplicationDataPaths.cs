namespace OFPlayer_WinUI.Services;

/// <summary>Community edition data root. Defaults to %LOCALAPPDATA%\ofplayer-community, with optional --data-root isolation.</summary>
internal static class ApplicationDataPaths
{
    private static readonly (string Root, bool HasOverride) Resolved = ResolveRoot();

    internal static string Root => Resolved.Root;
    internal static string VideoRoot => Root;
    internal static bool HasExplicitOverride => Resolved.HasOverride;

    private static (string Root, bool HasOverride) ResolveRoot()
    {
        var cliOverride = ReadDataRootArgument(Environment.GetCommandLineArgs());
        if (!string.IsNullOrWhiteSpace(cliOverride))
        {
            var full = Path.GetFullPath(cliOverride);
            EnsureNotReservedCommercialRoot(full);
            return (full, true);
        }

#if DEBUG
        var fixture = Environment.GetEnvironmentVariable("OFPLAYER_COMMUNITY_FIXTURE_ROOT");
        if (!string.IsNullOrWhiteSpace(fixture))
        {
            var full = Path.GetFullPath(fixture);
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ofplayer-community-fixtures")) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || !File.Exists(Path.Combine(full, ".community-fixture")))
                throw new InvalidOperationException("Development fixture root must be a marked directory inside the temporary fixture workspace.");
            return (full, true);
        }
#endif
        return (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ofplayer-community"), false);
    }

    private static string? ReadDataRootArgument(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--data-root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];
            const string prefix = "--data-root=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return arg[prefix.Length..];
        }
        return null;
    }

    private static void EnsureNotReservedCommercialRoot(string candidateFullPath)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            return;
        var normalized = candidateFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var reservedName in new[] { "ofplayer", "ofplayer-winui", "OFPlayer.Video" })
        {
            var reserved = Path.GetFullPath(Path.Combine(local, reservedName))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalized, reserved, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Reserved existing application data root.");
        }
    }
}
