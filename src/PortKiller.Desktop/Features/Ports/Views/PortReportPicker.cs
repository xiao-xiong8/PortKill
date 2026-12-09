using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PortKiller.Desktop.Application.Ports;

namespace PortKiller.Features.Ports;

internal static class PortReportPicker
{
    internal static async Task SaveAsync(Control view, PortReport report, CancellationToken token, Action<string, string, bool> notify)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(view)?.StorageProvider;
            if (storage?.CanSave != true)
            {
                notify("无法导出报告", "系统未提供保存文件窗口。", true);
                return;
            }
            var selected = await storage.SaveFilePickerAsync(new()
            {
                Title = "导出端口报告",
                SuggestedFileName = "portkiller-report",
                DefaultExtension = "csv",
                ShowOverwritePrompt = true,
                FileTypeChoices = [
                    new FilePickerFileType("CSV 表格") { Patterns = ["*.csv"] },
                    new FilePickerFileType("JSON") { Patterns = ["*.json"] },
                    new FilePickerFileType("纯文本") { Patterns = ["*.txt"] }
                ]
            });
            if (selected == null || token.IsCancellationRequested) return;
            string path = selected.TryGetLocalPath() ?? throw new IOException("请选择本地文件路径。");
            var export = report with { CreatedAt = DateTimeOffset.Now };
            await Task.Run(() => PortReportExport.WriteAsync(path, export, token), token);
            notify("报告已导出", Path.GetFileName(path), false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        { notify("报告导出失败", error.Message, true); }
    }
}
