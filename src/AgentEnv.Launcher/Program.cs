using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Forms;

namespace AgentEnv.Launcher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                string exePath = Assembly.GetExecutingAssembly().Location;
                string origin = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory;
                if (IsNetworkPath(origin))
                {
                    MessageBox.Show(
                        "请先把 EXE 放到本地项目，再在界面输入共享路径。不能直接在网络盘上部署。",
                        "AgentEnv", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 1;
                }

                string cacheDir = Path.Combine(origin, "workspace", ".net-cache");
                Directory.CreateDirectory(cacheDir);

                string payloadPath = Path.Combine(cacheDir, "agentenv-gui-" + BuildInfo.PayloadTag + ".exe");
                EnsurePayload(payloadPath, cacheDir);

                ProcessStartInfo psi = new ProcessStartInfo(payloadPath);
                psi.UseShellExecute = false;
                psi.WorkingDirectory = origin;
                psi.Arguments = JoinArguments(args);
                psi.EnvironmentVariables["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = cacheDir;
                psi.EnvironmentVariables["AGENTENV_ORIGIN_DIR"] = origin;

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        ShowError("无法启动 AgentEnv 界面进程。");
                        return 1;
                    }
                    proc.WaitForExit();
                    return proc.ExitCode;
                }
            }
            catch (Exception ex)
            {
                ShowError("启动 AgentEnv 失败：" + ex.Message);
                return 1;
            }
        }

        private static void EnsurePayload(string payloadPath, string cacheDir)
        {
            if (File.Exists(payloadPath))
            {
                FileInfo info = new FileInfo(payloadPath);
                if (info.Length == BuildInfo.PayloadSize) return;
            }

            string tempPath = Path.Combine(cacheDir, ".extract-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (Stream src = Assembly.GetExecutingAssembly().GetManifestResourceStream("AgentEnv.GuiPayload.exe"))
                {
                    if (src == null) throw new FileNotFoundException("找不到内置界面程序。");
                    using (FileStream dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(dst);
                    }
                }
                try
                {
                    if (File.Exists(payloadPath)) File.Delete(payloadPath);
                    File.Move(tempPath, payloadPath);
                }
                catch (IOException)
                {
                    if (!File.Exists(payloadPath) || new FileInfo(payloadPath).Length != BuildInfo.PayloadSize)
                        throw;
                }
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }

            // Best-effort cleanup of older cached GUI binaries.
            try
            {
                string currentName = Path.GetFileName(payloadPath);
                foreach (string file in Directory.GetFiles(cacheDir, "agentenv-gui-*.exe"))
                {
                    if (!string.Equals(Path.GetFileName(file), currentName, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }
            }
            catch { }
        }

        private static bool IsNetworkPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            try
            {
                string root = Path.GetPathRoot(path);
                if (!string.IsNullOrEmpty(root))
                    return new DriveInfo(root).DriveType == DriveType.Network;
            }
            catch { }
            return false;
        }

        private static string JoinArguments(string[] args)
        {
            if (args == null || args.Length == 0) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string arg = args[i] ?? "";
                if (arg.Length == 0 || arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) >= 0)
                {
                    sb.Append('"');
                    int backslashes = 0;
                    for (int j = 0; j < arg.Length; j++)
                    {
                        char c = arg[j];
                        if (c == '\\')
                        {
                            backslashes++;
                        }
                        else if (c == '"')
                        {
                            sb.Append('\\', backslashes * 2 + 1);
                            sb.Append('"');
                            backslashes = 0;
                        }
                        else
                        {
                            if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                            sb.Append(c);
                        }
                    }
                    if (backslashes > 0) sb.Append('\\', backslashes * 2);
                    sb.Append('"');
                }
                else
                {
                    sb.Append(arg);
                }
            }
            return sb.ToString();
        }

        private static void ShowError(string message)
        {
            try
            {
                MessageBox.Show(message, "AgentEnv", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch { }
        }
    }
}
