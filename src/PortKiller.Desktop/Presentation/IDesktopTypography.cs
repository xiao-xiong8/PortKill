using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;
using PortKiller.Services;

namespace PortKiller.Presentation;

internal interface IDesktopTypography
{
    IReadOnlyList<FontOption> Fonts { get; }
    bool IsFontListReady { get; }
    double LastApplyMs { get; }
    bool LastApplyWithinBudget { get; }
    event Action? Applied;
    event Action? FontListReady;
    Task RequestFontListAsync(CancellationToken token);
}

internal sealed class DesktopTypography : IDesktopTypography
{
    public IReadOnlyList<FontOption> Fonts => TypographyService.Fonts;
    public bool IsFontListReady => TypographyService.IsFontListReady;
    public double LastApplyMs => TypographyService.LastApplyMs;
    public bool LastApplyWithinBudget => TypographyService.LastApplyWithinBudget;
    public event Action? Applied { add => TypographyService.Applied += value; remove => TypographyService.Applied -= value; }
    public event Action? FontListReady { add => TypographyService.FontListReady += value; remove => TypographyService.FontListReady -= value; }
    public Task RequestFontListAsync(CancellationToken token)
    { TypographyService.RequestFontList(token); return TypographyService.FontListCompletion; }
}
