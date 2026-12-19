using System.Threading;
using LabelGou.App.Services;

namespace LabelGou.App.Printing;

/// <summary>
/// 跨窗口的"一次只许一个窗口送纸"闸（用户 2026-12-19：「程序 1 已经在打印了，程序 2 不能同时打印，
/// 会弹出提示」）。
/// <para>
/// 拿的是命名互斥体，谁在 <see cref="PrintService.Print"/> 里抢到谁才准往打印机送页；
/// 抢的是线程所有权，所以进入与释放在同一个线程（打印本来就在一根 STA 工作线程上跑完）。
/// 进程被强杀时系统会收回互斥体，不会留下永远锁死的打印闸。
/// </para>
/// <para>
/// <strong>拿不到锁只拦"送纸"，不拦别的</strong>：另一个窗口正在拼版、导 PDF、改模板都不受影响——
/// 用户要的就是"这边打印，那边继续做下一下货"。
/// </para>
/// </summary>
public static class PrintBusyLock
{
    public const string Name = @"Local\LabelGou.PrintBusy";

    /// <summary>被别的窗口占着时给用户看的那句话（预检与送打中兜底共用一份，别写成两句）。</summary>
    public const string BlockedMessage =
        "另一个 LabelGou 窗口正在输送打印——同一时间只允许一个窗口往打印机送纸。\n"
        + "等那边送完再打；这边可以先继续做模板、导文件。";

    /// <summary>现在是不是别的窗口正在送纸。UI 线程上按打印时先问这一句，能当场把话说清楚。</summary>
    public static bool IsBusyElsewhere() => IsBusyElsewhere(Name);

    /// <summary>占住送打闸。false = 别的窗口正占着；true 时 <paramref name="held"/> 需要在同一线程上 Exit。</summary>
    public static bool TryEnter(out Mutex? held) => TryEnter(Name, out held);

    /// <summary>放开送打闸（与 <see cref="TryEnter"/> 同一线程调用）。</summary>
    public static void Exit(Mutex? held)
    {
        if (held is null) return;
        try { held.ReleaseMutex(); }
        catch (ApplicationException) { /* 已经不在本线程手上：收尾不许因为锁再抛一次 */ }
        finally { held.Dispose(); }
    }

    internal static bool IsBusyElsewhere(string name)
    {
        try
        {
            using var probe = new Mutex(false, name);
            var got = false;
            try { got = probe.WaitOne(0); }
            catch (AbandonedMutexException) { got = true; }   // 上次的送纸进程死了：锁已无主，当作空闲

            if (!got) return true;

            try { probe.ReleaseMutex(); }
            catch (ApplicationException) { }
            return false;
        }
        catch (Exception ex)
        {
            // 锁本身出问题（权限/命名对象）时不许把打印堵死：当作没人打印，照常送。
            AppLog.Warning($"送打互斥锁探测失败（本次按无人打印处理）：{ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    internal static bool TryEnter(string name, out Mutex? held)
    {
        held = null;
        try
        {
            var mutex = new Mutex(false, name);
            var got = false;
            try { got = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { got = true; }

            if (!got)
            {
                mutex.Dispose();
                return false;
            }
            held = mutex;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warning($"送打互斥锁拿不起来（本次不加锁照打）：{ex.GetType().Name} {ex.Message}");
            return true;   // fail-open：锁坏了顶多回到多开前的样子，不能让人打不出货
        }
    }
}