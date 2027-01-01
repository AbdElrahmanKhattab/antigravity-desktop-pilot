using System.Reflection;

namespace DesktopPilot.Core.Updates;

/// <summary>
/// Strict Semantic Versioning 2.0.0 value type supporting optional leading 'v',
/// build metadata stripping, prerelease precedence, and assembly version normalization.
/// </summary>
public readonly record struct SemVer(int Major, int Minor, int Patch, string? Prerelease = null) : IComparable<SemVer>
{
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public static bool TryParse(string? raw, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim();
        if (s[0] is 'v' or 'V')
            s = s[1..];

        if (s.Length == 0)
            return false;

        // Strip optional +build metadata (validate non-empty if '+' is present).
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            var buildMeta = s[(plusIdx + 1)..];
            if (buildMeta.Length == 0)
                return false;
            s = s[..plusIdx];
        }

        // Split optional -prerelease.
        string? prerelease = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            prerelease = s[(dashIdx + 1)..];
            s = s[..dashIdx];
            if (!IsValidPrerelease(prerelease))
                return false;
        }

        var parts = s.Split('.');
        if (parts.Length != 3)
            return false;

        if (!TryParseCoreSegment(parts[0], out var major) ||
            !TryParseCoreSegment(parts[1], out var minor) ||
            !TryParseCoreSegment(parts[2], out var patch))
        {
            return false;
        }

        version = new SemVer(major, minor, patch, prerelease);
        return true;
    }

    public static SemVer FromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var infoAttr = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        if (TryParse(infoAttr?.InformationalVersion, out var parsedInfo))
            return parsedInfo;

        return FromVersion(assembly.GetName().Version);
    }

    public static SemVer FromVersion(Version? version)
    {
        if (version is null)
            return new SemVer(1, 0, 0);

        var major = Math.Max(0, version.Major);
        var minor = Math.Max(0, version.Minor);
        var patch = Math.Max(0, version.Build);
        return new SemVer(major, minor, patch);
    }

    public int CompareTo(SemVer other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;

        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var leftIds = Prerelease!.Split('.');
        var rightIds = other.Prerelease!.Split('.');
        var minLen = Math.Min(leftIds.Length, rightIds.Length);

        for (int i = 0; i < minLen; i++)
        {
            var l = leftIds[i];
            var r = rightIds[i];
            if (string.Equals(l, r, StringComparison.Ordinal))
                continue;

            var lNum = IsDigitsOnly(l);
            var rNum = IsDigitsOnly(r);

            if (lNum && rNum)
            {
                // Compare unsigned arbitrary-length decimal identifiers without overflow.
                cmp = l.Length.CompareTo(r.Length);
                return cmp != 0 ? cmp : string.CompareOrdinal(l, r);
            }

            if (lNum) return -1; // SemVer 2.0.0: numeric identifiers have lower precedence than non-numeric.
            if (rNum) return 1;

            return string.CompareOrdinal(l, r);
        }

        return leftIds.Length.CompareTo(rightIds.Length);
    }

    public static bool operator >(SemVer left, SemVer right) => left.CompareTo(right) > 0;
    public static bool operator <(SemVer left, SemVer right) => left.CompareTo(right) < 0;
    public static bool operator >=(SemVer left, SemVer right) => left.CompareTo(right) >= 0;
    public static bool operator <=(SemVer left, SemVer right) => left.CompareTo(right) <= 0;

    public override string ToString() =>
        IsPrerelease ? $"{Major}.{Minor}.{Patch}-{Prerelease}" : $"{Major}.{Minor}.{Patch}";

    private static bool TryParseCoreSegment(string segment, out int value)
    {
        value = 0;
        if (segment.Length == 0 || !IsDigitsOnly(segment))
            return false;
        if (segment.Length > 1 && segment[0] == '0')
            return false;
        return int.TryParse(segment, out value) && value >= 0;
    }

    private static bool IsValidPrerelease(string prerelease)
    {
        if (string.IsNullOrEmpty(prerelease))
            return false;

        var ids = prerelease.Split('.');
        foreach (var id in ids)
        {
            if (id.Length == 0)
                return false;

            bool allDigits = true;
            foreach (var ch in id)
            {
                var isDigit = ch is >= '0' and <= '9';
                var isAlpha = ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '-';
                if (!isDigit && !isAlpha)
                    return false;
                if (!isDigit)
                    allDigits = false;
            }

            if (allDigits && id.Length > 1 && id[0] == '0')
                return false;
        }

        return true;
    }

    private static bool IsDigitsOnly(string s)
    {
        if (s.Length == 0) return false;
        foreach (var ch in s)
        {
            if (ch is < '0' or > '9')
                return false;
        }
        return true;
    }
}
