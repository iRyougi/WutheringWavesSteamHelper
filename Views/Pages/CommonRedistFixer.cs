using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WetheringWavesSteamHelper_WinUI.Services;

namespace WetheringWavesSteamHelper_WinUI.Views.Pages;

/// <summary>
/// 页面共用：检测并修复 Steam 卡在「正在运行安装脚本（Microsoft VC Redistributable）」。
/// </summary>
internal static class CommonRedistFixer
{
    public enum Outcome { NothingToFix, Fixed, Declined, Failed, MissingRuntime }

    /// <param name="extraLibraryPath">用户设置中的 Steam 库路径，补充到自动检测结果中。</param>
    /// <param name="logPrefix">日志前缀，例如 "[自定义页]"。</param>
    public static async Task<Outcome> RunAsync(XamlRoot xamlRoot, string? extraLibraryPath, string logPrefix = "")
    {
        var log = LogService.Instance;
        var libraries = new SteamService().DetectSteamLibraryPaths();
        if (!string.IsNullOrWhiteSpace(extraLibraryPath))
            libraries.Add(extraLibraryPath.Trim());

        var service = new CommonRedistService();
        IReadOnlyList<RedistEntry> pending;
        try
        {
            pending = service.FindPendingVcRedistEntries(libraries);
        }
        catch (Exception ex)
        {
            log.AddLog($"{logPrefix}[运行库] 检查 Steam 安装脚本失败：{ex.Message}");
            return Outcome.Failed;
        }

        if (pending.Count == 0)
        {
            log.AddLog($"{logPrefix}[运行库] Steam VC++ 安装脚本均已标记完成，无需处理。");
            return Outcome.NothingToFix;
        }

        var fixable = pending.Where(e => e.RuntimeInstalled).ToList();
        foreach (var e in pending.Where(e => !e.RuntimeInstalled))
            log.AddLog($"{logPrefix}[运行库] 系统未安装 VC++ {e.EntryName}，保留由 Steam 安装。");
        if (fixable.Count == 0)
            return Outcome.MissingRuntime;

        var names = string.Join("\n", fixable.Select(e => "  · VC++ " + e.EntryName));
        var dialog = new ContentDialog
        {
            Title = "修复 Steam「正在运行安装脚本」",
            Content = "Steam 尚未记录以下运行库已安装，启动鸣潮时可能会一直卡在\n「正在运行安装脚本（Microsoft VC Redistributable）」：\n\n"
                + names
                + "\n\n系统中已装有相同或更新版本的运行库，可直接为 Steam 补写完成标记。\n写入 HKLM 注册表需要管理员权限，接下来会弹出 UAC 提示。",
            PrimaryButtonText = "修复",
            CloseButtonText = "跳过",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            log.AddLog($"{logPrefix}[运行库] 用户跳过安装脚本修复。");
            return Outcome.Declined;
        }

        var ok = await service.MarkAsRunElevatedAsync(fixable);
        if (ok)
        {
            foreach (var e in fixable)
                log.AddLog($"{logPrefix}[运行库] 已标记 Steam 安装脚本完成：VC++ {e.EntryName}");
            return Outcome.Fixed;
        }

        log.AddLog($"{logPrefix}[运行库] 写入注册表失败或 UAC 被拒绝。");
        return Outcome.Failed;
    }
}
