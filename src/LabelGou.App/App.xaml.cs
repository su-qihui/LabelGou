using System.Windows;
using System.Windows.Threading;
using LabelGou.App.Printing;
using LabelGou.App.Services;

namespace LabelGou.App;

/// <summary>应用程序入口。</summary>
public partial class App : Application
{
    /// <summary>
    /// 启动时装好三层异常兜底并把过程写进日志：
    /// 打印店机器上窗口一闪而过、操作员描述不清问题，日志是唯一取证手段；
    /// 同时避免未处理异常直接弹系统错误框把程序带走。
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        System.Threading.Thread.CurrentThread.CurrentUICulture =
            new System.Globalization.CultureInfo("zh-CN");

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        AppLog.Info($"LabelGou 启动，版本 {GetType().Assembly.GetName().Version}，日志目录 {AppLog.DirectoryPath}");

        // 第 110 棒：多开（用户 2026-12-19「学 CDR，每次最多同时打开 3 个」）。
        // 先抢实例位再碰任何共享资源——第四个窗口不该在开机时去改打印机默认或清别人的缓存。
        if (!InstanceGuard.TryClaim(out var refusal))
        {
            AppLog.Info("第 4 个窗口被拒：" + refusal);
            MessageBox.Show(refusal ?? $"LabelGou 最多同时开 {InstanceGuard.MaxInstances} 个窗口，现在开满了。",
                "LabelGou", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }
        AppLog.Info(InstanceGuard.Slot > 0
            ? $"已占用第 {InstanceGuard.Slot} 个实例位（上限 {InstanceGuard.MaxInstances} 个）"
            : "实例位不可用：本次不启用「最多 3 个」的限制");
        var otherInstance = InstanceGuard.AnyOtherRunning();

        // 第 84 棒：上次要是被强杀/断电，OnExit 根本没跑，这台打印机的默认还留在被改过的状态——先补还，再告诉他。
        // 第 110 棒补一条多开边界：别的窗口还开着时这笔账可能属于它正在用的设置，这次启动不许动。
        string? leftover = null;
        if (otherInstance)
        {
            AppLog.Info("已有别的 LabelGou 实例在跑：本次启动不补还打印机默认（那笔账可能属于那边正在用的设置）");
        }
        else
        {
            leftover = PrinterDefaultsGuard.RecoverLeftoversAtStartup();
        }

        base.OnStartup(e);

        // 第 94 棒钉死：起来永远先开简洁版（用户 2026-09-21 第二次点这条，"记住上次在哪版"那格记性已删——主入口不摇摆）。
        // 主窗始终先造好（壳窗与它共享同一份 MainViewModel，「回专业版」就是把它现形），
        // 没上屏的窗不许当 MessageBox 的 owner（§五-113 那族），所以遗留提示递 null owner。
        var main = new MainWindow();
        MainWindow = main;
        main.OpenAtStartup();
        if (leftover is not null)
        {
            Dispatcher.BeginInvoke(new Action(() => MessageBox.Show(null, leftover, "LabelGou",
                MessageBoxButton.OK, MessageBoxImage.Information)), DispatcherPriority.ApplicationIdle);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 第 110 棒：多开时共享资源只让"最后一个退出的窗口"收尾——
        // 别的实例可能正打着（改打印机默认会换掉它后半批的设置），也可能正读着导入缓存。
        if (InstanceGuard.AnyOtherRunning())
        {
            AppLog.Info("还有其他 LabelGou 实例在跑：本次退出不动打印机默认、不清导入缓存（最后一个退出的实例负责）");
        }
        else
        {
            // ⑤ 步那三格与「打印首选项…」改的是这台打印机在本机的用户默认（别的软件也吃它），用完得还回去
            var failed = PrinterDefaultsGuard.RestoreAllOnExit();
            if (failed is not null) AppLog.Info(failed);
            // 导入时暂存的那份表副本也在这儿清掉（第 90 棒②）：它只为"这一次正在做的表"存在。
            // 换文件时已经清过一轮，这一句管的是"关掉软件"那一头；忘了清也不出事，下次启动导入会顶掉它。
            LabelGou.Core.Data.ImportCache.Clear();
        }
        AppLog.Info($"退出，代码 {e.ApplicationExitCode}");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("UI 线程未处理异常", e.Exception);
        MessageBox.Show(
            "程序遇到一个问题，已经记进日志。\n\n" + e.Exception.Message +
            "\n\n日志位置：" + AppLog.DirectoryPath,
            "LabelGou",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        // 标记已处理：不弹系统错误框、不闪退，让用户能继续把手头这批标签印完
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
        => AppLog.Error("后台线程未处理异常", e.ExceptionObject as Exception);

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("任务异常未被观察", e.Exception);
        e.SetObserved();
    }
}
