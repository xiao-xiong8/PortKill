using System;
namespace PortKiller.Shell;
/// <summary>静态 VM 工厂和纯图标数据；视图映射归 Presentation。</summary>
public sealed record ToolRegistration(string Id, string Title, string IconPath, Func<object> ViewModelFactory);
public interface IToolPageLifecycle { void Activate(); void Deactivate(); }
