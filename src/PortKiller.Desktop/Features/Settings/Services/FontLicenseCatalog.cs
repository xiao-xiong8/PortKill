using Avalonia.Platform;

namespace PortKiller.Features.Settings;

public sealed record FontLicenseDocument(string Family, string Usage, string Weights, string SourceUrl, string Text)
{
    public string LicenseName => "SIL Open Font License 1.1";
}

public static class FontLicenseCatalog
{
    public static IReadOnlyList<FontLicenseDocument> Load() =>
    [
        new("Noto Sans SC", "中文界面", "Regular 400 · Medium 500 · SemiBold 600", "https://github.com/google/fonts/tree/main/ofl/notosanssc", Read("NotoSansSC")),
        new("Inter", "英文与数字", "Medium 500 · SemiBold 600", "https://github.com/rsms/inter", Read("Inter"))
    ];

    private static string Read(string name)
    {
        using var reader = new StreamReader(AssetLoader.Open(new Uri($"avares://PortKiller/Assets/Fonts/{name}-OFL.txt")));
        return reader.ReadToEnd();
    }
}
