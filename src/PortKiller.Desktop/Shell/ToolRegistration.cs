using System;
namespace PortKiller.Shell;
/// <summary>静态 VM 工厂和纯图标数据；外部创建的页面显式标记为借用，视图映射归 Presentation。</summary>
public sealed record ToolRegistration(string Id, string Title, string IconPath, Func<object> ViewModelFactory, bool OwnsPage = true);
public interface IToolPageLifecycle { void Activate(); void Deactivate(); }
