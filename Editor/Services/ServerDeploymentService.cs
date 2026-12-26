using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using MCPForUnity.Editor.Helpers;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Deploys and synchronizes the bundled Python MCP server (Server~) into a
    /// machine-wide shared runtime directory (e.g. %LOCALAPPDATA%/SoraUnityMCP/Server),
    /// or optionally into a project-local directory when explicitly configured.
    ///
    /// Thread-safe: main-thread-only Unity APIs (PackageInfo, Application.dataPath)
    /// are warmed up on [InitializeOnLoad] so background auto-start tasks never throw.
    /// </summary>
    [InitializeOnLoad]
    public static class ServerDeploymentService
    {
        private const string PackageServerFolderName = "Server~";
        private const string DeployStampFileName = ".mcp-deploy-stamp";
        private const string DeployMutexName = "Local\\SoraUnityMCP.DeployLock";

        // Preserved across source syncs so uv can incrementally update dependencies.
        private static readonly string[] ExcludedDirectoryNames = { ".venv", "__pycache__", ".pytest_cache", "build" };

        private static string s_cachedBundledServerPath;
        private static string s_cachedProjectRootPath;

        static ServerDeploymentService()
        {
            WarmupMainThreadCache();
        }

        internal static void WarmupMainThreadCache()
        {
            try
            {
                string dataPath = Application.dataPath;
                if (!string.IsNullOrEmpty(dataPath))
                {
                    s_cachedProjectRootPath = Path.GetFullPath(Path.Combine(dataPath, ".."));
                }
            }
            catch { }

            try
            {
                var packageInfo = PackageInfo.FindForAssembly(typeof(ServerDeploymentService).Assembly);
                if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.resolvedPath))
                {
                    string candidate = Path.Combine(packageInfo.resolvedPath, PackageServerFolderName);
                    if (Directory.Exists(candidate))
                    {
                        s_cachedBundledServerPath = candidate;
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// Per-user, machine-wide SoraUnityMCP runtime root directory.
        /// Keeps all Unity projects clean (no Tools/MCPForUnityServer clutter) and
        /// shares a single .venv across every Unity project on the machine.
        /// </summary>
        public static string GetMachineDataRoot()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                {
                    localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
                }
                return Path.Combine(localAppData, "SoraUnityMCP");
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                return Path.Combine(home, "Library", "Application Support", "SoraUnityMCP");
            }

            string xdgData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(xdgData))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                xdgData = Path.Combine(home, ".local", "share");
            }
            return Path.Combine(xdgData, "SoraUnityMCP");
        }

        public static string GetSharedServerPath() => Path.Combine(GetMachineDataRoot(), "Server");

        public static string GetSharedRunStateDirectory()
        {
            string dir = Path.Combine(GetMachineDataRoot(), "RunState");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string GetSharedLogDirectory()
        {
            string dir = Path.Combine(GetMachineDataRoot(), "Logs");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string GetProjectServerPath()
        {
            string projectRoot = !string.IsNullOrEmpty(s_cachedProjectRootPath)
                ? s_cachedProjectRootPath
                : McpProjectSettings.CachedProjectRootPath;
            return Path.Combine(projectRoot, "Tools", "MCPForUnityServer");
        }

        /// <summary>
        /// Locates the bundled Server~ folder. Safe to call from any thread after [InitializeOnLoad].
        /// </summary>
        public static string GetBundledServerPath()
        {
            if (!string.IsNullOrEmpty(s_cachedBundledServerPath) && Directory.Exists(s_cachedBundledServerPath))
            {
                return s_cachedBundledServerPath;
            }

            try
            {
                var packageInfo = PackageInfo.FindForAssembly(typeof(ServerDeploymentService).Assembly);
                if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.resolvedPath))
                {
                    string candidate = Path.Combine(packageInfo.resolvedPath, PackageServerFolderName);
                    if (Directory.Exists(candidate))
                    {
                        s_cachedBundledServerPath = candidate;
                        return candidate;
                    }
                }
            }
            catch { }

            return null;
        }

        /// <summary>
        /// Ensures the managed server directory (machine-wide shared runtime by default,
        /// or project-local when explicitly targeted) is deployed and up to date.
        /// Never downgrades a strictly newer shared deployment.
        /// </summary>
        public static bool EnsureServerDeployed(string targetPath, bool allowDowngrade, out string message)
        {
            message = null;
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                targetPath = GetSharedServerPath();
            }

            string bundledPath = GetBundledServerPath();
            if (string.IsNullOrEmpty(bundledPath))
            {
                message = "包内未找到 Server~ 服务端目录，无法自动部署。";
                return false;
            }

            string bundledVersion = ReadServerVersion(Path.Combine(bundledPath, "pyproject.toml"));
            if (string.IsNullOrEmpty(bundledVersion))
            {
                message = "包内 Server~/pyproject.toml 缺少 version 字段，无法自动部署。";
                return false;
            }

            string bundledFingerprint = ComputeSourceFingerprint(bundledPath);
            string expectedStamp = $"{bundledVersion}|{bundledFingerprint}";

            Mutex mutex = null;
            bool lockTaken = false;
            try
            {
                try
                {
                    mutex = new Mutex(false, DeployMutexName);
                    try
                    {
                        lockTaken = mutex.WaitOne(TimeSpan.FromSeconds(30));
                    }
                    catch (AbandonedMutexException)
                    {
                        lockTaken = true;
                    }
                }
                catch
                {
                    // On platforms without named cross-process mutex support, continue best-effort.
                    lockTaken = false;
                }

                string targetPyproject = Path.Combine(targetPath, "pyproject.toml");
                bool requireWheelhouse = HasWheelhouse(bundledPath);
                if (File.Exists(targetPyproject) && IsDeploymentComplete(targetPath, requireWheelhouse))
                {
                    string targetVersion = ReadServerVersion(targetPyproject);
                    string targetStamp = ReadDeployStamp(targetPath);

                    if (!allowDowngrade && CompareVersions(targetVersion, bundledVersion) > 0)
                    {
                        // Shared runtime is strictly newer than this project's package: never downgrade it.
                        return true;
                    }

                    if (string.Equals(targetVersion, bundledVersion, StringComparison.Ordinal)
                        && string.Equals(targetStamp, expectedStamp, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                SyncServerSources(bundledPath, targetPath, expectedStamp);
                message = $"已同步共享 MCP Server 运行时到 {targetPath}（版本 {bundledVersion}）。";
                McpLog.Info(message);
                return true;
            }
            catch (Exception ex)
            {
                message = $"自动部署 MCP Server 失败: {ex.Message}";
                McpLog.Error(message);
                return false;
            }
            finally
            {
                if (lockTaken && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex?.Dispose();
            }
        }

        public static bool EnsureProjectLocalServer(out string message)
        {
            return EnsureServerDeployed(GetProjectServerPath(), allowDowngrade: true, out message);
        }

        public static bool EnsureSharedServer(out string message)
        {
            return EnsureServerDeployed(GetSharedServerPath(), allowDowngrade: false, out message);
        }

        public static bool HasRunnableServer(string targetPath)
        {
            return !string.IsNullOrWhiteSpace(targetPath)
                && IsDeploymentComplete(targetPath, requireWheelhouse: HasWheelhouse(GetBundledServerPath()));
        }

        public static bool HasRunnableProjectServer() =>
            IsDeploymentComplete(GetProjectServerPath(), requireWheelhouse: HasWheelhouse(GetBundledServerPath()));

        public static bool HasRunnableSharedServer() =>
            IsDeploymentComplete(GetSharedServerPath(), requireWheelhouse: HasWheelhouse(GetBundledServerPath()));

        /// <summary>
        /// Numeric dot-separated version comparison (e.g. 20261028.0.0 vs 20260921.9.0).
        /// Strips any "+build" metadata first. Returns &lt;0 if a &lt; b, 0 if equal, &gt;0 if a &gt; b.
        /// </summary>
        public static int CompareVersions(string a, string b)
        {
            string na = StripVersionSuffix(a);
            string nb = StripVersionSuffix(b);
            if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
            if (string.IsNullOrEmpty(na)) return -1;
            if (string.IsNullOrEmpty(nb)) return 1;

            string[] partsA = na.Split('.');
            string[] partsB = nb.Split('.');
            int count = Math.Max(partsA.Length, partsB.Length);
            for (int i = 0; i < count; i++)
            {
                string pa = i < partsA.Length ? partsA[i] : "0";
                string pb = i < partsB.Length ? partsB[i] : "0";
                bool okA = long.TryParse(pa, out long numA);
                bool okB = long.TryParse(pb, out long numB);
                int cmp = (okA && okB)
                    ? numA.CompareTo(numB)
                    : string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0)
                {
                    return cmp;
                }
            }
            return 0;
        }

        internal static string StripVersionSuffix(string version)
        {
            if (string.IsNullOrEmpty(version))
            {
                return string.Empty;
            }
            int plusIndex = version.IndexOf('+');
            return (plusIndex >= 0 ? version.Substring(0, plusIndex) : version).Trim();
        }

        private static bool IsDeploymentComplete(string targetPath, bool requireWheelhouse = false)
        {
            return File.Exists(Path.Combine(targetPath, "uv.lock"))
                && File.Exists(Path.Combine(targetPath, "pyproject.toml"))
                && File.Exists(Path.Combine(targetPath, "src", "main.py"))
                && Directory.Exists(Path.Combine(targetPath, "src", "core"))
                && Directory.Exists(Path.Combine(targetPath, "src", "models"))
                && Directory.Exists(Path.Combine(targetPath, "src", "services"))
                && Directory.Exists(Path.Combine(targetPath, "src", "transport"))
                && Directory.Exists(Path.Combine(targetPath, "src", "utils"))
                && File.Exists(Path.Combine(targetPath, DeployStampFileName))
                && (!requireWheelhouse || HasWheelhouse(targetPath));
        }

        internal static bool HasWheelhouse(string serverRoot)
        {
            if (string.IsNullOrEmpty(serverRoot))
            {
                return false;
            }

            string wheelhouse = Path.Combine(serverRoot, "offline", "wheels");
            return Directory.Exists(wheelhouse)
                && Directory.EnumerateFiles(wheelhouse, "*.whl").Any();
        }

        private static string ReadDeployStamp(string targetPath)
        {
            try
            {
                string stampPath = Path.Combine(targetPath, DeployStampFileName);
                return File.Exists(stampPath) ? File.ReadAllText(stampPath).Trim() : null;
            }
            catch
            {
                return null;
            }
        }

        private static string ComputeSourceFingerprint(string sourceRoot)
        {
            try
            {
                using var sha = SHA256.Create();
                var files = Directory.GetFiles(sourceRoot, "*", SearchOption.AllDirectories)
                    .Where(path =>
                    {
                        string rel = path.Substring(sourceRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string[] segments = rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
                        if (segments.Any(seg => IsExcluded(seg) || seg.EndsWith(".egg-info", StringComparison.OrdinalIgnoreCase)))
                        {
                            return false;
                        }
                        if (rel.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".pyo", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }
                        return true;
                    })
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);

                foreach (string file in files)
                {
                    string relNorm = file.Substring(sourceRoot.Length)
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Replace('\\', '/');
                    byte[] nameBytes = Encoding.UTF8.GetBytes(relNorm + "\n");
                    sha.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
                    if (relNorm.EndsWith(".whl", StringComparison.OrdinalIgnoreCase))
                    {
                        // Hash filename + byte length for bundled binary wheels to keep startup fingerprint fast.
                        byte[] sizeBytes = Encoding.UTF8.GetBytes(new FileInfo(file).Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
                        sha.TransformBlock(sizeBytes, 0, sizeBytes.Length, null, 0);
                    }
                    else
                    {
                        byte[] contentBytes = File.ReadAllBytes(file);
                        sha.TransformBlock(contentBytes, 0, contentBytes.Length, null, 0);
                    }
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8 && i < sha.Hash.Length; i++)
                {
                    sb.Append(sha.Hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
            catch
            {
                return "nofp";
            }
        }

        private static void SyncServerSources(string sourceRoot, string targetRoot, string stamp)
        {
            Directory.CreateDirectory(targetRoot);
            ClearReadOnlyAttributes(targetRoot);

            foreach (string dir in Directory.GetDirectories(targetRoot))
            {
                if (IsExcluded(Path.GetFileName(dir)))
                {
                    continue;
                }
                Directory.Delete(dir, recursive: true);
            }

            foreach (string file in Directory.GetFiles(targetRoot))
            {
                if (string.Equals(Path.GetFileName(file), ".gitignore", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                File.Delete(file);
            }

            CopyDirectoryFiltered(sourceRoot, targetRoot);
            WriteGitignoreIfMissing(targetRoot);
            File.WriteAllText(Path.Combine(targetRoot, DeployStampFileName), stamp + "\n");
        }

        private static void ClearReadOnlyAttributes(string rootDir)
        {
            if (!Directory.Exists(rootDir)) return;
            ClearReadOnlyAttributesRecursive(rootDir);
        }

        private static void ClearReadOnlyAttributesRecursive(string dir)
        {
            foreach (string file in Directory.GetFiles(dir))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }

            foreach (string subDir in Directory.GetDirectories(dir))
            {
                if (IsExcluded(Path.GetFileName(subDir))) continue;
                var attributes = File.GetAttributes(subDir);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(subDir, attributes & ~FileAttributes.ReadOnly);
                }
                ClearReadOnlyAttributesRecursive(subDir);
            }
        }

        private static void WriteGitignoreIfMissing(string targetRoot)
        {
            string gitignorePath = Path.Combine(targetRoot, ".gitignore");
            if (File.Exists(gitignorePath)) return;
            try
            {
                File.WriteAllText(gitignorePath, ".venv/\n__pycache__/\n*.egg-info\nbuild/\n" + DeployStampFileName + "\n");
            }
            catch (Exception ex)
            {
                McpLog.Warn($"写入 {gitignorePath} 失败：{ex.Message}");
            }
        }

        private static void CopyDirectoryFiltered(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                if (file.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".pyo", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
            }

            foreach (string dir in Directory.GetDirectories(sourceDir))
            {
                string name = Path.GetFileName(dir);
                if (IsExcluded(name) || name.EndsWith(".egg-info", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                CopyDirectoryFiltered(dir, Path.Combine(targetDir, name));
            }
        }

        private static bool IsExcluded(string directoryName)
        {
            foreach (string excluded in ExcludedDirectoryNames)
            {
                if (string.Equals(directoryName, excluded, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        internal static string ReadServerVersion(string pyprojectPath)
        {
            try
            {
                if (!File.Exists(pyprojectPath)) return null;
                string text = File.ReadAllText(pyprojectPath);
                var match = Regex.Match(text, "(?m)^\\s*version\\s*=\\s*\"(?<v>[^\"]+)\"");
                return match.Success ? match.Groups["v"].Value : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
