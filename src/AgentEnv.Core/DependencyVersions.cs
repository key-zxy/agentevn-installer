using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AgentEnv;

internal static class DependencyVersions
{
    internal static bool CanReuse(CapabilityDependency dependency)
    {
        if (dependency.Action != "install-if-missing" || dependency.CurrentVersion is not { } current) return false;
        if (dependency.Version is not { } requirement) return true;
        if (requirement.StartsWith(">=", StringComparison.Ordinal))
            return Version.TryParse(current, out var actual) && Version.TryParse(requirement[2..].Trim(), out var minimum) &&
                actual >= minimum;
        return string.Equals(current, requirement, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool NeedsInstall(CapabilityDependency dependency, bool includesNodeChange) =>
        dependency.Action is "install" or "install-if-missing" &&
        (!CanReuse(dependency) || dependency.Detector == "npm" && includesNodeChange);

    internal static string? Read(string root, CapabilityDependency dep)
    {
        // Read metadata only. Preview never runs an executable or a script from a manifest.
        string? Try(Func<string?> read)
        {
            try { return read(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException or ArgumentException or System.Security.SecurityException) { return null; }
        }
        static JsonObject? ReadObject(string path) =>
            File.Exists(path) && new FileInfo(path).Length <= 8_000_000
                ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        static string? VersionText(string? s) =>
            s is { Length: <= 80 } && Regex.IsMatch(s, @"^\d+(\.\d+){0,3}([-+][\w.]+)?$") ? s : null;
        static string? StringValue(JsonNode? value) =>
            value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        static string? PackageVersion(string path)
        {
            return VersionText(StringValue(ReadObject(path)?["version"]));
        }

        if (dep.InstalledVersionFile is { } relative)
            return Try(() =>
            {
                string? pointedDirectory = null;
                if (dep.InstalledPathPointer is { } pointer)
                {
                    var pointerFile = PortableEngine.Safe(root, pointer);
                    if (!File.Exists(pointerFile) || new FileInfo(pointerFile).Length > 128) return null;
                    var slot = File.ReadAllText(pointerFile).Trim();
                    if (!Regex.IsMatch(slot, @"\A[a-zA-Z0-9_-]{1,80}\z") || !pointer.Contains('/')) return null;
                    pointedDirectory = pointer[..(pointer.LastIndexOf('/') + 1)] + slot;
                }
                if (dep.Detector == "python-metadata" && pointedDirectory != null)
                {
                    var parent = PortableEngine.Safe(root, pointedDirectory);
                    if (!Directory.Exists(parent)) return null;
                    var entries = Directory.EnumerateDirectories(parent, relative + "-*.dist-info").Take(2).ToArray();
                    if (entries.Length != 1) return null;
                    var metadata = PortableEngine.Safe(root, pointedDirectory + "/" + Path.GetFileName(entries[0]) + "/METADATA");
                    if (!File.Exists(metadata) || new FileInfo(metadata).Length > 128_000) return null;
                    var line = File.ReadLines(metadata).TakeWhile(l => l.Length > 0)
                        .FirstOrDefault(l => l.StartsWith("Version: ", StringComparison.Ordinal));
                    return VersionText(line?[9..].Trim());
                }
                var relativePath = pointedDirectory == null ? relative : pointedDirectory + "/" + relative;
                var path = PortableEngine.Safe(root, relativePath);
                if (dep.Detector == "npm-lock")
                {
                    var locked = ReadObject(path);
                    if (locked?["packages"] is not JsonObject packages || packages[""] is not JsonObject package ||
                        package["dependencies"] is not JsonObject || !relativePath.Contains('/')) return null;
                    var folder = relativePath[..(relativePath.LastIndexOf('/') + 1)];
                    var version = PackageVersion(PortableEngine.Safe(root, folder + "package.json"));
                    if (version == null || version != VersionText(StringValue(package["version"]))) return null;
                    foreach (var lockedItem in packages)
                    {
                        if (lockedItem.Key == "") continue;
                        if (lockedItem.Value is not JsonObject item) return null;
                        if (item["dev"]?.ToJsonString() == "true" || item["optional"]?.ToJsonString() == "true") continue;
                        if (!Regex.IsMatch(lockedItem.Key, @"\A(?:node_modules/(?:@[\w.-]+/)?[\w.-]+)(?:/node_modules/(?:@[\w.-]+/)?[\w.-]+)*\z")) return null;
                        var lockedVersion = VersionText(StringValue(item["version"]));
                        if (lockedVersion == null || PackageVersion(PortableEngine.Safe(root, folder + lockedItem.Key + "/package.json")) != lockedVersion)
                            return null;
                    }
                    return version;
                }
                if (dep.RegistrationFile is { } registration && dep.RegistrationKey is { } key)
                {
                    var manifest = PortableEngine.Safe(root, registration);
                    if (ReadObject(manifest)?["dependencies"] is not JsonObject entries) return null;
                    var expected = "file:" + Path.GetRelativePath(Path.GetDirectoryName(manifest)!, Path.GetDirectoryName(path)!).Replace('\\', '/');
                    if (!string.Equals(StringValue(entries[key]), expected, StringComparison.Ordinal)) return null;
                }
                return PackageVersion(path);
            });

        if (!OperatingSystem.IsWindows() || dep.Detector is not ("node" or "npm" or "python")) return null;
        var user = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var exe = dep.Detector == "python" ? "python.exe" : "node.exe";
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(s => s.Trim().Trim('"')).Where(Path.IsPathFullyQualified).ToList();
        if (dep.Detector == "python")
        {
            candidates.Add(Path.Combine(user, "Programs", "Python", "Python313"));
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var core = hive.OpenSubKey(@"SOFTWARE\Python\PythonCore");
                    if (core == null) continue;
                    foreach (var version in core.GetSubKeyNames().OrderByDescending(s => s, StringComparer.OrdinalIgnoreCase))
                    {
                        using var install = core.OpenSubKey(version + @"\InstallPath");
                        if (install?.GetValue(null) is string absolute && Path.IsPathFullyQualified(absolute)) candidates.Add(absolute);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        else
        {
            candidates.Add(Path.Combine(user, "Programs", "nodejs", "v22.20.0"));
            candidates.Add(Path.Combine(programFiles, "nodejs"));
        }
        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) || !Path.IsPathFullyQualified(dir) ||
                dir.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            var found = Try(() =>
            {
                var executable = Path.Combine(dir, exe);
                if (!File.Exists(executable)) return null;
                if (dep.Detector == "node" && !File.Exists(Path.Combine(dir, "npm.cmd"))) return null;
                if (dep.Detector == "python")
                {
                    // Confirm pip is present before treating a Python distribution as reusable.
                    var lib = Path.Combine(dir, "Lib", "site-packages", "pip", "__init__.py");
                    var parentLib = Path.Combine(dir, "..", "Lib", "site-packages", "pip", "__init__.py");
                    if (!File.Exists(lib) && !File.Exists(parentLib)) return null;
                }
                if (dep.Detector == "npm") return PackageVersion(Path.Combine(dir, "node_modules", "npm", "package.json"));
                var info = FileVersionInfo.GetVersionInfo(executable);
                var txt = info.ProductVersion ?? "";
                if (dep.Detector == "python" && (!txt.StartsWith("3.", StringComparison.Ordinal) ||
                    info.ProductName?.Contains("Python", StringComparison.OrdinalIgnoreCase) != true)) return null;
                var m = Regex.Match(txt, @"\d+\.\d+\.\d+");
                return m.Success ? m.Value : null;
            });
            if (found != null) return found;
        }
        return null;
    }
}
