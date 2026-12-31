using System.Globalization;
using System.Text.RegularExpressions;

namespace FlashView.Organizer;

/// <summary>
/// Extracts capture timestamps from common camera, smartphone, messenger, and screenshot filenames
/// when EXIF metadata is missing (e.g., KakaoTalk, WhatsApp, LINE, Android/iOS screenshots).
/// </summary>
public static partial class FilenameDateParser
{
    // Matches YYYYMMDD[_- ]HHMMSS[mmm] (e.g. IMG_20250312_143022, KakaoTalk_20250312_143022123, PXL_20250312_143022)
    [GeneratedRegex(@"(?<!\d)(20[0-3]\d|199\d)[-_.]?(0[1-9]|1[0-2])[-_.]?(0[1-9]|[12]\d|3[01])[\s_T\-\.]?([01]\d|2[0-3])[-_.]?([0-5]\d)[-_.]?([0-5]\d)(?:\d{1,3})?(?!\d)", RegexOptions.Compiled)]
    private static partial Regex FullDateTimeRegex();

    // Matches date only: YYYY-MM-DD or YYYYMMDD (e.g. Screenshot_2025-03-12, 20250312_photo)
    [GeneratedRegex(@"(?<!\d)(20[0-3]\d|199\d)[-_.]?(0[1-9]|1[0-2])[-_.]?(0[1-9]|[12]\d|3[01])(?!\d)", RegexOptions.Compiled)]
    private static partial Regex DateOnlyRegex();

    // Matches 13-digit Unix epoch ms (e.g. KakaoTalk_1710221422123.jpg or LINE_1710221422000.jpg)
    [GeneratedRegex(@"(?<!\d)(1[3-9]\d{11})(?!\d)", RegexOptions.Compiled)]
    private static partial Regex UnixMsRegex();

    public static DateTime? TryParseDateFromFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        string stem = Path.GetFileNameWithoutExtension(fileName);

        var mFull = FullDateTimeRegex().Match(stem);
        if (mFull.Success)
        {
            if (TryBuildDate(
                mFull.Groups[1].Value, mFull.Groups[2].Value, mFull.Groups[3].Value,
                mFull.Groups[4].Value, mFull.Groups[5].Value, mFull.Groups[6].Value,
                out var dt))
            {
                return dt;
            }
        }

        var mDate = DateOnlyRegex().Match(stem);
        if (mDate.Success)
        {
            if (TryBuildDate(
                mDate.Groups[1].Value, mDate.Groups[2].Value, mDate.Groups[3].Value,
                "12", "00", "00",
                out var dt))
            {
                return dt;
            }
        }

        var mUnix = UnixMsRegex().Match(stem);
        if (mUnix.Success && long.TryParse(mUnix.Groups[1].Value, CultureInfo.InvariantCulture, out long epochMs))
        {
            try
            {
                var dt = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).LocalDateTime;
                if (dt.Year >= 2000 && dt.Year <= 2035)
                    return dt;
            }
            catch
            {
                // Ignore out-of-range timestamps
            }
        }

        return null;
    }

    private static bool TryBuildDate(string y, string mo, string d, string h, string mi, string s, out DateTime result)
    {
        result = default;
        if (!int.TryParse(y, out int yr) || !int.TryParse(mo, out int mon) || !int.TryParse(d, out int day) ||
            !int.TryParse(h, out int hr) || !int.TryParse(mi, out int min) || !int.TryParse(s, out int sec))
            return false;

        if (yr < 1995 || yr > 2035)
            return false;

        try
        {
            result = new DateTime(yr, mon, day, hr, min, sec, DateTimeKind.Local);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
