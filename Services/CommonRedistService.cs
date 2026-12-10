using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WetheringWavesSteamHelper_WinUI.Services;

/// <summary>
/// 一条 Steam 通用运行库安装脚本中尚未被 Steam 记为“已运行”的 VC++ 条目。
/// </summary>
/// <param name="HasRunKey">Steam 用于记录已运行的注册表键（HKLM 32 位视图下的子键路径）。</param>
/// <param name="EntryName">条目名，例如 "x64 14.52.37025.0"，同时也是注册表值名。</param>
/// <param name="Architecture">x86 / x64。</param>
/// <param name="RequiredVersion">脚本要求的运行库版本。</param>
/// <param name="RuntimeInstalled">系统中是否已装有不低于该版本的 VC++ 运行库。</param>
public sealed record RedistEntry(
    string HasRunKey,
    string EntryName,
    string Architecture,
    Version RequiredVersion,
    bool RuntimeInstalled);

/// <summary>
/// 修复 Steam 启动鸣潮时卡在「正在运行安装脚本（Microsoft VC Redistributable）」。
/// <para>
/// ACF 声明了共享仓库 228989（Steamworks Common Redistributables），Steam 每次启动前会按
/// Steamworks Shared\_CommonRedist\vcredist\&lt;年份&gt;\installscript.vdf 检查各条目是否已运行
/// （HKLM\Software\Valve\Steam\Apps\CommonRedist\vcredist\&lt;年份&gt; 下的同名值）。
/// 运行库升级（如 14.52）后 Steam 会重新执行安装器，而占位游戏目录下该流程可能一直不结束。
/// 若系统中已装有同版本或更高版本运行库，直接补写 Steam 的“已运行”标记即可跳过。
/// </para>
/// </summary>
public sealed class CommonRedistService
{
    private const string SteamworksSharedAppId = "228980";
    private const string VcRuntimeKeyFormat = @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\{0}";

    // 匹配 "x64 14.52.37025.0" 这类条目名（仅 VC++ 2015+ 共用的 14.x 运行库）
    private static readonly Regex EntryNameRegex =
        new(@"^(x86|x64)\s+(14\.\d+\.\d+(?:\.\d+)?)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // VDF 词法：带引号字符串（支持 \" 转义）或花括号
    private static readonly Regex VdfTokenRegex =
        new("\"((?:[^\"\\\\]|\\\\.)*)\"|\\{|\\}", RegexOptions.Compiled);

    /// <summary>
    /// 在所有 Steam 库中查找 Steamworks Shared 的 vcredist 安装脚本，返回尚未被标记为已运行的条目。
    /// </summary>
    public IReadOnlyList<RedistEntry> FindPendingVcRedistEntries(IEnumerable<string> libraryPaths)
    {
        var result = new List<RedistEntry>();
        foreach (var script in FindVcRedistScripts(libraryPaths))
        {
            string content;
            try { content = File.ReadAllText(script); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var (hasRunKey, entryName) in ParseInstallScript(content))
            {
                var match = EntryNameRegex.Match(entryName);
                if (!match.Success || !Version.TryParse(match.Groups[2].Value, out var required))
                    continue;
                if (IsMarkedAsRun(hasRunKey, entryName))
                    continue;

                var arch = match.Groups[1].Value.ToLowerInvariant();
                var installed = GetInstalledVcRuntimeVersion(arch);
                result.Add(new RedistEntry(hasRunKey, entryName, arch, required,
                    installed != null && installed >= required));
            }
        }
        return result;
    }

    /// <summary>
    /// 以管理员权限（弹出 UAC）为给定条目写入 Steam 的“已运行”标记。
    /// </summary>
    /// <returns>true 表示写入成功；用户拒绝 UAC 或 reg.exe 失败时返回 false。</returns>
    public async Task<bool> MarkAsRunElevatedAsync(IReadOnlyList<RedistEntry> entries)
    {
        if (entries.Count == 0) return true;

        var regFile = Path.Combine(Path.GetTempPath(), $"wwsh_commonredist_{Guid.NewGuid():N}.reg");
        await File.WriteAllTextAsync(regFile, BuildRegFile(entries), Encoding.Unicode);
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "reg.exe",
                Arguments = $"import \"{regFile}\" /reg:32",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (process == null) return false;
            await process.WaitForExitAsync();
            return process.ExitCode == 0
                && entries.All(e => IsMarkedAsRun(e.HasRunKey, e.EntryName));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // 用户在 UAC 中点了“否”
            return false;
        }
        finally
        {
            try { File.Delete(regFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 解析 installscript.vdf 中 "Run Process" 下每个条目的 (HasRunKey, 条目名)。
    /// </summary>
    internal static IReadOnlyList<(string HasRunKey, string EntryName)> ParseInstallScript(string content)
    {
        var result = new List<(string, string)>();
        var matches = VdfTokenRegex.Matches(content);
        var tokens = matches.Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Value).ToList();
        var quoted = matches.Select(m => m.Groups[1].Success).ToList();

        // 简单栈式遍历：记录当前路径，遇到 HasRunKey 时取其父级名称为条目名
        var path = new List<string>();
        string? pendingName = null;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!quoted[i] && tokens[i] == "{")
            {
                path.Add(pendingName ?? string.Empty);
                pendingName = null;
            }
            else if (!quoted[i] && tokens[i] == "}")
            {
                if (path.Count > 0) path.RemoveAt(path.Count - 1);
                pendingName = null;
            }
            else if (pendingName == null)
            {
                pendingName = tokens[i];
            }
            else
            {
                // key-value 对
                var inRunProcess = path.Count == 3
                    && path[0].Equals("InstallScript", StringComparison.OrdinalIgnoreCase)
                    && path[1].Equals("Run Process", StringComparison.OrdinalIgnoreCase);
                if (inRunProcess && pendingName.Equals("HasRunKey", StringComparison.OrdinalIgnoreCase))
                    result.Add((tokens[i].Replace("\\\\", "\\"), path[2]));
                pendingName = null;
            }
        }
        return result;
    }

    private static IEnumerable<string> FindVcRedistScripts(IEnumerable<string> libraryPaths)
    {
        foreach (var lib in libraryPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var steamapps = Path.Combine(lib, "steamapps");
            if (!File.Exists(Path.Combine(steamapps, $"appmanifest_{SteamworksSharedAppId}.acf")))
                continue;
            var vcredistDir = Path.Combine(steamapps, "common", "Steamworks Shared", "_CommonRedist", "vcredist");
            if (!Directory.Exists(vcredistDir))
                continue;
            foreach (var script in Directory.EnumerateFiles(vcredistDir, "installscript.vdf", SearchOption.AllDirectories))
                yield return script;
        }
    }

    /// <summary>HasRunKey 形如 HKEY_LOCAL_MACHINE\Software\...，Steam 为 32 位进程，落在 32 位视图。</summary>
    private static string? ToHklmSubKey(string hasRunKey)
    {
        const string prefix = @"HKEY_LOCAL_MACHINE\";
        return hasRunKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? hasRunKey[prefix.Length..]
            : null;
    }

    private static bool IsMarkedAsRun(string hasRunKey, string entryName)
    {
        var subKey = ToHklmSubKey(hasRunKey);
        if (subKey == null) return true; // 非 HKLM 的键不处理，视为无需修复
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var key = baseKey.OpenSubKey(subKey);
        return key?.GetValue(entryName) != null;
    }

    private static Version? GetInstalledVcRuntimeVersion(string arch)
    {
        // x64 运行库登记在 64 位视图，x86 运行库登记在 32 位视图（WOW6432Node）
        var view = arch == "x64" ? RegistryView.Registry64 : RegistryView.Registry32;
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        using var key = baseKey.OpenSubKey(string.Format(VcRuntimeKeyFormat, arch));
        if (key?.GetValue("Installed") is not int installed || installed != 1)
            return null;
        var raw = (key.GetValue("Version") as string)?.TrimStart('v', 'V');
        return Version.TryParse(raw, out var v) ? v : null;
    }

    private static string BuildRegFile(IReadOnlyList<RedistEntry> entries)
    {
        var sb = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
        foreach (var group in entries.GroupBy(e => ToHklmSubKey(e.HasRunKey)!, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append($"\r\n[HKEY_LOCAL_MACHINE\\{group.Key}]\r\n");
            foreach (var e in group)
                sb.Append($"\"{e.EntryName}\"=dword:00000001\r\n");
        }
        return sb.ToString();
    }
}
