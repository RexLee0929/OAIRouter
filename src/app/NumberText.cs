using System.Globalization;

namespace OAIRouter;

/// <summary>界面数值显示：千位分隔法。解析时容忍逗号与空格，方便用户粘贴带分隔符的数。</summary>
public static class NumberText
{
    private static readonly NumberFormatInfo Inv = CultureInfo.InvariantCulture.NumberFormat;

    /// <summary>字符串数字 → 千位分隔（272000 → 272,000）；非数字原样返回。</summary>
    public static string Group(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return "";
        return TryParseCount(text, out var value) ? value.ToString("N0", Inv) : text;
    }

    /// <summary>单价显示：千位分隔，最多 4 位小数并去掉多余的 0（1500 → 1,500，2.50 → 2.5）。</summary>
    public static string Price(double value) => value.ToString("#,0.####", Inv);

    /// <summary>整数显示：千位分隔（32768 → 32,768）。</summary>
    public static string Count(int value) => value.ToString("N0", Inv);

    /// <summary>解析整数（允许逗号、空格与小数点后为 0 的写法），用于挡位 / 上下文限制等输入框。</summary>
    public static bool TryParseCount(string? text, out long value)
    {
        value = 0;
        var cleaned = (text ?? "").Replace(",", "").Replace("，", "").Replace(" ", "").Trim();
        if (cleaned.Length == 0) return false;
        return long.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
