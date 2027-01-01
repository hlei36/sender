using Microsoft.Win32;

namespace SenderExe;

/// <summary>注册右键「sender」菜单与开机自启（仅当前用户，无需管理员权限）。</summary>
public static class ShellIntegration
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string AppName = "SenderExe";

    public static void RegisterShellMenu(string exePath)
    {
        try
        {
            foreach (string scope in new[] { @"Software\Classes\*\shell\Sender", @"Software\Classes\Folder\shell\Sender" })
            {
                using var verb = Registry.CurrentUser.CreateSubKey(scope);
                if (verb == null) continue;
                verb.SetValue("", "sender");
                verb.SetValue("Icon", $"\"{exePath}\",0");
                // Player = 一次启动进程并接收全部选中文件的路径参数（最多 100 个）
                verb.SetValue("MultiSelectModel", "Player");
                using var cmd = verb.CreateSubKey("command");
                cmd?.SetValue("", $"\"{exePath}\" --share \"%1\"");
            }
        }
        catch (Exception ex) { AppLog.Info("注册右键菜单失败: " + ex.Message); }
    }

    public static void UnregisterShellMenu()
    {
        try
        {
            foreach (string scope in new[] { @"Software\Classes\*\shell\Sender", @"Software\Classes\Folder\shell\Sender" })
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(scope, false); } catch { }
            }
        }
        catch { }
    }

    public static void SetAutoStart(bool enable, string exePath)
    {
        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (run == null) return;
            if (enable) run.SetValue(AppName, $"\"{exePath}\"");
            else run.DeleteValue(AppName, false);
        }
        catch (Exception ex) { AppLog.Info("设置开机自启失败: " + ex.Message); }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            return run?.GetValue(AppName) != null;
        }
        catch { return false; }
    }
}
