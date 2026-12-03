// ============================================================================
// ctyunkeep v3.0 统一入口
// ----------------------------------------------------------------------------
// 一个 exe 同时具备：
//   * KeepAliveTray  —— 托盘、手动前台登录（滑块）、每日积分、本地 F15 保活
//   * ClickKeepAlive —— MAIN/DISPLAY/INPUTS 三通道 + 假鼠标协议级保活
// 启动顺序：先起 Click 后台监控线程（非阻塞），再进入托盘消息循环。
// 首次运行没有 token 也没关系：手动登录写出 keepalive_token_*.txt 后，
// 监控线程 15 秒内自动发现并为该账号建立三通道。
// 编译：/target:winexe /main:UnifiedMain，C# 5 语法，Windows 自带 csc。
// ============================================================================

using System;
using System.IO;

internal static class UnifiedMain
{
    [STAThread]
    private static void Main(string[] args)
    {
        // 1) Click 后台监控（不阻塞）
        try
        {
            ClickKeepAlive.StartClick(args);
        }
        catch (Exception ex)
        {
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                File.AppendAllText(Path.Combine(dir, "heartbeat.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                    + " click start failed: " + ex.Message + "\r\n");
            }
            catch (Exception) { }
        }

        // 2) 托盘消息循环（阻塞，直到用户点「退出保活」）
        KeepAliveTray.StartTray();

        // 3) 正常退出时收尾（OnExit 里也会调用，这里幂等兜底）
        try { ClickKeepAlive.StopClick(); }
        catch (Exception) { }
    }
}
