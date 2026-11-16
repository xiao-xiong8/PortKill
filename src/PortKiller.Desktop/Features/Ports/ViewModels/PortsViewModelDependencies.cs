using PortKiller.Desktop.Application.Capabilities;
using PortKiller.Desktop.Application.Coordination;
using PortKiller.Desktop.Application.Ports;
using PortKiller.Desktop.Application.Settings;
using PortKiller.Desktop.Application.Updates;
using PortKiller.Modules.Ports;
using PortKiller.Features.Settings;
using PortKiller.Features.KernelDiagnostics;
using PortKiller.Features.Updates;

namespace PortKiller.Features.Ports;

/// <summary>组合根传入的固定依赖，不发现服务、不创建资源，也不持有导航或窗口。</summary>
internal sealed record PortsViewModelDependencies(IDesktopLifetime Lifecycle,
    PortToolServices Services, PortWorkspaceSession Workspace, PortOperationWorkflow Workflow,
    DockerOperationWorkflow Docker, ConfirmationCoordinator Confirmations,
    SettingsCoordinator Settings, IDesktopUi Ui, IDesktopSystemActions System,
    IDesktopClipboard Clipboard, DesktopNotifications Notifications, DesktopTaskScope Tasks,
    DesktopOperationGate Operations, DesktopUpdateWorkflow Updates, SettingsViewModel SettingsViewModel,
    KernelDiagnosticsViewModel Kernel, ProcessInspectorViewModel Inspector, HudViewModel Hud, UpdateViewModel UpdateUi);
