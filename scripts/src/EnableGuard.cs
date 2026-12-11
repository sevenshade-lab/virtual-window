// 宿主主窗口被别人禁用（EnableWindow(false)）、事后没人解开：整个虚拟窗口点不动 ——
// 鼠标进不了任何一格、点不了工具条，焦点原来在的那格却还能打字。
//
// 2026-12-11 真机撞上一次：03:11:43 之后再没有一次点进格子（WM_PARENTNOTIFY），03:12 前后出过一个
// 「Windows 安全中心」凭据框（CredentialUIBroker），之后对话框没了、宿主还是 IsWindowEnabled=false。
// 宿主自己的代码从不禁用主窗口，是别的进程干的；那会儿没留记录，查不出是谁（不是通行密钥：WebAuthN 日志里没有 GetAssertion）。
// 当时手动 EnableWindow(true) 立刻就好了。
//
// 被禁用时上面压着对话框是正常的模态：宿主自己的（ShowDialog / MessageBox / 选文件夹），
// 或者挂在宿主名下的别家窗口 —— 格子里的应用弹系统对话框时把格子窗口当父窗口，系统会把拥有者算到它的顶层（宿主）上。
// 这时等它关。禁用着、上面又什么都没压着满 QuietMs，就自己解开，并把当时前台、压过的窗口都记进日志，下次能查到是谁。
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

internal sealed class EnableGuard
{
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr h, bool enable);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder buf, ref int size);
    const uint GW_OWNER = 4;

    // 模态框刚关、调用方还没来得及解开的那一下不算；2 秒够任何正常的「关框 → 解开」走完
    public const long QuietMs = 2000;

    long _disabledAt = -1;   // 这一轮从什么时候开始禁用的（-1 = 没禁用）
    long _blockerAt = -1;    // 最后一次看到上面压着对话框
    readonly HashSet<IntPtr> _seen = new HashSet<IntPtr>();

    // 纯判断，方便测：该不该现在解开
    public bool Observe(bool enabled, bool blocked, long now)
    {
        if (enabled) { _disabledAt = -1; _blockerAt = -1; return false; }
        if (_disabledAt < 0) _disabledAt = now;
        if (blocked) { _blockerAt = now; return false; }
        long quietFrom = Math.Max(_disabledAt, _blockerAt);
        return now - quietFrom >= QuietMs;
    }

    // 心跳里一拍。回要写进日志的话（没事回 null）。只在界面线程调（要看 Application.OpenForms）。
    public string Tick(IntPtr host, uint ownPid, long now)
    {
        if (host == IntPtr.Zero) return null;
        bool enabled = IsWindowEnabled(host);
        string log = null;
        List<IntPtr> blockers = null;
        if (enabled) _seen.Clear();
        else
        {
            blockers = Blockers(host, ownPid);
            foreach (IntPtr b in blockers)
                if (_seen.Add(b)) log = Join(log, "压在上面的：" + Describe(b));
        }
        long since = _disabledAt < 0 ? now : _disabledAt;
        if (Observe(enabled, blockers != null && blockers.Count > 0, now))
        {
            EnableWindow(host, true);
            log = Join(log, "禁用了 " + ((now - since) / 1000.0).ToString("0.0") + " 秒、上面没压着对话框，自己解开（前台 "
                + Describe(Native.GetForegroundWindow()) + "）");
        }
        return log;
    }

    // 压在宿主上面、算正当模态的窗口
    public static List<IntPtr> Blockers(IntPtr host, uint ownPid)
    {
        var list = new List<IntPtr>();
        // 宿主自己的 WinForms 模态框
        foreach (Form f in Application.OpenForms)
            if (f.Modal && f.Visible && f.IsHandleCreated && f.Handle != host) list.Add(f.Handle);
        Native.EnumWindows(delegate(IntPtr h, IntPtr lp)
        {
            if (h == host || list.Contains(h) || !Native.IsWindowVisible(h)) return true;
            uint pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (pid == ownPid)
            {
                // 宿主自己的系统对话框：MessageBox、选文件、选文件夹都是 #32770。
                // 自己进程里别的窗口（签字小卡、提示、动画浮层）不算 —— 外面把宿主禁用了它们照样开着。
                if (ClassOf(h) == "#32770") list.Add(h);
            }
            else if (GetWindow(h, GW_OWNER) == host) list.Add(h);   // 别家挂在宿主名下的窗口
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string Describe(IntPtr h)
    {
        if (h == IntPtr.Zero) return "无";
        uint pid;
        Native.GetWindowThreadProcessId(h, out pid);
        var title = new StringBuilder(256);
        Native.GetWindowText(h, title, 256);
        string t = title.ToString();
        if (t.Length > 40) t = t.Substring(0, 40) + "…";
        return h.ToString("X") + " " + ProcName(pid) + "(" + pid + ") " + ClassOf(h) + " '" + t + "'";
    }

    static string ClassOf(IntPtr h)
    {
        var sb = new StringBuilder(128);
        Native.GetClassName(h, sb, 128);
        return sb.ToString();
    }

    // 不走 Process.GetProcessById：它在 STA 上等待时会派发消息（见卡片红叉那条坑）
    static string ProcName(uint pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return "?";
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            if (!QueryFullProcessImageNameW(h, 0, sb, ref n)) return "?";
            string path = sb.ToString(0, n);
            int slash = path.LastIndexOf('\\');
            return slash >= 0 ? path.Substring(slash + 1) : path;
        }
        finally { CloseHandle(h); }
    }

    static string Join(string a, string b) { return a == null ? b : a + "；" + b; }
}
