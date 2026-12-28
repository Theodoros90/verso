using System.Globalization;
using Microsoft.Extensions.Primitives;

namespace Verso.Api.Common;

/// <summary>The <c>wait</c> preference of the <c>Prefer</c> request header (RFC 7240). Preferences it doesn't know or can't read are ignored, as the RFC asks.</summary>
public static class PreferHeader
{
    /// <summary>The seconds the caller is ready to wait, or 0. The first <c>wait</c> counts.</summary>
    public static int WaitSeconds(StringValues header)
    {
        foreach (var preference in header.SelectMany(line => (line ?? "").Split(',')))
        {
            var parts = preference.Split(';')[0].Split('=', 2, StringSplitOptions.TrimEntries); // parameters after ';' mean nothing for wait
            if (parts.Length == 2 && parts[0].Equals("wait", StringComparison.OrdinalIgnoreCase))
            {
                return int.TryParse(parts[1].Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;
            }
        }

        return 0;
    }
}
