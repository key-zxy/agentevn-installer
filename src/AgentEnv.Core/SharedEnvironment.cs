using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentEnv;

/// <summary>Read a trusted Windows share once; never deploy into it or reference it at runtime.</summary>
internal sealed class SharedEnvironment : IDisposable
{
    internal string DisplayPath { get; }
    internal string Snapshot { get; }
    private const long MaxBytes = 256L * 1024 * 1024;
    private const int MaxEntries = 20_000;

    private SharedEnvironment(string displayPath)
    {
        DisplayPath = displayPath;
        Snapshot = Directory.CreateTempSubdirectory("agentenv-env-").FullName;
    }

    internal static bool IsNetworkPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ||
        new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network;

    internal static string NormalizePath(string input)
    {
        input = input.Trim();
        var parts = input.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var unc = input.StartsWith(@"\\", StringComparison.Ordinal);
        if (!Path.IsPathFullyQualified(input) || input.IndexOfAny(new[] { '/', '<', '>', '"', '|', '?', '*' }) >= 0 ||
            parts.Any(p => p is "." or ".." || p.EndsWith('.') || p.EndsWith(' ')) ||
            (unc && (parts.Length < 2 || !Regex.IsMatch(parts[0], @"^[\w.-]+$") || parts[1].Contains(':'))))
            throw new InvalidDataException(@"请输入 Windows 共享路径（\\服务器\共享\目录）或已映射的盘符路径。");

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        var driveRoot = Path.GetPathRoot(path)!;
        if (path[driveRoot.Length..].Contains(':')) throw new InvalidDataException("共享路径不能包含数据流或设备路径。");
        return path;
    }

    internal static SharedEnvironment Read(string input, IntPtr owner = default)
    {
        var path = NormalizePath(input);
        try { return ReadFolder(path); }
        catch (Exception ex) when (owner != IntPtr.Zero && path.StartsWith(@"\\", StringComparison.Ordinal) &&
            (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xffff) is 5 or 65 or 86 or 1244 or 1326 or 1909)))
        {
            ConnectWithWindows(path, owner);
            return ReadFolder(path);
        }
    }

    private static void ConnectWithWindows(string path, IntPtr owner)
    {
        const int ResourceTypeDisk = 1;
        const int ConnectTemporary = 0x4, ConnectInteractive = 0x8, ConnectPrompt = 0x10;
        var resource = new NetworkResource { Type = ResourceTypeDisk, RemoteName = Path.GetPathRoot(path)!.TrimEnd('\\') };
        var code = WNetAddConnection3W(owner, ref resource, null, null, ConnectTemporary | ConnectInteractive | ConnectPrompt);
        switch (code)
        {
            case 0: return;
            case 1223: throw new OperationCanceledException("已取消 Windows 网盘登录。");
            case 1219: throw new IOException("Windows 已用另一个账号连接同一台服务器。请在资源管理器核对现有连接；部署器不会主动断开它。");
            default: throw new IOException($"Windows 无法登录共享（{code}）：{new Win32Exception(code).Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NetworkResource
    {
        internal int Scope, Type, DisplayType, Usage;
        internal string? LocalName, RemoteName, Comment, Provider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WNetAddConnection3W(IntPtr owner, ref NetworkResource resource, string? password, string? username, int flags);

    private static SharedEnvironment ReadFolder(string path)
    {
        CheckDirectory(path);
        var direct = File.Exists(Path.Combine(path, "env-common", "env.json"));
        var nestedPath = Path.Combine(path, "agentenv");
        var nested = File.Exists(Path.Combine(nestedPath, "env-common", "env.json"));
        if (direct && nested) throw new InvalidDataException("共享目录里有两套环境包，请输入具体的环境目录。");
        if (!direct && !nested) throw new InvalidDataException("没有找到 env-common/env.json，请填写包含 env-* 的上一级目录。");

        var source = direct ? path : nestedPath;
        CheckDirectory(source);
        var staged = new SharedEnvironment(path);
        try
        {
            long bytes = 0;
            int entries = 0;
            foreach (var layer in Directory.EnumerateDirectories(source, "env-*"))
            {
                Count();
                var name = Path.GetFileName(layer);
                if (!Regex.IsMatch(name, @"^env-[a-z0-9][a-z0-9_-]{0,63}$")) continue;
                CheckDirectory(layer);
                if (!File.Exists(Path.Combine(layer, "env.json"))) continue;
                Copy(layer, Path.Combine(staged.Snapshot, name), 0);
            }
            if (PortableEngine.Discover(staged.Snapshot).Length == 0)
                throw new InvalidDataException("共享目录没有有效的岗位 env.json。");
            return staged;

            void Count()
            {
                if (++entries > MaxEntries) throw new InvalidDataException("共享环境包文件过多（最多 2 万项）。");
            }

            void Copy(string from, string into, int depth)
            {
                if (depth > 32) throw new InvalidDataException("共享环境包目录层级过深。");
                Directory.CreateDirectory(into);
                foreach (var item in Directory.EnumerateFileSystemEntries(from))
                {
                    Count();
                    var name = Path.GetFileName(item);
                    if (ShouldSkip(name)) continue;
                    if (name.EndsWith('.') || name.EndsWith(' ') || name.Contains(':'))
                        throw new InvalidDataException($"共享环境包包含不受支持的名称：{name}");
                    var attr = File.GetAttributes(item);
                    if (attr.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException($"共享环境包不能包含链接或联接：{name}");
                    var target = Path.Combine(into, name);
                    if (attr.HasFlag(FileAttributes.Directory)) Copy(item, target, depth + 1);
                    else
                    {
                        using var inputFile = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.Read);
                        bytes = checked(bytes + inputFile.Length);
                        if (bytes > MaxBytes) throw new InvalidDataException("共享环境包超过 256 MiB；请把依赖和运行时移出发布目录。");
                        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        inputFile.CopyTo(output);
                    }
                }
            }
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    private static void CheckDirectory(string path)
    {
        var attr = File.GetAttributes(path);
        if (!attr.HasFlag(FileAttributes.Directory) || attr.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("环境来源必须是普通目录，不能是符号链接或目录联接。");
    }

    private static bool ShouldSkip(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is ".svn" or ".git" or "__pycache__" or ".npmrc" or ".credentials" or ".deployment-state" or
            "runtime" or "node_modules" or ".venv" or "bin" or "obj" or ".vs" or ".env" ||
            lower.StartsWith(".env.", StringComparison.Ordinal) || lower.EndsWith(".pem", StringComparison.Ordinal) ||
            lower.EndsWith(".pfx", StringComparison.Ordinal) || lower.EndsWith(".key", StringComparison.Ordinal);
    }

    public void Dispose()
    {
        var full = Path.GetFullPath(Snapshot);
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(full), parent, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(full).StartsWith("agentenv-env-", StringComparison.Ordinal)) return;
        try { Directory.Delete(full, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}