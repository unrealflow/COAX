namespace Coax.Desktop.ViewModels;

/// <summary>
/// D4：隐藏面板冻结契约。非活动工作区的面板保留状态与绑定，但暂停后台刷新
/// （git 扫描 / 服务事件），只累积脏标记；解冻时补一次投影。
/// 会话流不实现本接口：后台会话仍要收流。
/// </summary>
public interface IPaneFreezable
{
    /// <summary>冻结时后台刷新只置脏；解冻时若有脏标记补一次。</summary>
    bool IsFrozen { get; set; }

    /// <summary>
    /// PF1: drop background resources (watchers, heavy collections) so an inactive workspace
    /// can rebuild the panel on next access. Default no-op for cheap panels.
    /// </summary>
    void ReleaseResources()
    {
    }
}
