using System.Threading;

namespace LabelGou.App.Services;

/// <summary>
/// 同时最多开 3 个 LabelGou（用户 2026-12-19：「学 CDR 的多开，每次最多同时打开 3 个」）。
/// <para>
/// 做法是命名互斥体当"停车位"：1~3 号各一个名字，启动时抢到哪个就停哪个；
/// 进程被强杀/断电时系统会把它手里的互斥体收回去，车位自然空出来——不需要谁去擦残留文件。
/// </para>
/// <para>
/// 用 <c>Local\</c>（本登录会话）而不是 <c>Global\</c>：店里就是同一个人开着几个窗口，
/// 没有跨用户/跨会话的需求，而 <c>Global\</c> 在普通账户上可能因权限建不出来。
/// </para>
/// <para>
/// 第三个及以后要开的实例拿不到车位，由 <see cref="TryClaim"/> 给一句人话并退出。
/// 单独成类（<see cref="InstanceSlots"/>）是为了让判据能用独立前缀跑，不去碰真实车位。
/// </para>
/// </summary>
public static class InstanceGuard
{
    /// <summary>用户点名的上限。</summary>
    public const int MaxInstances = 3;

    private static readonly InstanceSlots Slots = new(@"Local\LabelGou.Instance.", MaxInstances);

    /// <summary>本进程占到的车位号（1 起）；没占到（或未启用限制）是 -1。</summary>
    public static int Slot => Slots.Slot;

    /// <summary>启动时抢一个车位。返回 false 时 <paramref name="refusal"/> 是给用户看的那句话。</summary>
    public static bool TryClaim(out string? refusal) => Slots.TryClaim(out refusal);

    /// <summary>此刻还有没有别的 LabelGou 窗口在跑（本进程之外）。退出清共享资源前问这一句。</summary>
    public static bool AnyOtherRunning() => Slots.AnyOtherRunning();
}

/// <summary>一组实例车位。可选择名字前缀，单测拿 GUID 前缀就不会和真实实例打架。</summary>
public sealed class InstanceSlots : IDisposable
{
    private readonly List<Mutex> _held = new();
    private readonly string _prefix;
    private readonly int _max;

    public InstanceSlots(string prefix, int max)
    {
        _prefix = prefix;
        _max = Math.Max(1, max);
    }

    /// <summary>占到车位号（1 起）；-1 表示没占（未启用限制时也是 -1）。</summary>
    public int Slot { get; private set; } = -1;

    private string NameOf(int slot) => _prefix + slot;

    /// <summary>
    /// 从 1 号开始试抢，抢到就持有到进程结束（不释放，释放等于把车位让出去）。
    /// <para>
    /// 三个都占着 → 拒绝，并给一句人话。<strong>三个都查不了</strong>（权限/命名对象异常）→ 放行并记日志：
    /// 上限是防手滑的，不该因为环境问题让软件打不开。
    /// </para>
    /// </summary>
    public bool TryClaim(out string? refusal)
    {
        var broken = 0;
        for (var slot = 1; slot <= _max; slot++)
        {
            try
            {
                var mutex = new Mutex(initiallyOwned: true, NameOf(slot), out var createdNew);
                if (createdNew)
                {
                    _held.Add(mutex);
                    Slot = slot;
                    refusal = null;
                    return true;
                }
                mutex.Dispose();       // 已有实例占着这一位，看下一位
            }
            catch (Exception ex)
            {
                broken++;
                AppLog.Warning($"实例位 {slot} 检查失败：{ex.GetType().Name} {ex.Message}");
            }
        }

        if (broken == _max)
        {
            AppLog.Warning("三个实例位都检查不了（权限或命名对象问题）：本次不启用「最多 3 个」的限制");
            refusal = null;
            return true;
        }

        refusal = $"LabelGou 最多同时开 {_max} 个窗口，现在 {_max} 个都已经开着。\n"
                  + "把其中一个用完关掉，再开新的即可。";
        return false;
    }

    /// <summary>
    /// 还有没有别的进程坐在别的车位上。
    /// <para>
    /// 判据是"名字存在"而不是"尝试拿一下"：我们从不释放已占的车位，所以名字还在 = 那个进程还活着。
    /// 进程死后系统收走互斥体，名字随之消失，这里返回 false。
    /// </para>
    /// </summary>
    public bool AnyOtherRunning()
    {
        for (var slot = 1; slot <= _max; slot++)
        {
            if (slot == Slot) continue;
            try
            {
                using var mutex = Mutex.OpenExisting(NameOf(slot));
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // 这一位空着
            }
            catch (UnauthorizedAccessException)
            {
                return true;   // 有人占着但打不开，仍然算"有别的窗口"
            }
            catch (Exception ex)
            {
                AppLog.Warning($"实例位 {slot} 状态查询失败：{ex.GetType().Name} {ex.Message}");
            }
        }
        return false;
    }

    public void Dispose()
    {
        foreach (var mutex in _held)
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { /* 已不在本线程手上（例如测试里跨线程释放过），无所谓 */ }
            mutex.Dispose();
        }
        _held.Clear();
        Slot = -1;
    }
}
