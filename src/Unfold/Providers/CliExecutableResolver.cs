using System;
using System.Collections.Generic;
using System.IO;

namespace Unfold.Providers;

public static class CliExecutableResolver
{
    private static readonly string[] PreferredExtensions = [".exe", ".cmd", ".bat"];

    public static string? Resolve(string commandName, params string[] extraCandidatePaths)
    {
        if (string.IsNullOrWhiteSpace(commandName))
        {
            return null;
        }

        if (extraCandidatePaths is { Length: > 0 })
        {
            foreach (string candidate in extraCandidatePaths)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                string expanded = Environment.ExpandEnvironmentVariables(candidate.Trim());
                if (File.Exists(expanded))
                {
                    return Path.GetFullPath(expanded);
                }
            }
        }

        string trimmedCommand = commandName.Trim();
        IReadOnlyList<string> extensions = BuildExtensionOrder();

        if (trimmedCommand.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            return ResolveInDirectory(string.Empty, trimmedCommand, extensions);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        char[] invalidPathChars = Path.GetInvalidPathChars();
        string[] directories = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        foreach (string rawDir in directories)
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(dir) || dir.IndexOfAny(invalidPathChars) >= 0)
            {
                continue;
            }

            string? match = ResolveInDirectory(dir, trimmedCommand, extensions);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static string? ResolveInDirectory(string directory, string commandName, IReadOnlyList<string> extensions)
    {
        bool hasExtension = Path.HasExtension(commandName);
        string basePath = string.IsNullOrEmpty(directory)
            ? commandName
            : Path.Combine(directory, commandName);

        if (hasExtension)
        {
            return File.Exists(basePath) ? Path.GetFullPath(basePath) : null;
        }

        foreach (string ext in extensions)
        {
            string candidate = basePath + ext;
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        return null;
    }

    private static IReadOnlyList<string> BuildExtensionOrder()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();

        // Prefer native .exe shims before .cmd/.bat wrappers in the same directory.
        foreach (string ext in PreferredExtensions)
        {
            if (seen.Add(ext))
            {
                ordered.Add(ext);
            }
        }

        string? pathExtEnv = Environment.GetEnvironmentVariable("PATHEXT");
        if (!string.IsNullOrWhiteSpace(pathExtEnv))
        {
            string[] rawExts = pathExtEnv.Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawExt in rawExts)
            {
                string ext = rawExt.Trim();
                if (string.IsNullOrEmpty(ext))
                {
                    continue;
                }

                if (!ext.StartsWith('.'))
                {
                    ext = "." + ext;
                }

                if (seen.Add(ext))
                {
                    ordered.Add(ext);
                }
            }
        }

        return ordered;
    }
}
