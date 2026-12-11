// 主窗口被别人禁用后没人解开 → 整个虚拟窗口点不动。来龙去脉和判法见 EnableGuard.cs（2026-12-11）。
using System;

internal sealed partial class HostForm
{
    readonly EnableGuard _enableGuard = new EnableGuard();

    // 心跳每拍（700ms）一次；没禁用时只是一次 IsWindowEnabled
    void GuardHostEnabled()
    {
        if (!IsHandleCreated) return;
        string log = _enableGuard.Tick(Handle, (uint)Environment.ProcessId, Environment.TickCount64);
        if (log != null) Log.W("enable-guard: " + log);
    }

    // WM_ENABLE：谁在什么时候把宿主禁用 / 解开（宿主自己弹模态框时也会来一对）
    void OnHostEnableMessage(bool enabled)
    {
        Log.W("enable-guard: 宿主被" + (enabled ? "解开" : "禁用") + "，前台 "
            + EnableGuard.Describe(Native.GetForegroundWindow()));
    }
}
