using System.Globalization;

namespace RunScope.Api.Features.Trackers;

// One GPS fix from a tracker report
public record TrackerFix(double Longitude, double Latitude, DateTime Time, double? SpeedKph, double? Hdop);

// A message from a Queclink tracker, in its @Track text protocol:
//   +RESP:GTFRI,<protocol version>,<IMEI>,<device name>,...,<send time>,<count>$
// +RESP is a live report, +BUFF one it saved while it had no signal, +ACK an
// acknowledgement (of a command, or its heartbeat).
public record AtTrackMessage(string Prefix, string Type, string[] Fields)
{
    public string ProtocolVersion => Fields.Length > 0 ? Fields[0] : "";
    public string Imei            => Fields.Length > 1 ? Fields[1] : "";
    // Every message ends with its count number, which acknowledgements echo
    public string CountNumber     => Fields.Length > 0 ? Fields[^1] : "";

    public bool IsReport    => Prefix is "+RESP" or "+BUFF";
    public bool IsAck       => Prefix == "+ACK";
    public bool IsHeartbeat => IsAck && Type == "GTHBD";

    // An acknowledgement of a command carries the command's serial number
    // just before its send time and count number
    public string? AckSerialNumber => IsAck && !IsHeartbeat && Fields.Length >= 3 ? Fields[^3] : null;
}

public static class AtTrack
{
    private const string TimeFormat = "yyyyMMddHHmmss";

    // Reads one message (with or without its trailing $). Null for anything
    // that isn't a well-formed @Track message.
    public static AtTrackMessage? Parse(string raw)
    {
        var text = raw.Trim().TrimEnd('$');
        var colon = text.IndexOf(':');
        var comma = text.IndexOf(',');
        if (colon <= 0 || comma < colon) return null;

        var prefix = text[..colon];
        if (prefix is not ("+RESP" or "+BUFF" or "+ACK")) return null;

        var type = text[(colon + 1)..comma];
        if (!type.StartsWith("GT", StringComparison.Ordinal)) return null;

        var fields = text[(comma + 1)..].Split(',');
        if (fields.Length < 3 || !IsImei(fields[1])) return null;
        return new AtTrackMessage(prefix, type, fields);
    }

    // The fixes in a report. Queclink models lay their reports out a little
    // differently (Wi-Fi and cell details, extra fields per model), but every
    // fix is accuracy, speed, heading, altitude, then longitude, latitude and
    // the fix's UTC time, so that run of fields is what's looked for.
    public static List<TrackerFix> Fixes(AtTrackMessage message)
    {
        var fixes = new List<TrackerFix>();
        var v = message.Fields;
        for (var i = 4; i + 2 < v.Length; i++)
        {
            if (!TryDegrees(v[i], 180, out var lon) || !TryDegrees(v[i + 1], 90, out var lat)) continue;
            if (!TryTime(v[i + 2], out var time)) continue;
            if (lon == 0 && lat == 0) continue;
            fixes.Add(new TrackerFix(lon, lat, time, TryNumber(v[i - 3]), TryNumber(v[i - 4])));
            i += 2;
        }
        return fixes;
    }

    // Battery percentage, which reports carry just before their send time
    public static int? BatteryPercent(AtTrackMessage message)
    {
        var v = message.Fields;
        if (!message.IsReport || v.Length < 4 || !TryTime(v[^2], out _)) return null;
        return int.TryParse(v[^3], NumberStyles.None, CultureInfo.InvariantCulture, out var pct) && pct is >= 0 and <= 100
            ? pct
            : null;
    }

    // The heartbeat reply; without it the tracker assumes the server's gone
    public static string HeartbeatReply(AtTrackMessage heartbeat) =>
        $"+SACK:GTHBD,{heartbeat.ProtocolVersion},{heartbeat.CountNumber}$";

    // Acknowledges a report, so the tracker can drop it from its buffer
    public static string ReportReply(AtTrackMessage report) => $"+SACK:{report.CountNumber}$";

    public static string RenderCommand(string template, string password, string serial) =>
        template.Replace("{password}", password).Replace("{serial}", serial);

    // 15 digits whose last is the Luhn check digit of the rest
    public static bool IsImei(string? imei)
    {
        if (imei is not { Length: 15 } || !imei.All(char.IsAsciiDigit)) return false;
        var sum = 0;
        for (var i = 0; i < 14; i++)
        {
            var d = imei[i] - '0';
            if (i % 2 == 1) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return (10 - sum % 10) % 10 == imei[14] - '0';
    }

    // Coordinates always have a decimal point, which tells them apart from
    // the whole-number fields around them
    private static bool TryDegrees(string s, double max, out double value)
    {
        value = 0;
        return s.Contains('.')
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && Math.Abs(value) <= max;
    }

    private static bool TryTime(string s, out DateTime time) =>
        DateTime.TryParseExact(s, TimeFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out time);

    private static double? TryNumber(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
}
