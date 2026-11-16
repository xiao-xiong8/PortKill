using Avalonia.Controls;
using Avalonia.Controls.Templates;
using PortKiller.ViewModels;

namespace PortKiller;

/// <summary>编译期明确的 VM 到 View 映射；新增工具在此登记具体类型，不使用名称反射。</summary>
public class ViewLocator : IDataTemplate
{
    public Control? Build(object? param)
    {
        if (param is null) return null;

        return param switch
        {
            Features.Ports.PortsViewModel => new Features.Ports.PortsView { DataContext = param },
            Features.Settings.SettingsViewModel => new Features.Settings.SettingsView { DataContext = param },
            Features.KernelDiagnostics.KernelDiagnosticsViewModel => new Features.KernelDiagnostics.KernelDiagnosticsView { DataContext = param },
            _ => new TextBlock { Text = "未注册的工具视图" }
        };
    }

    public bool Match(object? data)
    {
        return data is ViewModelBase;
    }
}
