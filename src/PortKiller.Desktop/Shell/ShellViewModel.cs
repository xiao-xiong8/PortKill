using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PortKiller.Features.Ports;
using PortKiller.Features.Settings;
using PortKiller.Features.KernelDiagnostics;
using PortKiller.Features.Updates;
namespace PortKiller.Shell;
public sealed partial class ToolEntry : ObservableObject
{
    private readonly ToolRegistration _registration;
    private object? _page;
    internal ToolEntry(ToolRegistration registration) => _registration = registration;
    public string Id => _registration.Id;
    public string Title => _registration.Title;
    public string IconPath => _registration.IconPath;
    public object Page => _page ??= _registration.ViewModelFactory();
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _badge = "";
    internal void Activate() { if (Page is IToolPageLifecycle lifecycle) lifecycle.Activate(); IsActive = true; }
    internal void Deactivate() { try { if (_page is IToolPageLifecycle lifecycle) lifecycle.Deactivate(); } finally { IsActive = false; } }
    internal void DisposePage() { if (_registration.OwnsPage && _page is IDisposable lifetime) lifetime.Dispose(); }
}
/// <summary>窗口根模型只组合独立页面及稳定 ID 导航，不持有控件或 Geometry。</summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private ToolEntry _selected;
    private bool _disposed;
    public ShellViewModel(IEnumerable<ToolRegistration> registrations)
    {
        var items = registrations.ToArray();
        if (items.Length == 0 || items.Any(x => string.IsNullOrWhiteSpace(x.Id)
            || x.Id.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-')
            || string.IsNullOrWhiteSpace(x.Title) || x.ViewModelFactory == null)
            || items.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() != items.Length)
            throw new ArgumentException("工具需要唯一稳定 ID、标题及明确的 VM 工厂。", nameof(registrations));
        Tools = Array.AsReadOnly(items.Select(x => new ToolEntry(x)).ToArray());
        _selected = Tools[0];
        try { _selected.Activate(); }
        catch { _selected.DisposePage(); throw; }
    }
    public IReadOnlyList<ToolEntry> Tools { get; }
    public ToolEntry Selected => _selected;
    public object SelectedPage => _selected.Page;
    public string CurrentViewTitle => _selected.Title;
    public bool IsPortsViewVisible => _selected.Id == "ports";
    public bool IsKernelViewVisible => _selected.Id == "kernel-diagnostics";
    public bool IsSettingsViewVisible => _selected.Id == "settings";
    public bool IsExtensionSelected => !IsPortsViewVisible && !IsKernelViewVisible && !IsSettingsViewVisible;
    public object? SelectedExtensionPage => IsExtensionSelected ? SelectedPage : null;
    public KernelDiagnosticsViewModel? VisitedKernel { get; private set; }
    public SettingsViewModel? VisitedSettings { get; private set; }
    public DesktopCoordinator Desktop { get; private set; } = null!;
    internal void AttachDesktop(DesktopCoordinator desktop) => Desktop = desktop;
    public bool ShowInspector => IsPortsViewVisible && Inspector?.InspectorVisible == true;
    internal void NotifyInspectorVisibilityChanged() => OnPropertyChanged(nameof(ShowInspector));
    public PortsViewModel Ports { get; private set; } = null!;
    public SettingsViewModel Settings { get; private set; } = null!;
    public KernelDiagnosticsViewModel Kernel { get; private set; } = null!;
    public ProcessInspectorViewModel Inspector { get; private set; } = null!;
    public UpdateViewModel Updates { get; private set; } = null!;
    public HudViewModel Hud { get; private set; } = null!;
    internal void Compose(PortsViewModel ports, SettingsViewModel settings, KernelDiagnosticsViewModel kernel,
        ProcessInspectorViewModel inspector, UpdateViewModel updates, HudViewModel hud)
    { Ports = ports; Settings = settings; Kernel = kernel; Inspector = inspector; Updates = updates; Hud = hud; }
    public event Action<ToolEntry>? SelectionChanged;
    [RelayCommand] private void SwitchTool(string id) => Select(id);
    public bool Select(string id)
    {
        if (_disposed) return false;
        var next = Tools.FirstOrDefault(x => x.Id == id);
        if (next == null) return false;
        if (ReferenceEquals(next, _selected)) return true;
        _ = next.Page;
        var previous = _selected;
        previous.Deactivate();
        try { next.Activate(); }
        catch (Exception activationError)
        {
            var errors = new List<Exception> { activationError };
            try { next.Deactivate(); } catch (Exception error) { errors.Add(error); }
            try { previous.Activate(); } catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new AggregateException(errors);
            throw;
        }
        _selected = next;
        if (VisitedKernel == null && IsKernelViewVisible && next.Page is KernelDiagnosticsViewModel kernel)
        {
            VisitedKernel = kernel;
            OnPropertyChanged(nameof(VisitedKernel));
        }
        if (VisitedSettings == null && IsSettingsViewVisible && next.Page is SettingsViewModel settings)
        {
            VisitedSettings = settings;
            OnPropertyChanged(nameof(VisitedSettings));
        }
        OnPropertyChanged(nameof(Selected));
        OnPropertyChanged(nameof(SelectedPage));
        OnPropertyChanged(nameof(SelectedExtensionPage));
        OnPropertyChanged(nameof(CurrentViewTitle));
        OnPropertyChanged(nameof(IsPortsViewVisible));
        OnPropertyChanged(nameof(IsKernelViewVisible));
        OnPropertyChanged(nameof(IsSettingsViewVisible));
        OnPropertyChanged(nameof(IsExtensionSelected));
        OnPropertyChanged(nameof(ShowInspector));
        SelectionChanged?.Invoke(_selected);
        return true;
    }
    public void UpdatePortCount(int count)
    { var ports = Tools.FirstOrDefault(x => x.Id == "ports"); if (ports != null) ports.Badge = count.ToString(); }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        var errors = new List<Exception>();
        try { _selected.Deactivate(); } catch (Exception error) { errors.Add(error); }
        foreach (var tool in Tools)
            try { tool.DisposePage(); } catch (Exception error) { errors.Add(error); }
        if (errors.Count > 0) throw new AggregateException(errors);
    }
}
