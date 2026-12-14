using System.IO;
using LabelGou.App.ViewModels;
using LabelGou.Core.Templates;
using Xunit;

namespace LabelGou.App.Tests;

/// <summary>
/// 「插入字段」下拉里接上当前表的列（2026-12-14，用户：「模板编辑里添加自动映射A列B列C列等，
/// 这样人跟直观的能映射对应列，而不是连接字符串出现问题不知道怎么调整数值」）。
/// <para>能力本来就在（手输 <c>{{col:B}}</c> 早就能取那一列），缺的是下拉里没有、得人去记那个写法。</para>
/// </summary>
public class TemplateEditorColumnOptionsTests
{
    private static void OnSta(Action work)
        => LabelGou.App.Export.StaWorker
            .RunAsync<bool>((_, _) => { work(); return true; }, null, CancellationToken.None)
            .GetAwaiter().GetResult();

    private static void WithEditor(Action<TemplateEditorViewModel> body)
    {
        var folder = Path.Combine(Path.GetTempPath(), "labelgou-colopts-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            OnSta(() => body(new TemplateEditorViewModel(new LabelTemplate
            {
                Id = "user.colopts",
                Name = "列号下拉",
                WidthMm = 140,
                HeightMm = 100,
                PaddingMm = 5,
            }, new TemplateStore(folder))));
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
                // 临时目录清不掉不影响结论
            }
        }
    }

    [Fact]
    public void 没接表头时下拉里没有列那一组()
        => WithEditor(vm => Assert.DoesNotContain(vm.FieldOptions, o => o.IsColumn));

    [Fact]
    public void 接上表头之后下拉里多出按列号的那一组()
        => WithEditor(vm =>
        {
            vm.SetColumnHeaders(new[] { "SHOP  DESCRIPTIONS", "ITEM NO", "CTN", "一开四" });

            var columns = vm.FieldOptions.Where(o => o.IsColumn).ToList();
            Assert.Equal(4, columns.Count);
            Assert.Equal("col:A", columns[0].Token);
            Assert.Contains("A 列", columns[0].Display);
            Assert.Contains("ITEM NO", columns[1].Display);
            Assert.Equal("col:D", columns[3].Token);
            Assert.Contains("一开四", columns[3].Display);

            // 标准字段与内置计算量那一组一个字不许少
            Assert.Contains(vm.FieldOptions, o => o.Token == "ItemNo");
            Assert.Contains(vm.FieldOptions, o => o.Token == "NoXofY");
        });

    [Fact]
    public void 表头就叫B时那一列改用表头原样_一个键不许两个意思()
        => WithEditor(vm =>
        {
            vm.SetColumnHeaders(new[] { "B", "件数" });

            var columns = vm.FieldOptions.Where(o => o.IsColumn).ToList();
            Assert.Equal("col:A", columns[0].Token);        // 第一列的列号是 A，没被谁占
            Assert.Equal("col:件数", columns[1].Token);      // 第二列的列号 B 被第一列的表头占了 → 改用表头原样
        });

    [Fact]
    public void 换一张表_旧的那一组要被清掉()
        => WithEditor(vm =>
        {
            vm.SetColumnHeaders(new[] { "货号", "件数" });
            Assert.Equal(2, vm.FieldOptions.Count(o => o.IsColumn));

            vm.SetColumnHeaders(new[] { "A", "B", "C" });
            var columns = vm.FieldOptions.Where(o => o.IsColumn).ToList();
            Assert.Equal(3, columns.Count);
            Assert.DoesNotContain(columns, o => o.Display.Contains("货号"));
        });
}
