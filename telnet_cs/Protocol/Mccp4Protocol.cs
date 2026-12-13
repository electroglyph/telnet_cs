namespace telnet_cs.Protocol;

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;

internal static class Mccp4Protocol
{
    internal const int Option = (int)Options.Mccp4;
    internal const byte Accept = 1;
    internal const byte Begin = 2;
    internal const byte Negative = 252;
    internal const int MaxListBytes = 4096;
    internal const int MaxWindowLog = 23;

    internal static bool Pending(NegotiationState state, int option) =>
        state[option] != (NegotiationState.SideState.No, NegotiationState.SideState.No);

    internal static bool LegacyPending(NegotiationState state) =>
        Pending(state, (int)Options.Mccp1) || Pending(state, (int)Options.Mccp2) || Pending(state, (int)Options.Mccp3);

    internal static byte[] AcceptList(bool zstd) =>
        zstd ? [Accept, .. "zstd,deflate"u8] : [Accept, .. "deflate"u8];

    // Split outside quoted parameter values. An unsupported constraint
    // disqualifies only that variant, never a later bare encoding.
    internal static (string Name, int WindowLog)? Select(ReadOnlySpan<byte> list, bool zstd)
    {
        if (list.Length is 0 or > MaxListBytes || list.ContainsAnyExceptInRange((byte)32, (byte)126))
        {
            return null;
        }

        bool quoted = false;
        int start = 0;
        for (int i = 0; i <= list.Length; i++)
        {
            if (i < list.Length)
            {
                if (quoted && list[i] == '\\')
                {
                    i++;
                    continue;
                }

                if (list[i] == '"')
                {
                    quoted = !quoted;
                }

                if (quoted || list[i] != ',')
                {
                    continue;
                }
            }

            var item = Encoding.ASCII.GetString(list[start..i]).Trim();
            start = i + 1;
            if (quoted || item.Count(c => c == ';') > 16 ||
                !NameValueWithParametersHeaderValue.TryParse(item.TrimEnd(';'), out var value) ||
                value.Value is not null)
            {
                continue;
            }

            if (value.Name == "deflate" && value.Parameters.Count == 0)
            {
                return ("deflate", 0);
            }

            if (value.Name == "zstd" && zstd)
            {
                if (value.Parameters.Count == 0)
                {
                    return ("zstd", MaxWindowLog);
                }

                if (value.Parameters.Count == 1 && value.Parameters.First() is { Name: "wlog" or "windowLog", Value: { } log }
                    && int.TryParse(log.Trim('"'), NumberStyles.None, CultureInfo.InvariantCulture, out int window) && window is >= 10 and <= MaxWindowLog)
                {
                    return ("zstd", window);
                }
            }
        }

        return null;
    }
}
