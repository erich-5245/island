using System.Text;
using System.Text.RegularExpressions;

namespace Island.Modules.Reminder;

/// <summary>
/// 把一句話拆成「什麼時候」和「提醒什麼」:
/// - 多久以後:「20 分鐘後 拿衣服」「1 小時半後 出門」「半小時後 關火」「拿衣服 十分鐘後」「90 秒後 泡麵」
/// - 幾點:「15:30 開會」「下午3點半 開會」「晚上八點 倒垃圾」「明天 9:00 繳費」「後天早上7點 晨跑」
/// 沒寫日期的時間如果已經過了,就是明天那個時間。看不懂回傳 null。
/// </summary>
public static class ReminderParser
{
    public sealed record Result(DateTime Due, string Title);

    private const string Num = @"(?:\d+|[零一二兩三四五六七八九十]+)";

    private static readonly Regex Relative = new(
        $@"(?:(?<h>{Num})\s*個?\s*(?:小時|鐘頭|hours?|hrs?|h(?![a-z]))\s*(?<half>半)?\s*(?:(?<hm>{Num})\s*(?:分鐘|分|minutes?|mins?|m(?![a-z])))?" +
        $@"|(?<halfhour>半\s*個?\s*(?:小時|鐘頭))" +
        $@"|(?<m>{Num})\s*(?:分鐘|分|minutes?|mins?|m(?![a-z]))" +
        $@"|(?<s>{Num})\s*(?:秒鐘|秒|seconds?|secs?|s(?![a-z])))" +
        @"\s*(?:之後|以後|後|later)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Absolute = new(
        @"(?<day>今天|今晚|明天|明早|明晚|後天)?\s*(?<period>凌晨|清晨|早上|上午|中午|下午|傍晚|晚上)?\s*" +
        $@"(?<hh>{Num})\s*(?:(?::|：)\s*(?<mm>\d{{1,2}})|(?:點|時)\s*(?:(?<half>半)|(?<mm>{Num})\s*分?)?)",
        RegexOptions.CultureInvariant);

    private static readonly string[] LeadingFillers = ["提醒我", "提醒", "記得", "叫我", "要", "去"];

    public static Result? Parse(string? input, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var text = Normalize(input);

        // 先試「多久以後」,再試「幾點」:兩種都有時(很少)以先出現的為準
        var rel = Relative.Match(text);
        var abs = Absolute.Match(text);
        if (rel.Success && (!abs.Success || rel.Index <= abs.Index) && RelativeSpan(rel) is { } span && span > TimeSpan.Zero)
            return new Result(now + span, Title(text, rel));
        if (abs.Success && AbsoluteTime(abs, now) is { } due)
            return new Result(due, Title(text, abs));
        if (rel.Success && RelativeSpan(rel) is { } span2 && span2 > TimeSpan.Zero)
            return new Result(now + span2, Title(text, rel));
        return null;
    }

    private static TimeSpan? RelativeSpan(Match m)
    {
        if (m.Groups["halfhour"].Success) return TimeSpan.FromMinutes(30);
        if (m.Groups["h"].Success)
        {
            if (Number(m.Groups["h"].Value) is not { } h) return null;
            var span = TimeSpan.FromHours(h);
            if (m.Groups["half"].Success) span += TimeSpan.FromMinutes(30);
            if (m.Groups["hm"].Success && Number(m.Groups["hm"].Value) is { } hm) span += TimeSpan.FromMinutes(hm);
            return span;
        }
        if (m.Groups["m"].Success) return Number(m.Groups["m"].Value) is { } min ? TimeSpan.FromMinutes(min) : null;
        if (m.Groups["s"].Success) return Number(m.Groups["s"].Value) is { } sec ? TimeSpan.FromSeconds(sec) : null;
        return null;
    }

    private static DateTime? AbsoluteTime(Match m, DateTime now)
    {
        if (Number(m.Groups["hh"].Value) is not { } hour || hour > 24) return null;
        int minute = 0;
        if (m.Groups["half"].Success) minute = 30;
        else if (m.Groups["mm"].Success)
        {
            if (Number(m.Groups["mm"].Value) is not { } mm || mm > 59) return null;
            minute = mm;
        }

        var day = m.Groups["day"].Value;
        var period = m.Groups["period"].Value;
        if (day is "今晚" or "明晚" && period.Length == 0) period = "晚上";
        if (day is "明早" && period.Length == 0) period = "早上";

        if (period is "下午" or "傍晚" or "晚上" && hour < 12) hour += 12;
        else if (period is "中午" && hour < 11) hour += 12;          // 中午 1 點 = 13:00;中午 12 點 = 12:00
        else if (period is "凌晨" or "清晨" or "早上" or "上午" && hour == 12) hour = 0;
        if (hour == 24) hour = 0;

        var date = now.Date;
        bool explicitDay = day.Length > 0;
        if (day is "明天" or "明早" or "明晚") date = date.AddDays(1);
        else if (day is "後天") date = date.AddDays(2);

        var due = date.AddHours(hour).AddMinutes(minute);
        if (due <= now)
        {
            if (explicitDay) return null;   // 「今天 8 點」已經過了:不要偷偷變成明天
            // 沒寫上下午的「3 點」:先試今天下午,再試明天(「9:00」這種寫法當成 24 小時制,不猜)
            if (period.Length == 0 && hour < 12 && !m.Value.Contains(':') && due.AddHours(12) > now) due = due.AddHours(12);
            else due = due.AddDays(1);
        }
        return due;
    }

    private static string Title(string text, Match m)
    {
        var rest = (text[..m.Index] + " " + text[(m.Index + m.Length)..]).Trim();
        rest = rest.Trim(' ', ',', '，', '、', ':', '：', '.', '。', '-');
        foreach (var filler in LeadingFillers)
            if (rest.StartsWith(filler)) { rest = rest[filler.Length..].TrimStart(' ', ',', '，', '、'); break; }
        rest = Regex.Replace(rest, @"\s{2,}", " ").Trim();
        return rest.Length == 0 ? "提醒" : rest;
    }

    /// <summary>全形數字、冒號、空白轉半形。</summary>
    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Trim())
        {
            if (c is >= '０' and <= '９') sb.Append((char)('0' + (c - '０')));
            else if (c == '：') sb.Append(':');
            else if (c == '　') sb.Append(' ');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>「20」「二十」「兩」「十五」「三十五」→ 數字(0~99)。</summary>
    public static int? Number(string s)
    {
        if (int.TryParse(s, out var n)) return n;
        if (s.Length == 0) return null;
        static int? Digit(char c) => c switch
        {
            '零' => 0, '一' => 1, '二' or '兩' => 2, '三' => 3, '四' => 4,
            '五' => 5, '六' => 6, '七' => 7, '八' => 8, '九' => 9, _ => null,
        };
        int ten = s.IndexOf('十');
        if (ten < 0) return s.Length == 1 ? Digit(s[0]) : null;
        int tens = ten == 0 ? 1 : (ten == 1 && Digit(s[0]) is { } t ? t : -1);
        if (tens < 0) return null;
        var after = s[(ten + 1)..];
        int ones = after.Length == 0 ? 0 : after.Length == 1 && Digit(after[0]) is { } o ? o : -1;
        return ones < 0 ? null : tens * 10 + ones;
    }
}
