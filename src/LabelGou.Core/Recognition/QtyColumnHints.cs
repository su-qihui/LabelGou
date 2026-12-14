using System.Globalization;
using System.Text.RegularExpressions;
using LabelGou.Core.Data;
using LabelGou.Core.Marks;

namespace LabelGou.Core.Recognition;

/// <summary>
/// 「这一行打几张纸」那一列的<strong>确定性</strong>认法（2026-12-14，用户实测索冉那张表定的）。
/// <para><strong>为什么要软件自己认</strong>：他表里最后一列的列头写着「一开四」、整列都是 1，
/// 那才是张数列；可给模型的规则写的是「每箱装几个 vs 这票共几箱」，于是它只会去问「CTN 是件数吗」。
/// 列头写了什么、整列是不是正整数，这两件都是<strong>算得出来</strong>的——算得出来的东西就该是铁证，
/// 不该等概率模型猜（与 <see cref="TableHealthCheck"/> 那条「程序先做、AI 在后」同一口径）。</para>
/// <para><strong>认到了也只是补一条问题</strong>，不是直接改他的张数：数错张数就是印错货，
/// 这一列该不该当张数得他点头（他原话：「问没关系，但 AI 问的时候要问对是哪一列」）。</para>
/// </summary>
public static class QtyColumnHints
{
    /// <summary>
    /// 列头里出现这些词，这一列多半是「怎么开纸 / 这一行打几张」。
    /// <para>顺序无关（都是 <c>Contains</c>）。刻意不含「件数」「箱数」「CTN」——
    /// 那些是箱数口径，正是用户这次被问错的那一类。</para>
    /// </summary>
    private static readonly string[] HeaderWords =
    {
        "张数", "一开四", "一开八", "一开二", "开四", "开八", "开纸",
    };

    /// <summary>列头写的是纸的尺寸（<c>40*30</c> / <c>28×20</c>）——用户说的「40*30 等列头表示张数」也算。</summary>
    private static readonly Regex SizeLikeHeader = new(
        @"\d{1,3}\s*[*×xX]\s*\d{1,3}", RegexOptions.Compiled);

    /// <summary>
    /// 找这张表里最像张数列的那一列（0 起下标）；认不到返回 null。
    /// <para>两条一起成立才算：<strong>①</strong> 列头写着怎么开纸（词表）或写着纸的尺寸；
    /// <strong>②</strong> 这一列<strong>整列都是正整数</strong>（张数只能是 1、2、5 这种数）。</para>
    /// <para>第 ② 条是护栏：表头以上那种「一开四」列里写的往往是一句指令（「张数等于件数」），
    /// 拿它当张数列去问就是白问一场。</para>
    /// </summary>
    public static int? FindCandidate(IReadOnlyList<ColumnPortrait>? columns)
    {
        if (columns is null || columns.Count == 0) return null;

        foreach (var column in columns)
        {
            var header = ColumnLabel.SingleLine(column.Header ?? string.Empty).Trim();
            if (header.Length == 0) continue;
            if (!LooksLikeSheetCountHeader(header)) continue;
            if (column.Samples.Count == 0) continue;               // 一格都没填的列别拿去问
            if (!column.Samples.All(IsPositiveInteger)) continue;  // 混了文字就不是张数
            return column.Index;
        }
        return null;
    }

    private static bool LooksLikeSheetCountHeader(string header)
        => HeaderWords.Any(w => header.Contains(w, StringComparison.Ordinal)) || SizeLikeHeader.IsMatch(header);

    private static bool IsPositiveInteger(string? text)
        => int.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
           && n >= 1;
}
