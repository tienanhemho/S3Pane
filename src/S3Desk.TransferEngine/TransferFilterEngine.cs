using System.Text.RegularExpressions;

namespace S3Desk.TransferEngine;

public static class TransferFilterEngine
{
    public static bool ShouldInclude(string relativePath, string? includePatterns, string? excludePatterns)
    {
        var normalizedPath = relativePath.Replace('\\', '/').TrimStart('/');
        var fileName = Path.GetFileName(normalizedPath);

        var includes = ParsePatterns(includePatterns);
        if (includes.Count > 0 && !includes.Any(p => Matches(normalizedPath, fileName, p, isExclude: false)))
        {
            return false;
        }

        var excludes = ParsePatterns(excludePatterns);
        if (excludes.Count > 0 && excludes.Any(p => Matches(normalizedPath, fileName, p, isExclude: true)))
        {
            return false;
        }

        return true;
    }

    private static List<string> ParsePatterns(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static bool Matches(string normalizedPath, string fileName, string pattern, bool isExclude)
    {
        if (pattern.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            var regexText = pattern[3..];
            try
            {
                return Regex.IsMatch(normalizedPath, regexText, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            }
            catch (RegexMatchTimeoutException)
            {
                // Fail-closed for exclude rules (never accidentally leak/delete excluded files on regex timeout)
                return isExclude;
            }
            catch (ArgumentException)
            {
                // Fail-closed for invalid exclude regex patterns so broken secret exclusions never silently fail open
                return isExclude;
            }
        }

        // Strip leading '/' so patterns like "/.env" or "/.git/**" match normalized relative paths cleanly
        var cleanPattern = pattern.Replace('\\', '/').TrimStart('/');
        var target = cleanPattern.Contains('/') ? normalizedPath : fileName;

        // "**/" matches zero or more directory segments so "**/*.key" matches root "secret.key" and "a/b/secret.key"
        var regexPattern = "^" + Regex.Escape(cleanPattern)
            .Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]") + "$";

        try
        {
            return Regex.IsMatch(target, regexPattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
        }
        catch (RegexMatchTimeoutException)
        {
            return isExclude;
        }
    }
}
