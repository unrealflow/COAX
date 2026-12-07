namespace Coax.Acp;

/// <summary>
/// 会话流「真实末尾」的几何判定：末行底边进入视口底部即算到底。
/// 末行高于视口时顶边必然在视口上方，不能作为条件；只看底边，
/// 读者滚到展开结果末尾后才能恢复跟随时态。
/// </summary>
public static class TranscriptEndContract
{
    /// <summary>
    /// <paramref name="lastBottom"/> 是末行容器底边在视口坐标系的 y，
    /// <paramref name="viewport"/> 是视口高度。上界 1px 吸收逐帧像素误差；
    /// 底边不大于 0 视为布局未落定（新尾行刚入列），不判末尾。
    /// </summary>
    public static bool IsAtEnd(double lastBottom, double viewport) =>
        lastBottom > 0 && lastBottom <= viewport + 1;
}
