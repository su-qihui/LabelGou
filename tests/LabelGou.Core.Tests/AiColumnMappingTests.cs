using LabelGou.Core.Marks;
using LabelGou.Core.Recognition;
using Xunit;

namespace LabelGou.Core.Tests;

/// <summary>
/// 2026-12-14 用户实测后定的三条口径（他当天打印索冉那张表踩出来的）。
/// <para><strong>① 张数列要问对</strong>：他表里最后一列的列头写着「一开四」、整列都是 1，
/// 那才是「这一行打几张纸」。软件原先只会跟着模型去问「CTN 是件数吗」——
/// 因为给模型的规则写的是「每箱装几个 vs 这票共几箱」，口径全落在箱数上。</para>
/// <para><strong>② AI 不许把某一列绑到会跳的号上</strong>：他 12-14 那份模板里 CTN 那行写的是
/// <c>{{CartonNo}}</c>（件号 = 编号引擎的流水号），而 CTN 列其实已经正确绑到「总件数」了——
/// 数据绑对了、版式写错了，印出来第一张 1、第二张 2。会跳的号本身有它的用处（件号行），
/// 所以不是禁掉，而是「这一行的字面写着表里某一列时，就该取那一列」。</para>
/// <para><strong>③ AI 可以直接写列号</strong>：<c>{{col:D}}</c> 要能对回真表头（第 99 棒禁过，
/// 这次用户明确要放开）；表头占先那条老规矩不许因此丢掉。</para>
/// </summary>
public class AiColumnMappingTests
{
    private static readonly IReadOnlyList<string> Specs = new[] { "一页一枚（纸面跟标签走）" };

    /// <summary>索冉 12.14 那张表的列画像：CTN 在第 4 列（D），「一开四」在第 9 列（I）。</summary>
    private static readonly IReadOnlyList<ColumnPortrait> SuoranColumns = new[]
    {
        new ColumnPortrait(0, "SHOP  DESCRIPTIONS", "SHOP DESCRIPTIONS", null, null, new[] { "B502-4" }, 17),
        new ColumnPortrait(1, "ITEM NO", "ITEM NO", "ItemNo", "货号/款号", new[] { "Q767-432" }, 17),
        new ColumnPortrait(2, "QTYS", "QTYS", "Quantity", "每箱数量", new[] { "48" }, 17),
        new ColumnPortrait(3, "CTN", "CTN", "CartonTotal", "总件数", new[] { "1" }, 17),
        new ColumnPortrait(4, "G. W", "G. W", "GrossWeight", "毛重", new[] { "16.37" }, 17),
        new ColumnPortrait(8, "一开四", "一开四", null, null, new[] { "1" }, 17),
    };

    // ───────────────────────── 提示词：字面照抄 ─────────────────────────

    [Fact]
    public void 排版提示词里钉死了字面照抄_单位不许丢()
    {
        // 2026-12-14 实测：参照里写着「G. W: 16.37KG」，AI 排出来成了「G. W : {{col:G. W}}」——单位没了。
        var read = AiSheetProposal.Parse("""{"facts": []}""", SuoranColumns, 18, AiProposalStage.Read, Specs);
        var text = AiSheetProposalPrompt.BuildLayout("（画像）", Specs, 18, read, "140 × 100 mm", 0);

        Assert.Contains("字面照抄", text);
        Assert.Contains("单位", text);
    }

    // ───────────────────────── ① 张数列 ─────────────────────────

    [Fact]
    public void 列头写着怎么开纸且整列是正整数_软件自己补问它是不是张数列()
    {
        var p = AiSheetProposal.Parse("""{"facts": ["第4列是箱数"]}""", SuoranColumns, 18, AiProposalStage.Read, Specs);

        var q = Assert.Single(p.Questions, x => x.Action == AiSheetQuestion.ActionQtyColumn);
        Assert.Contains("一开四", q.Text);
        Assert.Equal("一开四", q.Value);
    }

    [Fact]
    public void 模型问的是别的列_软件照样补问张数列那一列()
    {
        const string text = """
            {"questions": [ { "text": "出几张纸是按 D 列（这票共几箱）数吗", "no": "不是这列", "yes": "是",
                              "action": "qty-column", "value": "D" } ]}
            """;

        var p = AiSheetProposal.Parse(text, SuoranColumns, 18, AiProposalStage.Read, Specs);

        var qty = p.Questions.Where(x => x.Action == AiSheetQuestion.ActionQtyColumn).ToList();
        Assert.Equal(2, qty.Count);
        Assert.Contains(qty, x => x.Value == "一开四");
    }

    [Fact]
    public void 模型已经问了那一列_软件不重复问()
    {
        const string text = """
            {"questions": [ { "text": "I 列（一开四）是这一行打几张纸吗", "no": "不是", "yes": "是",
                              "action": "qty-column", "value": "一开四" } ]}
            """;

        var p = AiSheetProposal.Parse(text, SuoranColumns, 18, AiProposalStage.Read, Specs);

        Assert.Single(p.Questions, x => x.Value == "一开四");
    }

    [Fact]
    public void 答是之后张数列换成那一列_哪怕模型先报了别的列()
    {
        const string text = """
            {"qtyColumn": "CTN",
             "questions": [ { "text": "I 列（一开四）是这一行打几张纸吗", "no": "不是", "yes": "是",
                              "action": "qty-column", "value": "一开四" } ]}
            """;
        var p = AiSheetProposal.Parse(text, SuoranColumns, 18, AiProposalStage.Read, Specs);
        Assert.Equal("CTN", p.Readout.QtyColumn);          // 模型先报的那一列，答之前还在

        var q = p.Questions.Single(x => x.Action == AiSheetQuestion.ActionQtyColumn && x.Value == "一开四");
        var answered = p.WithAnswer(q, true, SuoranColumns);

        Assert.Equal("一开四", answered.Readout.QtyColumn);
        Assert.Equal(8, answered.Readout.QtyColumnIndex);
    }

    [Fact]
    public void 答不是只否掉这一条问的那一列_另一条认下的不许被清掉()
    {
        const string text = """
            {"qtyColumn": "CTN",
             "questions": [ { "text": "I 列（一开四）是这一行打几张纸吗", "no": "不是", "yes": "是",
                              "action": "qty-column", "value": "一开四" } ]}
            """;
        var p = AiSheetProposal.Parse(text, SuoranColumns, 18, AiProposalStage.Read, Specs);
        var q = p.Questions.Single(x => x.Value == "一开四");

        var answered = p.WithAnswer(q, false, SuoranColumns);

        Assert.Equal("CTN", answered.Readout.QtyColumn);     // 模型先认下的那一列没被牵连
        Assert.Contains(answered.Notes, n => n.Contains("不是张数列"));
    }

    [Fact]
    public void 列头写着怎么开纸但那一列不是正整数_不补问()
    {
        // 表头以上那种「一开四」列里写的是一句指令（张数等于件数），不是数——不能拿它当张数列去问。
        var cols = new[]
        {
            new ColumnPortrait(0, "货号", "货号", null, null, new[] { "olu830-35" }, 4),
            new ColumnPortrait(1, "一开四", "一开四", null, null, new[] { "张数等于件数" }, 1),
        };

        var p = AiSheetProposal.Parse("""{"facts": []}""", cols, 5, AiProposalStage.Read, Specs);

        Assert.DoesNotContain(p.Questions, x => x.Action == AiSheetQuestion.ActionQtyColumn);
    }

    [Fact]
    public void 普通列不会因为整列都是正整数就被当成张数列()
    {
        var cols = new[]
        {
            new ColumnPortrait(0, "货号", "货号", null, null, new[] { "olu830-35" }, 4),
            new ColumnPortrait(1, "件数", "件数", null, null, new[] { "5" }, 4),
        };

        var p = AiSheetProposal.Parse("""{"facts": []}""", cols, 5, AiProposalStage.Read, Specs);

        Assert.DoesNotContain(p.Questions, x => x.Action == AiSheetQuestion.ActionQtyColumn);
    }

    // ───────────────────────── ② 会跳的号不许印某一列的值 ─────────────────────────

    [Fact]
    public void 排版把某一列写成会跳的件号_改成取那一列并留痕()
    {
        const string text = """{"rows": [ { "content": "CTN :  {{CartonNo}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.True(proposal.HasSpec, string.Join("；", proposal.Errors));
        Assert.Equal("CTN :  {{col:D}}", Assert.Single(proposal.Spec!.Rows).Content);
        Assert.Contains(proposal.Notes, n => n.Contains("CartonNo") && n.Contains("CTN"));
    }

    [Fact]
    public void 展开时会被改写成整批总数的总件数_同样改成取那一列()
    {
        const string text = """{"rows": [ { "content": "CTN : {{CartonTotal}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.Equal("CTN : {{col:D}}", Assert.Single(proposal.Spec!.Rows).Content);
    }

    [Fact]
    public void 真的是件号那一行_不许被改成取列()
    {
        const string text = """{"rows": [ { "content": "No. {{NoXofY}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.Equal("No. {{NoXofY}}", Assert.Single(proposal.Spec!.Rows).Content);
    }

    [Fact]
    public void 那一行同时点着两列_不猜_只留痕()
    {
        // 字面里既有 CTN 又有 G. W：猜错一列就是印错货，宁可原样留着让人核。
        const string text = """{"rows": [ { "content": "CTN / G. W : {{CartonNo}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.Equal("CTN / G. W : {{CartonNo}}", Assert.Single(proposal.Spec!.Rows).Content);
        Assert.Contains(proposal.Notes, n => n.Contains("CartonNo"));
    }

    [Fact]
    public void 没给列画像时_一个字都不动()
    {
        const string text = """{"rows": [ { "content": "CTN : {{CartonNo}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text);

        Assert.Equal("CTN : {{CartonNo}}", Assert.Single(proposal.Spec!.Rows).Content);
    }

    [Fact]
    public void AI把普通列绑成件号_拒掉并留痕()
    {
        const string text = """{"mappings": [ { "column": "CTN", "field": "CartonNo" } ]}""";

        var p = AiSheetProposal.Parse(text, SuoranColumns, 18, AiProposalStage.Read, Specs);

        Assert.DoesNotContain(p.Mappings, m => m.Field == MarkFieldKey.CartonNo);
        Assert.Contains(p.Notes, n => n.Contains("件号"));
    }

    [Fact]
    public void 表头真写着件号的那一列_允许绑件号()
    {
        var cols = new[] { new ColumnPortrait(0, "件号", "件号", null, null, new[] { "3" }, 4) };
        const string text = """{"mappings": [ { "column": "件号", "field": "CartonNo" } ]}""";

        var p = AiSheetProposal.Parse(text, cols, 5, AiProposalStage.Read, Specs);

        Assert.Contains(p.Mappings, m => m.Field == MarkFieldKey.CartonNo);
    }

    // ───────────────────────── ③ 一律按列号写 ─────────────────────────

    [Fact]
    public void AI写列号_原样留着不折腾()
    {
        const string text = """{"rows": [ { "content": "CTN : {{col:D}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.Equal("CTN : {{col:D}}", Assert.Single(proposal.Spec!.Rows).Content);
        Assert.DoesNotContain(proposal.Notes, n => n.Contains("已按列号写成"));
    }

    [Fact]
    public void AI写表头_折成列号并留痕()
    {
        // 用户 2026-12-14 钉死：「写死 {{col:D}} 列号方式并且丢弃这种」——
        // 表头那串字要一字不差地抄（带换行、双空格、冒号），抄错这一行整行就没了。
        const string text = """{"rows": [ { "content": "CTN : {{col:CTN}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.Equal("CTN : {{col:D}}", Assert.Single(proposal.Spec!.Rows).Content);
        Assert.Contains(proposal.Notes, n => n.Contains("D 列") && n.Contains("CTN"));
    }

    [Fact]
    public void AI写了表里没有的列号_剥掉并留痕()
    {
        const string text = """{"rows": [ { "content": "X : {{col:Z}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, SuoranColumns);

        Assert.Equal("X :", Assert.Single(proposal.Spec!.Rows).Content);
        Assert.Contains(proposal.Notes, n => n.Contains("Z"));
    }

    [Fact]
    public void 表头就叫B时_认的是那一列_再按它的列号写()
    {
        // 第 99 棒钉的「表头占先」：真有一列表头就叫 B 时，写 {{col:B}} 指的是那一列（第 1 列）。
        var cols = new[]
        {
            new ColumnPortrait(0, "B", "B", null, null, new[] { "表头那列的值" }, 1),
            new ColumnPortrait(1, "件数", "件数", null, null, new[] { "5" }, 1),
        };
        const string text = """{"rows": [ { "content": "V : {{col:B}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, cols);

        Assert.Equal("V : {{col:A}}", Assert.Single(proposal.Spec!.Rows).Content);   // 那一列的列号是 A
    }

    [Fact]
    public void 列号被另一列的表头占了_这一列只能按表头原样写()
    {
        // 第一列表头就叫 B，第二列的列号也是 B —— 一个键不许有两个意思，第二列只能退回表头原样。
        var cols = new[]
        {
            new ColumnPortrait(0, "B", "B", null, null, new[] { "表头那列的值" }, 1),
            new ColumnPortrait(1, "件数", "件数", null, null, new[] { "5" }, 1),
        };
        const string text = """{"rows": [ { "content": "V : {{col:件数}}" } ]}""";

        var proposal = RowLayoutJsonParser.Parse(text, cols);

        Assert.Equal("V : {{col:件数}}", Assert.Single(proposal.Spec!.Rows).Content);
    }
}
