using System.Diagnostics;
using System.IO;
using System.Security;

namespace CoreFan.Services;

public static class StartupTaskService
{
    private const string TaskName = "CoreFanAutoStart";

    public static bool IsEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.WaitForExit(3000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Success, string Message) SetEnabled(bool enable, bool startMinimized)
    {
        try
        {
            if (!enable)
            {
                var delPsi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Delete /TN \"{TaskName}\" /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var delProc = Process.Start(delPsi);
                if (delProc is null) return (false, "无法启动 schtasks.exe");
                delProc.WaitForExit(4000);
                return (true, "已关闭开机自启");
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return (false, "无法获取程序路径");

            var args = startMinimized ? "--minimized" : "";
            var escapedExe = SecurityElement.Escape(exePath);
            var escapedArgs = SecurityElement.Escape(args);
            var workDir = SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? "");

            // Use XML task definition so AC/battery & execution time limit don't kill the app!
            var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>CoreFan Hardware Monitor and Fan Controller</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>false</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedExe}</Command>
      {(string.IsNullOrEmpty(escapedArgs) ? "" : $"<Arguments>{escapedArgs}</Arguments>")}
      <WorkingDirectory>{workDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

            var tmpXml = Path.Combine(Path.GetTempPath(), "CoreFanAutoStartTask.xml");
            File.WriteAllText(tmpXml, xml, System.Text.Encoding.Unicode);

            var createPsi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"{TaskName}\" /XML \"{tmpXml}\" /F",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(createPsi);
            if (proc is null) return (false, "无法启动 schtasks.exe");
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit(5000);
            try { File.Delete(tmpXml); } catch { }

            if (proc.ExitCode == 0)
                return (true, "已开启开机静默自启（免 UAC 弹窗）");

            return (false, string.IsNullOrWhiteSpace(err) ? "注册开机自启失败（需要管理员权限）" : err.Trim());
        }
        catch (Exception ex)
        {
            return (false, $"操作失败：{ex.Message}");
        }
    }
}
